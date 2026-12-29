package io.deltator

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import io.deltator.tunnel.OvpnNative
import io.deltator.util.AppLog as Log
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Semaphore
import kotlinx.coroutines.sync.withPermit
import kotlinx.coroutines.withContext
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import org.json.JSONArray
import org.json.JSONObject
import java.io.ByteArrayInputStream
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.FileOutputStream
import java.net.InetSocketAddress
import java.net.Proxy
import java.net.URL
import java.util.Locale
import java.util.concurrent.atomic.AtomicInteger
import java.util.zip.ZipInputStream


private const val TAG = "ChainList"

/** The daily-updated ProtonVPN OpenVPN TCP configuration archive. */
private const val CONFIG_URL =
    "https://github.com/the-Delta-Kronecker/ProtonVPN-Configs/raw/refs/heads/main/zips/ProtonVPN_OVPN_TCP.zip"

/** Schema marker for the cached list; an older-format list is discarded. */
private const val LIST_VERSION = 2

/** What an untested/failed measurement is stored as. */
private const val NO_DELAY = -1L

private const val MAX_ARCHIVE_BYTES = 32 * 1024 * 1024

private val COUNTRY_NAMES = mapOf(
    "CA" to "Canada",
    "CH" to "Switzerland",
    "JP" to "Japan",
    "MX" to "Mexico",
    "NL" to "Netherlands",
    "NO" to "Norway",
    "PL" to "Poland",
    "RO" to "Romania",
    "SG" to "Singapore",
    "US" to "United States"
)

/**
 * The ProtonVPN server pool behind the Proxy Chain: fetches the OVPN config
 * archive once a day (direct first, from behind Tor if the direct route is
 * censored away), probes each config with a *real* OpenVPN handshake through
 * Tor, ranks the pool by measured delay, and measures the live chain with a
 * URL request once it exists.
 *
 * The archive contains one .ovpn per server (with the account's OpenVPN
 * credentials embedded inline), so it is cached in app-private storage and
 * never bundled into the APK or printed to logs.
 */
object ProxyChainManager {

    /** A section header for the config sheet: one country, any count. */
    data class Country(val code: String, val name: String)

    data class Server(
        /** Zip entry name, e.g. `nl-free-2.protonvpn.tcp.ovpn`. */
        val id: String,
        val host: String,
        val port: Int,
        val delayMs: Long = NO_DELAY,
        val countryCode: String = "",
        val countryName: String = ""
    ) {
        val key: String get() = id
        val tested: Boolean get() = delayMs >= 0

        /** `nl-free-2.protonvpn.tcp.ovpn` -> `NL-FREE#2`. */
        val displayName: String
            get() {
                val base = id.substringBefore('.').uppercase(Locale.ROOT)
                return Regex("-(\\d+)$").replace(base) { "#" + it.groupValues[1] }
            }
    }

    /** Published for the config sheet, grouped by country and already ranked. */
    data class ListState(
        val servers: List<Server> = emptyList(),
        val updatedAtMillis: Long = 0L,
        val countries: List<Country> = emptyList()
    )

    @Volatile
    private var appContext: Context? = null

    @Volatile
    private var updatedAtMillis = 0L

    /** Section order of the last fetch. */
    @Volatile
    private var countries: List<Country> = emptyList()

    @Volatile
    private var servers: List<Server> = emptyList()

    @Volatile
    var testing: Boolean = false
        private set

    private val _listState = MutableStateFlow(ListState())
    val listState: StateFlow<ListState> = _listState.asStateFlow()

    private val _fetching = MutableStateFlow(false)

    /** True while a config fetch is in flight; the sheet shows it over an empty list. */
    val fetching: StateFlow<Boolean> = _fetching.asStateFlow()

    private fun jsonFile(context: Context) = File(context.filesDir, "proxy_chain.json")
    private fun archiveFile(context: Context) = File(context.filesDir, "proton_ovpn_tcp.zip")

    fun init(context: Context) {
        if (appContext != null) return
        appContext = context.applicationContext
        load(context.applicationContext)
        clearProbes()
    }

    // -------------------------------------------------------------- freshness

    private val ioScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)

    /**
     * Drop every stored probe delay. Runs at app start and whenever the user
     * disconnects, so the sheet only ever carries numbers from this session.
     */
    fun clearProbes() {
        synchronized(listLock) {
            if (servers.none { it.delayMs >= 0 }) return
            servers = servers.map { it.copy(delayMs = NO_DELAY) }
            publish()
        }
        val context = appContext ?: return
        ioScope.launch { save(context) }
        Log.i(TAG, "probe delays cleared")
    }

    // ------------------------------------------------------------------ store

    private fun load(context: Context) {
        try {
            val file = jsonFile(context)
            if (!file.exists()) return
            val root = JSONObject(file.readText())
            if (root.optInt("v", 0) != LIST_VERSION) {
                Log.i(TAG, "cached chain list is from an older format; refetching")
                return
            }
            updatedAtMillis = root.optLong("updated", 0L)
            val countryArray = root.optJSONArray("countries")
            if (countryArray != null) {
                countries = (0 until countryArray.length()).map {
                    val o = countryArray.getJSONObject(it)
                    Country(o.getString("c"), o.getString("n"))
                }
            }
            val array = root.optJSONArray("servers") ?: return
            val parsed = ArrayList<Server>(array.length())
            for (i in 0 until array.length()) {
                val o = array.getJSONObject(i)
                val id = o.optString("id", "")
                if (id.isEmpty()) continue
                parsed.add(
                    Server(
                        id,
                        o.optString("h", ""),
                        o.optInt("p", 443),
                        o.optLong("ms", NO_DELAY),
                        o.optString("cc", ""),
                        o.optString("cn", "")
                    )
                )
            }
            servers = parsed.sortedWith(serverOrder())
            publish()
        } catch (e: Exception) {
            Log.w(TAG, "chain list restore failed: ${e.message}")
        }
    }

    private fun save(context: Context) {
        try {
            val root = JSONObject()
            root.put("v", LIST_VERSION)
            root.put("updated", updatedAtMillis)
            val countryArray = JSONArray()
            countries.forEach {
                val o = JSONObject()
                o.put("c", it.code)
                o.put("n", it.name)
                countryArray.put(o)
            }
            root.put("countries", countryArray)
            val array = JSONArray()
            servers.forEach {
                val o = JSONObject()
                o.put("id", it.id)
                o.put("h", it.host)
                o.put("p", it.port)
                o.put("ms", it.delayMs)
                o.put("cc", it.countryCode)
                o.put("cn", it.countryName)
                array.put(o)
            }
            root.put("servers", array)
            val tmp = File(jsonFile(context).parentFile, "proxy_chain.json.tmp")
            tmp.writeText(root.toString())
            if (jsonFile(context).exists()) jsonFile(context).delete()
            tmp.renameTo(jsonFile(context))
        } catch (e: Exception) {
            Log.w(TAG, "chain list save failed: ${e.message}")
        }
    }

    private fun saveArchive(context: Context, bytes: ByteArray) {
        try {
            val target = archiveFile(context)
            val tmp = File(target.parentFile, target.name + ".tmp")
            FileOutputStream(tmp).use { it.write(bytes) }
            if (target.exists()) target.delete()
            if (!tmp.renameTo(target)) {
                tmp.copyTo(target, overwrite = true)
                tmp.delete()
            }
        } catch (e: Exception) {
            Log.w(TAG, "config archive save failed: ${e.message}")
        }
    }

    private fun publish() {
        _listState.value = ListState(servers, updatedAtMillis, countries)
    }

    private fun serverOrder(): Comparator<Server> =
        compareBy<Server> { countryIndex(it.countryCode) }
            .thenBy { if (it.delayMs < 0) Long.MAX_VALUE else it.delayMs }

    /** List position of a country code: everything undeclared trails the declared. */
    private fun countryIndex(code: String): Int {
        if (code.isBlank()) return Int.MAX_VALUE
        val index = countries.indexOfFirst { it.code == code }
        return if (index < 0) Int.MAX_VALUE - 1 else index
    }

    // ------------------------------------------------------------------ daily

    /** One day, with a margin so an update is not skipped over midnight drift. */
    private const val REFRESH_MILLIS = 20L * 60 * 60 * 1000

    suspend fun updateIfNeeded(context: Context) {
        init(context)
        val freshEnough = servers.isNotEmpty() &&
            System.currentTimeMillis() - updatedAtMillis < REFRESH_MILLIS &&
            archiveFile(context).exists()
        if (freshEnough) return

        updateNow(context)
    }

    /**
     * Fetch, parse, dedupe, keep previous measurements where the key survives.
     */
    suspend fun updateNow(context: Context): Boolean {
        if (!_fetching.compareAndSet(false, true)) return false
        try {
            val bytes = withContext(Dispatchers.IO) { fetchDirect() } ?: run {
                Log.i(TAG, "direct fetch failed, retrying behind Tor")
                withContext(Dispatchers.IO) { fetchBehindTor() }
            } ?: run {
                Log.w(TAG, "config archive fetch failed on both routes")
                return false
            }

            val parsed = parseArchive(bytes)
            if (parsed.isEmpty()) {
                Log.w(TAG, "config archive came back empty")
                return false
            }

            val orderedCountries = linkedMapOf<String, String>()
            parsed.forEach {
                if (it.countryCode.isNotBlank()) orderedCountries.putIfAbsent(it.countryCode, it.countryName)
            }
            countries = orderedCountries.map { Country(it.key, it.value) }

            val previous = servers.associateBy({ it.key }, { it })
            val merged = parsed.map { fresh ->
                val prior = previous[fresh.key]
                if (prior != null) fresh.copy(delayMs = prior.delayMs) else fresh
            }.sortedWith(serverOrder())

            saveArchive(context.applicationContext, bytes)
            updatedAtMillis = System.currentTimeMillis()
            servers = merged
            save(context.applicationContext)
            publish()
            Log.i(TAG, "config archive updated: ${merged.size} servers, ${countries.size} countries")
            return true
        } finally {
            _fetching.value = false
        }
    }

    private fun fetchDirect(): ByteArray? = fetch(viaTor = false)

    private fun fetchBehindTor(): ByteArray? = fetch(viaTor = true)

    private fun fetch(viaTor: Boolean): ByteArray? {
        return try {
            val url = URL(CONFIG_URL)
            val connection = if (viaTor) {
                url.openConnection(
                    Proxy(
                        Proxy.Type.SOCKS,
                        InetSocketAddress("127.0.0.1", Config.proxyPort)
                    )
                )
            } else {
                url.openConnection(Proxy.NO_PROXY)
            }
            connection.connectTimeout = 15_000
            connection.readTimeout = 30_000
            connection.getInputStream().use { input ->
                val out = ByteArrayOutputStream()
                val buffer = ByteArray(16 * 1024)
                var total = 0
                while (true) {
                    val n = input.read(buffer)
                    if (n < 0) break
                    total += n
                    if (total > MAX_ARCHIVE_BYTES) return null
                    out.write(buffer, 0, n)
                }
                out.toByteArray()
            }
        } catch (e: Exception) {
            Log.d(TAG, "fetch (${if (viaTor) "tor" else "direct"}) failed: ${e.message}")
            null
        }
    }

    /**
     * Parses the OVPN archive. Each entry's filename carries the country and
     * server name (`ca-free-7.protonvpn.tcp.ovpn`); the remote lines give the
     * endpoint, with the standard 443 port preferred for display.
     */
    private fun parseArchive(bytes: ByteArray): List<Server> {
        val seen = HashSet<String>()
        val out = ArrayList<Server>()
        val countryPattern = Regex("""^([a-zA-Z]{2})-""")
        ZipInputStream(ByteArrayInputStream(bytes)).use { zip ->
            while (true) {
                val entry = zip.nextEntry ?: break
                val name = entry.name.substringAfterLast('/')
                if (!name.endsWith(".ovpn", ignoreCase = true)) continue
                val text = zip.readBytes().toString(Charsets.UTF_8)
                val remotes = parseRemotes(text)
                if (remotes.isEmpty()) continue
                val chosen = remotes.firstOrNull { it.second == 443 } ?: remotes.first()

                val cc = countryPattern.find(name)?.groupValues?.get(1)?.uppercase(Locale.ROOT).orEmpty()
                val cn = COUNTRY_NAMES[cc] ?: cc
                if (seen.add(name)) {
                    out.add(Server(name, chosen.first, chosen.second, NO_DELAY, cc, cn))
                }
            }
        }
        return out
    }

    private fun parseRemotes(text: String): List<Pair<String, Int>> {
        val out = ArrayList<Pair<String, Int>>()
        text.lineSequence().forEach { raw ->
            val line = raw.trim()
            if (!line.startsWith("remote ")) return@forEach
            val fields = line.split(Regex("""\s+"""))
            if (fields.size < 2) return@forEach
            val host = fields[1].lowercase(Locale.ROOT)
            val port = fields.getOrNull(2)?.toIntOrNull() ?: 443
            if (host.isNotEmpty() && port in 1..65535) out.add(host to port)
        }
        return out
    }

    fun findById(id: String): Server? = servers.firstOrNull { it.id == id }

    /** The raw .ovpn content for a cached server, or null if the archive is gone. */
    fun configText(id: String): String? {
        val context = appContext ?: return null
        val archive = archiveFile(context)
        if (!archive.exists()) return null
        return try {
            ZipInputStream(archive.inputStream().buffered()).use { zip ->
                while (true) {
                    val entry = zip.nextEntry ?: break
                    val name = entry.name.substringAfterLast('/')
                    if (name == id) {
                        return zip.readBytes().toString(Charsets.UTF_8)
                    }
                }
                null
            }
        } catch (e: Exception) {
            Log.w(TAG, "config read failed for $id: ${e.message}")
            null
        }
    }

    // ---------------------------------------------------------------- ranking

    /**
     * The [limit] best servers apart from [excludeId]: ranked by the last real
     * probe, untested ones last. This is what the engine falls back to when a
     * server dies.
     */
    fun bestServers(excludeId: String?, limit: Int): List<Server> {
        return servers
            .filter { it.id != excludeId }
            .sortedBy { if (it.delayMs < 0) Long.MAX_VALUE else it.delayMs }
            .take(limit)
    }

    // ------------------------------------------------------------ probing

    private const val BATCH_SIZE = 10

    private const val PROBE_TIMEOUT_MS = 45_000

    /**
     * Probe every server with a real OpenVPN handshake through Tor,
     * [BATCH_SIZE] at a time.
     */
    suspend fun testAll(): Boolean {
        if (testing) return false
        val pool = servers
        if (pool.isEmpty()) return false
        if (!io.deltator.tunnel.TorSocksBridge.isRunning()) {
            Log.w(TAG, "probe skipped: the Tor bridge is not running")
            return false
        }

        testing = true
        val context = appContext
        AppState.updateChain { it.copy(tested = 0, testTotal = pool.size) }

        try {
            val semaphore = Semaphore(BATCH_SIZE)
            val done = AtomicInteger(0)
            val results = java.util.concurrent.ConcurrentHashMap<String, Long>()

            withContext(Dispatchers.IO) {
                pool.map { server ->
                    launch {
                        semaphore.withPermit {
                            val delay = probeServer(server)
                            if (delay != null) results[server.key] = delay
                            applyDelay(server.key, delay ?: NO_DELAY)
                            val finished = done.incrementAndGet()
                            AppState.updateChain { it.copy(tested = finished) }
                        }
                    }
                }.forEach { it.join() }
            }

            servers = servers
                .map { it.copy(delayMs = results[it.key] ?: NO_DELAY) }
                .sortedWith(serverOrder())
            if (context != null) save(context)
            publish()
            Log.i(TAG, "probe finished: ${results.size}/${pool.size} reachable")
            return results.isNotEmpty()
        } finally {
            testing = false
            AppState.updateChain { it.copy(tested = -1, testTotal = -1) }
        }
    }

    private val listLock = Any()

    /** Writes one measurement and re-publishes, so the sheet re-sorts live. */
    private fun applyDelay(key: String, delayMs: Long) {
        synchronized(listLock) {
            servers = servers
                .map { if (it.key == key) it.copy(delayMs = delayMs) else it }
                .sortedWith(serverOrder())
            publish()
        }
    }

    /**
     * One full OpenVPN handshake against a single server through Tor. Returns
     * the measured handshake time in milliseconds, or null when the server
     * refused, timed out or failed authentication.
     */
    private suspend fun probeServer(server: Server): Long? {
        val text = configText(server.id) ?: return null
        val ms = withContext(Dispatchers.IO) {
            OvpnNative.probe(text, Config.proxyPort, PROBE_TIMEOUT_MS)
        }
        return if (ms > 0) ms.toLong() else null
    }

    // -------------------------------------------------------------- URL test

    /** The request the live chain is measured with. */
    const val DEFAULT_TEST_URL = "http://connectivitycheck.gstatic.com/generate_204"

    private const val URL_TIMEOUT_MS = 10_000

    /**
     * The delay the *live* chain adds, measured with an actual HTTP fetch
     * bound to the TRANSPORT_VPN network the chain interface created.
     */
    suspend fun measureChainUrl(): Int {
        val context = appContext ?: return -1
        val connectivity = context.getSystemService(ConnectivityManager::class.java)
            ?: return -1

        val vpnNetwork = connectivity.allNetworks.firstOrNull { network ->
            val caps = connectivity.getNetworkCapabilities(network)
            caps != null && caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
        } ?: return -1

        return withContext(Dispatchers.IO) {
            val startedAt = android.os.SystemClock.elapsedRealtime()
            try {
                val connection = vpnNetwork.openConnection(URL(Config.chainTestUrl))
                connection.connectTimeout = URL_TIMEOUT_MS
                connection.readTimeout = URL_TIMEOUT_MS
                connection.getInputStream().use { stream ->
                    val buffer = ByteArray(4096)
                    while (stream.read(buffer) != -1) { /* drain */ }
                }
                (android.os.SystemClock.elapsedRealtime() - startedAt).toInt()
            } catch (e: Exception) {
                Log.w(TAG, "chain URL test failed: ${e.message}")
                -1
            }
        }
    }
}

/**
 * The daily auto-update of the ProtonVPN config pool. Runs even when the app
 * is closed, so the list the chain falls back on stays fresh.
 */
class ProxyChainWorker(
    context: Context,
    params: androidx.work.WorkerParameters,
) : androidx.work.CoroutineWorker(context, params) {

    override suspend fun doWork(): androidx.work.ListenableWorker.Result {
        return try {
            ProxyChainManager.updateIfNeeded(applicationContext)
            androidx.work.ListenableWorker.Result.success()
        } catch (e: Exception) {
            Log.w(TAG, "worker update failed: ${e.message}")
            if (runAttemptCount < 3) {
                androidx.work.ListenableWorker.Result.retry()
            } else {
                androidx.work.ListenableWorker.Result.success()
            }
        }
    }
}
