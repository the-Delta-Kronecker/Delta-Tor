package io.deltator.tunnel

import android.net.VpnService
import android.os.ParcelFileDescriptor
import io.deltator.AppState
import io.deltator.Config
import io.deltator.ProxyChainManager
import io.deltator.TorVpnService
import io.deltator.util.AppLog as Log
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import java.util.concurrent.atomic.AtomicBoolean


private const val TAG = "Chain"

/** The same server gets three consecutive chances before the next one is tried. */
private const val RETRIES_PER_HOST = 3

/** Space between the attempts of one server: a Tor circuit change breathes. */
private const val RETRY_DELAY_MS = 4_000L

/** Next-best servers probed before the chain gives up and hands back to Tor. */
private const val FALLBACK_SERVERS = 2

/**
 * The Proxy Chain: Tor is still alive underneath its SOCKS bridge, and on top
 * of that a tunneled connection lands on a ProtonVPN server over OpenVPN:
 *
 *     apps → [chain TUN] → OpenVPN(TCP/tls-crypt) → SOCKS5 → Tor → ProtonVPN → internet
 *
 * The OpenVPN protocol lives in the Go core ([OvpnNative]); this class owns the
 * policy (retry, fallback, switching), the chain TUN interface, and the
 * lifecycle state published to the UI. DNS read off the chain TUN is answered
 * by Tor's own resolver inside the native core, never by the ProtonVPN server
 * behind the chain. The app's own package is excluded from the TUN so Tor's
 * outbound links never loop back into the tunnel they sit under.
 */
class OvpnChainEngine(private val service: TorVpnService) : OvpnNative.Listener {

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private var job: Job? = null

    @Volatile
    private var handle: Long = 0L

    @Volatile
    private var activeTun: ParcelFileDescriptor? = null

    @Volatile
    private var ended: CompletableDeferred<String>? = null

    @Volatile
    private var pendingEndHandle: Long = 0L

    @Volatile
    private var pendingEndMessage: String = ""

    private val running = AtomicBoolean(false)
    private val deliberate = AtomicBoolean(false)

    init {
        OvpnNative.listener = this
    }

    /** True while the chain owns the VPN interface (or is trying to). */
    val isActive: Boolean get() = running.get()

    fun start(serverId: String) {
        if (!running.compareAndSet(false, true)) {
            Log.i(TAG, "chain start ignored: already running")
            return
        }
        val server = ProxyChainManager.findById(serverId)
        if (server == null) {
            running.set(false)
            Log.w(TAG, "chain start for unknown server: $serverId")
            return
        }
        deliberate.set(false)
        restoreOnEnd = true
        pendingSwitch = null

        setChain {
            it.copy(
                status = AppState.ChainStatus.CONNECTING,
                host = server.host,
                port = server.port,
                message = "",
                urlMs = -1,
                tested = -1,
                testTotal = -1
            )
        }

        job = scope.launch {
            try {
                runPolicy(server)
            } catch (e: Exception) {
                Log.e(TAG, "chain policy crashed", e)
                if (!deliberate.get()) {
                    service.onChainExhausted(e.message ?: "internal error")
                }
            } finally {
                val restore = deliberate.get() && restoreOnEnd && pendingSwitch == null
                val next = pendingSwitch
                pendingSwitch = null
                restoreOnEnd = true
                deliberate.set(false)
                running.set(false)
                if (restore) {
                    service.onChainStoppedByUser()
                } else if (next != null) {
                    // The old loop has fully ended; the new one starts from
                    // here without ever touching the Tor VPN underneath.
                    start(next)
                } else {
                    AppState.updateChain { AppState.ChainState() }
                }
            }
        }
    }

    /**
     * Whose exit the policy loop owes an answer to: the default is a restore of
     * the plain Tor VPN, switching server restores nothing, and a stop the
     * service initiated (STOP VPN) leaves the cores where they are silently.
     */
    @Volatile
    private var restoreOnEnd = true

    @Volatile
    private var pendingSwitch: String? = null

    fun switchTo(serverId: String) {
        if (!running.get()) {
            start(serverId)
            return
        }
        val server = ProxyChainManager.findById(serverId)
        pendingSwitch = serverId
        restoreOnEnd = false
        deliberate.set(true)
        setChain {
            it.copy(
                status = AppState.ChainStatus.STOPPING,
                host = server?.host ?: it.host,
                port = server?.port ?: it.port,
                message = "switching…"
            )
        }
        interruptCurrent()
    }

    /**
     * The service itself is taking the chain down (STOP VPN): no restore is
     * asked for, because whoever calls knows what the next state should be.
     */
    fun stopWithoutRestore() {
        if (!running.get()) return
        restoreOnEnd = false
        deliberate.set(true)
        setChain { it.copy(status = AppState.ChainStatus.STOPPING) }
        interruptCurrent()
    }

    /** The user pulled the plug: disconnect the OpenVPN session properly. */
    fun stop() {
        if (!running.get()) return
        restoreOnEnd = true
        deliberate.set(true)
        setChain { it.copy(status = AppState.ChainStatus.STOPPING) }
        interruptCurrent()
    }

    /** The whole service is going down; no polite bye message is needed. */
    fun shutdown() {
        deliberate.set(true)
        interruptCurrent()
        job?.cancel()
        running.set(false)
        if (OvpnNative.listener === this) OvpnNative.listener = null
        scope.cancel()
        AppState.updateChain { AppState.ChainState() }
    }

    private fun interruptCurrent() {
        // Wake a connect that is still blocked in the handshake, then tear
        // down whatever session already exists without blocking the caller.
        OvpnNative.cancelConnect()
        val h = handle
        if (h != 0L) {
            Thread({ OvpnNative.stop(h) }, "ovpn-chain-stop").apply {
                isDaemon = true
                start()
            }
        }
    }

    private suspend fun runPolicy(server: ProxyChainManager.Server) {
        val candidates = buildCandidates(server)
        var reason = "no attempt succeeded"

        outer@ for (candidate in candidates) {
            if (deliberate.get()) return

            for (attempt in 1..RETRIES_PER_HOST) {
                if (deliberate.get()) return

                val message = if (attempt == 1) "" else "attempt $attempt/$RETRIES_PER_HOST"
                setChain {
                    it.copy(
                        status = AppState.ChainStatus.CONNECTING,
                        host = candidate.host,
                        port = candidate.port,
                        message = message
                    )
                }
                Log.i(TAG, "chain attempt ${candidate.id} ${candidate.host}:${candidate.port} $message")

                val outcome = runSession(candidate)

                if (outcome.negotiated && deliberate.get()) {
                    return
                }

                if (outcome.negotiated) {
                    reason = outcome.log.ifBlank { "tunnel dropped" }
                    Log.i(TAG, "chain drop: $reason")
                } else {
                    reason = outcome.log
                    Log.w(TAG, "chain fail: $reason")
                }

                if (deliberate.get()) return
                delay(RETRY_DELAY_MS)
            }

            setChain { it.copy(message = "next server…") }
        }

        if (deliberate.get()) return
        service.onChainExhausted(reason)
    }

    /**
     * The preferred server first, then up to [FALLBACK_SERVERS] servers ranked
     * by their last measured delay.
     */
    private fun buildCandidates(server: ProxyChainManager.Server): List<ProxyChainManager.Server> {
        val list = mutableListOf(server)
        if (Config.chainAutoFallback) {
            ProxyChainManager.bestServers(server.id, FALLBACK_SERVERS).forEach {
                list.add(it)
            }
        }
        return list
    }

    private class Outcome(val negotiated: Boolean, val log: String)

    /**
     * One full session lifecycle. Returns once the negotiation either succeeded
     * and the tunnel later ended, or failed never having carried a packet.
     */
    private suspend fun runSession(server: ProxyChainManager.Server): Outcome {
        val configText = ProxyChainManager.configText(server.id)
            ?: return Outcome(false, "config ${server.id} is not available")

        val sessionEnded = CompletableDeferred<String>()
        ended = sessionEnded

        var localHandle = 0L
        var tun: ParcelFileDescriptor? = null
        var lastLog = ""
        try {
            localHandle = try {
                OvpnNative.connect(configText, Config.proxyPort, service.chainDnsPort())
            } catch (e: Exception) {
                lastLog = e.message ?: "connect failed"
                return Outcome(false, lastLog)
            }
            handle = localHandle
            if (pendingEndHandle == localHandle) {
                pendingEndHandle = 0L
                sessionEnded.complete(pendingEndMessage.ifBlank { "tunnel closed" })
            }

            if (deliberate.get()) {
                return Outcome(false, "cancelled")
            }

            val info = parseInfo(OvpnNative.info(localHandle))
            if (info.ip.isEmpty()) {
                return Outcome(false, "no tunnel address from server")
            }
            tun = establishTun(info)
            if (tun == null) {
                return Outcome(false, "could not establish the chain TUN")
            }
            activeTun = tun
            OvpnNative.attachTun(localHandle, tun.fd)

            setChain {
                it.copy(
                    status = AppState.ChainStatus.CONNECTED,
                    host = server.host,
                    port = server.port,
                    message = ""
                )
            }
            service.onChainEstablished(server.host, server.port)
            Log.i(TAG, "chain established ${server.id} ip=${info.ip} gw=${info.gw} mtu=${info.mtu}")

            // Hold until the tunnel drops for any reason, then report back to
            // the retry policy.
            val dropLog = sessionEnded.await()
            return Outcome(true, dropLog)
        } catch (e: Exception) {
            lastLog = e.message ?: "session error"
            return Outcome(localHandle != 0L && !deliberate.get(), lastLog)
        } finally {
            ended = null
            activeTun = null
            try { tun?.close() } catch (_: Exception) { }
            if (localHandle != 0L) {
                if (handle == localHandle) handle = 0L
                OvpnNative.stop(localHandle)
            }
        }
    }

    private data class TunnelInfo(
        val ip: String,
        val gw: String,
        val mtu: Int,
        val peerId: Int,
        val netMask: String
    )

    private fun parseInfo(raw: String): TunnelInfo {
        val p = raw.split('|')
        return TunnelInfo(
            ip = p.getOrNull(0).orEmpty(),
            gw = p.getOrNull(1).orEmpty(),
            mtu = p.getOrNull(2)?.toIntOrNull() ?: 1500,
            peerId = p.getOrNull(3)?.toIntOrNull() ?: -1,
            netMask = p.getOrNull(4).orEmpty()
        )
    }

    private fun establishTun(info: TunnelInfo): ParcelFileDescriptor? {
        val builder: VpnService.Builder = service.chainBuilderForOvpn()
        val mtu = if (info.mtu in 1280..1500) info.mtu else 1500
        builder.setMtu(mtu)
        builder.addAddress(info.ip, prefixForNetmask(info.netMask))
        builder.addRoute("0.0.0.0", 0)
        builder.addDnsServer(dnsServerFor(info))
        builder.addDisallowedApplication(service.packageName)
        return try {
            builder.establish()
        } catch (e: Exception) {
            Log.e(TAG, "chain TUN establish failed", e)
            null
        }
    }

    private fun dnsServerFor(info: TunnelInfo): String =
        if (isIpv4(info.gw)) info.gw else if (isIpv4(info.ip)) info.ip else "1.1.1.1"

    private fun isIpv4(s: String): Boolean {
        val parts = s.split('.')
        if (parts.size != 4) return false
        return parts.all { p -> p.isNotEmpty() && p.all(Char::isDigit) && (p.toIntOrNull() ?: 256) in 0..255 }
    }

    /** Converts a dotted IPv4 netmask to a prefix length; anything else is /32. */
    private fun prefixForNetmask(mask: String): Int {
        if (!isIpv4(mask)) return 32
        var value = 0
        for (part in mask.split('.')) value = (value shl 8) or part.toInt()
        // Contiguous 1s from the top only; otherwise the second ifconfig arg was
        // a gateway (routed topology) and the address is a /32.
        val inverted = value.inv()
        if ((inverted and (inverted + 1)) != 0) return 32
        return value.countOneBits().coerceIn(0, 32)
    }

    override fun onLog(level: Int, line: String) {
        Log.i(TAG, line)
    }

    override fun onState(h: Long, state: Int, message: String) {
        if (state != 0) return
        val text = message.ifBlank { "tunnel closed" }
        val current = handle
        if (h == current && current != 0L) {
            ended?.complete(text)
        } else {
            // The tunnel can drop in the tiny window before connect() returns
            // the handle; keep the event so runSession sees it immediately.
            pendingEndHandle = h
            pendingEndMessage = text
        }
    }

    private fun setChain(block: (AppState.ChainState) -> AppState.ChainState) {
        AppState.updateChain(block)
        service.onChainStateChanged()
    }
}
