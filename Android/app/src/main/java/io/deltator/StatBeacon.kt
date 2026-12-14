package io.deltator

import io.deltator.util.AppLog as Log
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import java.net.HttpURLConnection
import java.net.InetSocketAddress
import java.net.Proxy
import java.net.URL
import java.util.concurrent.ConcurrentHashMap

/**
 * The gate every well-known HTTPS request (statistic counters and the
 * update check) must pass before it may touch the network: DeltaTor is a
 * Tor client, so none of its own requests may leak onto the plain network.
 * A request waits until Tor reports connected and then goes out only
 * through the local SOCKS5 listener (`127.0.0.1:[Config.proxyPort]`). There
 * is deliberately no direct fallback: when Tor never comes up the request
 * simply does not happen (the install counter retries on the next launch,
 * the update check on the next connect), so this app never has a direct
 * fingerprint on the wire.
 */
internal object TorGate {

    /** How long a deferred request may wait for Tor to come up. */
    private const val WAIT_TIMEOUT_MS = 5 * 60_000L
    private const val POLL_INTERVAL_MS = 500L

    /**
     * True when Tor is up and usable: the tunnel reported connected (or a
     * proxy endpoint / proxy chain is live) and it is not mid-teardown or
     * mid-reconnect, where the local SOCKS listener may not answer.
     */
    fun isConnected(): Boolean {
        val s = AppState.state.value
        if (s.stopping || s.reconnecting) return false
        return s.connected ||
            s.socksEndpoint.isNotEmpty() ||
            AppState.chainState.value.status == AppState.ChainStatus.CONNECTED
    }

    /**
     * Polls until Tor is connected or [WAIT_TIMEOUT_MS] passes. The connect
     * counter is launched at the moment the user taps connect, i.e. *before*
     * Tor is up, so it has to wait for the connection instead of failing it.
     */
    suspend fun awaitConnected(): Boolean {
        val deadline = System.currentTimeMillis() + WAIT_TIMEOUT_MS
        while (!isConnected()) {
            if (System.currentTimeMillis() >= deadline) return false
            delay(POLL_INTERVAL_MS)
        }
        return true
    }

    /** SOCKS5 proxy pointing at Tor's local listener; the only route out. */
    fun localProxy(): Proxy =
        Proxy(Proxy.Type.SOCKS, InetSocketAddress("127.0.0.1", Config.proxyPort))
}

/**
 * One GET for one statistic, retried only when the previous attempt really
 * failed.
 *
 * The install and connect numbers are Codeberg release-asset download counters,
 * so the request *is* the event: every request that reaches the asset bumps the
 * number by one. That makes duplicates expensive and retries safe only when
 * the last request genuinely did not complete, which is exactly what this
 * helper enforces:
 *
 *  - attempts run in sequence, never in parallel, and one asset is never
 *    requested twice at the same time (a second caller waits for the first);
 *  - the next attempt happens only after a timeout, a network error, or a
 *    non-success HTTP status -- a 200 ends the loop immediately;
 *  - the body is read into a throwaway buffer and discarded. Nothing is
 *    written to disk, so there is no file to save, clean up, or leak;
 *  - the total number of attempts is bounded, so a machine that is offline
 *    does not spin.
 */
internal object StatBeacon {
    private const val TAG = "StatBeacon"

    /** One try plus three retries. Failures do not count as downloads. */
    private const val MAX_ATTEMPTS = 4
    private const val CONNECT_TIMEOUT_MS = 10_000
    private const val READ_TIMEOUT_MS = 15_000

    private val gates = ConcurrentHashMap<String, Mutex>()

    /** One gate per asset: two callers can never request the same asset at once. */
    private fun gate(name: String): Mutex = synchronized(gates) {
        gates.getOrPut(name) { Mutex() }
    }

    /**
     * Requests [url] until it succeeds or the attempts run out. Returns true
     * only when the asset was actually served.
     */
    suspend fun hit(name: String, url: String, userAgent: String): Boolean =
        withContext(Dispatchers.IO) {
            val mutex = gate(name)
            mutex.withLock {
                for (attempt in 1..MAX_ATTEMPTS) {
                    if (attempt > 1) delay(backoffMs(attempt))
                    // Fail closed: no Tor, no request -- never a direct one.
                    // The first attempt of a connect counter runs before the
                    // tunnel is up, so this waits for it (bounded, see TorGate).
                    if (!TorGate.awaitConnected()) {
                        Log.w(TAG, "$name skipped: Tor not connected")
                        return@withLock false
                    }
                    if (tryOnce(name, url, userAgent)) return@withLock true
                }
                Log.w(TAG, "$name still not counted after $MAX_ATTEMPTS attempts")
                false
            }
        }

    /** 1s, 3s, 7s: long enough to clear a dropped link, short enough to finish. */
    private fun backoffMs(attempt: Int): Long = when (attempt) {
        2 -> 1_000L
        3 -> 3_000L
        else -> 7_000L
    }

    private fun tryOnce(name: String, url: String, userAgent: String): Boolean {
        var conn: HttpURLConnection? = null
        return try {
            val c = (URL(url).openConnection(TorGate.localProxy()) as HttpURLConnection).apply {
                connectTimeout = CONNECT_TIMEOUT_MS
                readTimeout = READ_TIMEOUT_MS
                requestMethod = "GET"
                instanceFollowRedirects = true
                useCaches = false
                setRequestProperty("User-Agent", userAgent)
                setRequestProperty("Accept", "application/octet-stream")
            }
            conn = c
            val code = c.responseCode
            // Read the response out and drop it. The read is what guarantees the
            // transfer finished, and no byte of it ever reaches a file.
            val stream = if (code in 200..299) c.inputStream else c.errorStream
            stream?.use { input ->
                val buffer = ByteArray(4096)
                while (input.read(buffer) != -1) {
                    // Discard: this request is the statistic, not the content.
                }
            }
            if (code in 200..399) {
                Log.i(TAG, "$name counted (HTTP $code)")
                true
            } else {
                Log.w(TAG, "$name attempt got HTTP $code")
                false
            }
        } catch (e: Exception) {
            Log.w(TAG, "$name attempt failed: ${e.message}")
            false
        } finally {
            conn?.disconnect()
        }
    }
}