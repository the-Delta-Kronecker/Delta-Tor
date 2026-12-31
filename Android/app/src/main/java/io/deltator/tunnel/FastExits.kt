package io.deltator.tunnel

import android.content.Context
import android.content.SharedPreferences
import io.deltator.util.AppLog as Log
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.launch
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.net.HttpURLConnection
import java.net.URL
import java.security.MessageDigest
import java.text.SimpleDateFormat
import java.util.Locale
import java.util.TimeZone

/** One exit relay from the shared fast-exits list. */
data class FastExitRelay(
    val fingerprint: String,
    val nickname: String,
    val country: String,
    val observedBandwidth: Long,
    val score: Double,
    val rank: Int
)

/** Snapshot exposed to the drawer UI. */
data class FastExitsStatus(
    val enabled: Boolean = false,
    val count: Int = 0,
    val generatedAt: String = "",
    val stale: Boolean = true,
    val refreshing: Boolean = false,
    val lastError: String? = null
)

/**
 * Shared fast-exit list published by Tor-Bridges-Collector.
 *
 * The list is downloaded from the repository's exits/fast-exits.json, checked
 * against its schema / fingerprint rules / optional SHA-256 file, and cached
 * in the app's filesDir. When the user enables the feature the cached
 * fingerprints are pushed to Tor as ExitNodes (with StrictNodes 0 so Tor can
 * still fall back if every listed relay disappears). A missing, stale, or
 * invalid list never fails a connect: the runner simply leaves the normal
 * exit selection in place.
 */
object FastExits {
    private const val TAG = "FastExits"
    const val JSON_URL =
        "https://raw.githubusercontent.com/the-Delta-Kronecker/Tor-Bridges-Collector/refs/heads/main/exits/fast-exits.json"
    const val SHA256_URL = "$JSON_URL.sha256"

    private const val PREFS = "deltator"
    private const val KEY_ENABLED = "fast_exits_enabled"
    private const val KEY_LAST_REFRESH = "fast_exits_last_refresh_ms"
    private const val MIN_EXITS = 20
    private const val MAX_AGE_MS = 24L * 60 * 60 * 1000
    private const val REFRESH_INTERVAL_MS = 6L * 60 * 60 * 1000
    private const val CONNECT_TIMEOUT_MS = 20_000
    private const val READ_TIMEOUT_MS = 20_000
    private val FINGERPRINT = Regex("^[0-9A-F]{40}$")

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    @Volatile private var prefs: SharedPreferences? = null
    @Volatile private var appContext: Context? = null
    @Volatile private var relays: List<FastExitRelay> = emptyList()
    @Volatile private var generatedAt: String = ""
    @Volatile private var generatedAtMs: Long = 0L
    @Volatile private var refreshing: Boolean = false
    @Volatile private var lastError: String? = null

    private val _status = MutableStateFlow(FastExitsStatus())
    val status: StateFlow<FastExitsStatus> = _status.asStateFlow()

    var enabled: Boolean
        get() = prefs?.getBoolean(KEY_ENABLED, false) ?: false
        set(value) {
            prefs?.edit()?.putBoolean(KEY_ENABLED, value)?.apply()
            Log.i(TAG, "Fast exits ${if (value) "enabled" else "disabled"}")
            publish()
        }

    val count: Int get() = relays.size

    fun init(context: Context) {
        if (appContext != null) return
        val app = context.applicationContext
        appContext = app
        prefs = app.getSharedPreferences(PREFS, Context.MODE_PRIVATE)
        loadCache(app)
        publish()
        if (shouldAutoRefresh()) {
            Log.i(TAG, "Fast exit list is missing or stale; auto-refreshing")
            refresh()
        }
    }

    fun cacheFile(context: Context): File = File(context.filesDir, "fast-exits.json")

    /** Fingerprint file handed to Tor via ConfluxExitFile. */
    fun exitFile(context: Context): File = File(context.filesDir, "fast-exits.txt")

    /**
     * Write the active fingerprints to [exitFile] for Tor's ConfluxExitFile
     * option. Returns the file path, or null when fast exits are
     * disabled/stale/invalid (in which case Tor keeps normal exits).
     */
    fun ensureExitFile(context: Context): String? {
        val fps = activeFingerprints()
        if (fps.isEmpty()) return null
        return try {
            val target = exitFile(context)
            val content = fps.joinToString("\n") + "\n"
            val tmp = File(target.parentFile, "fast-exits.txt.${System.nanoTime()}.tmp")
            tmp.writeText(content)
            try {
                if (!tmp.renameTo(target)) target.writeText(content)
            } finally {
                tmp.delete()
            }
            target.absolutePath
        } catch (e: Exception) {
            Log.w(TAG, "Could not write fast exit file: ${e.message}")
            null
        }
    }

    fun isStale(): Boolean {
        val at = generatedAtMs
        return at <= 0L || System.currentTimeMillis() - at > MAX_AGE_MS
    }

    /** True when the option is on and the cached list is usable. */
    fun isUsable(): Boolean = enabled && relays.size >= MIN_EXITS && !isStale()

    /** Fingerprints for ConfluxExitFile, or empty when normal exit selection applies. */
    fun activeFingerprints(): List<String> {
        if (!isUsable()) return emptyList()
        return relays.map { it.fingerprint }
    }

    /** Why the fast list is not steering right now (for logs/UI). */
    fun fallbackReason(): String? = when {
        !enabled -> "disabled"
        relays.size < MIN_EXITS -> "no valid list cached"
        isStale() -> "cached list is older than 24h"
        else -> null
    }

    fun summary(): String {
        if (relays.isEmpty()) return "No list cached"
        val whenText = generatedAt.ifBlank { "unknown time" }
        return if (isStale()) "${relays.size} relays - stale ($whenText)"
        else "${relays.size} relays - $whenText"
    }

    /** Start a background refresh; no-op when one is already running. */
    fun refresh() {
        if (refreshing) return
        refreshing = true
        lastError = null
        publish()
        scope.launch {
            try {
                refreshInternal()
            } catch (e: Exception) {
                lastError = e.message ?: "refresh failed"
                Log.e(TAG, "Fast exit refresh failed", e)
            } finally {
                refreshing = false
                publish()
            }
        }
    }

    private fun shouldAutoRefresh(): Boolean {
        if (relays.size < MIN_EXITS || generatedAtMs <= 0L) return true
        val now = System.currentTimeMillis()
        if (now - generatedAtMs >= REFRESH_INTERVAL_MS) return true
        val last = prefs?.getLong(KEY_LAST_REFRESH, 0L) ?: 0L
        return last == 0L || now - last >= REFRESH_INTERVAL_MS
    }

    private fun refreshInternal() {
        val app = appContext ?: return
        lastError = null
        val jsonBytes = downloadWithRetry(JSON_URL)
        if (jsonBytes == null || jsonBytes.isEmpty()) {
            lastError = "download failed"
            Log.w(TAG, "Fast exit list download failed; keeping the cached list")
            return
        }

        // The checksum file is optional, but when it is available it must match.
        val shaBytes = downloadOnce(SHA256_URL)
        val shaText = shaBytes?.toString(Charsets.UTF_8).orEmpty()
        val shaMatch = Regex("\\b[0-9a-fA-F]{64}\\b").find(shaText)
        if (shaText.isNotEmpty()) {
            if (shaMatch == null) {
                lastError = "invalid sha256 file"
                Log.w(TAG, "Fast exit checksum file has no valid SHA-256 digest; rejecting download")
                return
            }
            val actual = MessageDigest.getInstance("SHA-256")
                .digest(jsonBytes)
                .joinToString("") { b -> (b.toInt() and 0xff).toString(16).padStart(2, '0') }
            if (!actual.equals(shaMatch.value.lowercase(Locale.US), ignoreCase = true)) {
                lastError = "sha256 mismatch"
                Log.w(TAG, "Fast exit checksum mismatch; rejecting download")
                return
            }
        } else {
            Log.w(TAG, "Fast exit checksum file unavailable; accepting validated JSON")
        }

        val parsed = runCatching { parseAndValidate(jsonBytes) }.getOrElse { e ->
            lastError = e.message ?: "invalid fast exit list"
            Log.w(TAG, "Fast exit list rejected: ${lastError}")
            return
        }

        try {
            val target = cacheFile(app)
            val tmp = File(target.parentFile, "fast-exits.json.tmp")
            tmp.writeBytes(jsonBytes)
            if (!tmp.renameTo(target)) {
                target.writeBytes(jsonBytes)
                tmp.delete()
            }
        } catch (e: Exception) {
            Log.w(TAG, "Could not cache fast exit list: ${e.message}")
        }

        relays = parsed.first
        generatedAt = parsed.second
        generatedAtMs = parsed.third
        prefs?.edit()?.putLong(KEY_LAST_REFRESH, System.currentTimeMillis())?.apply()
        lastError = null
        Log.i(TAG, "Fast exits refreshed: ${relays.size} relays, generated_at $generatedAt")
    }

    private fun loadCache(context: Context) {
        try {
            val file = cacheFile(context)
            if (!file.exists()) {
                Log.i(TAG, "No cached fast exit list yet")
                return
            }
            val parsed = runCatching { parseAndValidate(file.readBytes()) }.getOrElse { e ->
                Log.w(TAG, "Cached fast exit list is invalid: ${e.message}")
                return
            }
            relays = parsed.first
            generatedAt = parsed.second
            generatedAtMs = parsed.third
            Log.i(TAG, "Loaded cached fast exits: ${relays.size} relays, generated_at $generatedAt")
        } catch (e: Exception) {
            Log.w(TAG, "Could not read cached fast exit list: ${e.message}")
        }
    }

    private fun parseAndValidate(bytes: ByteArray): Triple<List<FastExitRelay>, String, Long> {
        val root = JSONObject(String(bytes, Charsets.UTF_8))
        if (root.optInt("schema_version", -1) != 1) {
            throw IllegalArgumentException("unexpected schema_version")
        }
        val exits = root.optJSONArray("exits") ?: throw IllegalArgumentException("missing exits array")
        val declared = root.optInt("count", -1)
        if (declared != exits.length()) {
            throw IllegalArgumentException("count does not match exits length")
        }
        if (declared < MIN_EXITS) {
            throw IllegalArgumentException("only $declared exits (minimum $MIN_EXITS)")
        }
        val generated = root.optString("generated_at", "")
        val generatedMs = parseGeneratedAt(generated)
        val list = ArrayList<FastExitRelay>(exits.length())
        val seen = HashSet<String>()
        for (i in 0 until exits.length()) {
            val item = exits.optJSONObject(i) ?: throw IllegalArgumentException("exit entry is not an object")
            val fp = item.optString("fingerprint", "").trim()
            if (!FINGERPRINT.matches(fp)) {
                throw IllegalArgumentException("invalid fingerprint: $fp")
            }
            if (!seen.add(fp)) {
                throw IllegalArgumentException("duplicate fingerprint: $fp")
            }
            list.add(
                FastExitRelay(
                    fingerprint = fp,
                    nickname = item.optString("nickname", ""),
                    country = item.optString("country", "").uppercase(Locale.US),
                    observedBandwidth = item.optLong("observed_bandwidth", 0L),
                    score = item.optDouble("score", 0.0),
                    rank = item.optInt("rank", 0)
                )
            )
        }
        return Triple(list, generated, generatedMs)
    }

    private fun parseGeneratedAt(value: String): Long {
        if (value.isBlank()) throw IllegalArgumentException("missing generated_at")
        val formats = listOf(
            "yyyy-MM-dd'T'HH:mm:ss'Z'",
            "yyyy-MM-dd'T'HH:mm:ssXXX",
            "yyyy-MM-dd HH:mm:ss"
        )
        for (pattern in formats) {
            try {
                val fmt = SimpleDateFormat(pattern, Locale.US)
                fmt.timeZone = TimeZone.getTimeZone("UTC")
                fmt.isLenient = false
                val date = fmt.parse(value) ?: continue
                return date.time
            } catch (_: Exception) {
                // try the next format
            }
        }
        throw IllegalArgumentException("invalid generated_at")
    }

    private fun publish() {
        _status.value = FastExitsStatus(
            enabled = enabled,
            count = relays.size,
            generatedAt = generatedAt,
            stale = isStale(),
            refreshing = refreshing,
            lastError = lastError
        )
    }

    private fun downloadWithRetry(url: String): ByteArray? {
        for (attempt in 1..2) {
            val bytes = downloadOnce(url)
            if (bytes != null && bytes.isNotEmpty()) return bytes
            if (attempt < 2) {
                try {
                    Thread.sleep(1500)
                } catch (_: InterruptedException) {
                    break
                }
            }
        }
        return null
    }

    private fun downloadOnce(url: String): ByteArray? {
        var conn: HttpURLConnection? = null
        return try {
            Log.i(TAG, "Downloading $url")
            conn = (URL(url).openConnection() as HttpURLConnection).apply {
                connectTimeout = CONNECT_TIMEOUT_MS
                readTimeout = READ_TIMEOUT_MS
                setRequestProperty("User-Agent", "DeltaTor/1.0")
            }
            if (conn.responseCode == HttpURLConnection.HTTP_OK) {
                conn.inputStream.use { it.readBytes() }
            } else {
                Log.w(TAG, "HTTP ${conn.responseCode} for $url")
                null
            }
        } catch (e: Exception) {
            Log.w(TAG, "Download failed for $url: ${e.message}")
            null
        } finally {
            conn?.disconnect()
        }
    }
}
