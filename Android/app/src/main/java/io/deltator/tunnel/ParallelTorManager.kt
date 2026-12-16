package io.deltator.tunnel

import android.content.Context
import io.deltator.util.AppLog as Log
import kotlinx.coroutines.delay
import kotlinx.coroutines.withContext
import kotlinx.coroutines.Dispatchers
import java.io.BufferedReader
import java.io.InputStreamReader
import java.net.HttpURLConnection
import java.net.URL
import java.util.concurrent.atomic.AtomicLong

/**
 * Races four Tor clients against each other:
 *
 *  - [TRANSPORT_VANILLA]: direct (no pluggable transport) bridges
 *  - [TRANSPORT_OBFS4]: obfs4 bridges via lyrebird
 *  - [TRANSPORT_WEBTUNNEL]: webtunnel (HTTP CONNECT over TLS) bridges via lyrebird
 *  - [TRANSPORT_MEMORY]: the bridges that provably worked last time, in any
 *    transport (see [BridgeMemory])
 *
 * The first three always start with their full bridge list. The memory runner
 * only joins once something has been proven; from then on it usually wins in
 * seconds because Tor tries bridges in roughly listed order and gives up fast on
 * the dead ones. Whenever a runner reaches 100%, the bridges it proved are added
 * to its pool so the next connect starts from them.
 *
 * When the user picks one transport instead of auto, that transport still gets
 * its memory twin: `webtunnel` races `webtunnel-memory` side by side, with the
 * twin carrying only the webtunnel bridges that worked before. Nothing about the
 * picked mode changes; the proven set just gets its own second chance.
 *
 * [TRANSPORT_FRESH] is the one mode that is several bridge lists at once: the
 * collector's six 72-hour files (vanilla, obfs4, webtunnel, each in an IPv4 and
 * an IPv6 variant) are merged into a single list and handed to one runner, which
 * starts lyrebird for whichever pluggable transports it finds in there. Tor then
 * races the whole mixed set itself, so `fresh` is one runner and not six.
 *
 * [TRANSPORT_COMBINED] is the same idea over the *big* lists: every cached
 * bridge the app has except fresh, merged the same way into one runner. It keeps
 * no list of its own, so its size is just the sum of the ones it covers.
 *
 * Bridge lists are fetched from the Tor-Bridges-Collector repository at runtime.
 * The runner whose Tor reports "Bootstrapped 100%" first wins; the other three
 * are stopped immediately.
 */
object ParallelTorManager {
    private const val TAG = "ParallelTorManager"

    const val TRANSPORT_VANILLA = "vanilla"
    const val TRANSPORT_OBFS4 = "obfs4"
    const val TRANSPORT_WEBTUNNEL = "webtunnel"
    const val TRANSPORT_SNOWFLAKE = "snowflake"
    const val TRANSPORT_DNSTT = "dnstt"
    const val TRANSPORT_MEEK_LITE = "meek_lite"
    const val TRANSPORT_FRESH = "fresh"
    const val TRANSPORT_COMBINED = "combined"
    const val TRANSPORT_DIRECT = "direct"
    const val TRANSPORT_MEMORY = "memory"

    /** Selectable connect modes. [TRANSPORT_MEMORY] is a runner, not a mode. */
    const val TRANSPORT_AUTO = "auto"
    const val TRANSPORT_CUSTOM = "custom"
    val MODES = listOf(
        TRANSPORT_COMBINED,
        TRANSPORT_AUTO,
        TRANSPORT_FRESH,
        TRANSPORT_VANILLA,
        TRANSPORT_OBFS4,
        TRANSPORT_WEBTUNNEL,
        TRANSPORT_SNOWFLAKE,
        TRANSPORT_MEEK_LITE,
        TRANSPORT_DNSTT,
        TRANSPORT_DIRECT,
        TRANSPORT_CUSTOM
    )

    /**
     * The transports auto mode may race, and the fallback for it when the stored
     * set is blank or stale.
     *
     * Deliberately not `BRIDGE_SOURCES.keys`: [TRANSPORT_FRESH] is in there, but
     * auto racing it would be pointless -- fresh is every list at once, so it
     * would just be a slower copy of the other three racing each other.
     */
    val AUTO_SOURCES = listOf(
        TRANSPORT_VANILLA,
        TRANSPORT_OBFS4,
        TRANSPORT_WEBTUNNEL,
        TRANSPORT_SNOWFLAKE
    )

    /**
     * What [TRANSPORT_COMBINED] is built from: vanilla, obfs4 and webtunnel.
     *
     * Not fresh, which is the small 72-hour set and a mode of its own, and not
     * snowflake. Snowflake is left out because its list is two lines of
     * documentation placeholders rather than a real set, so including it adds a
     * runner that has nothing to offer and a transport lyrebird cannot serve. It
     * is still there as its own mode and still races in auto, where a failure
     * costs nothing because it is racing beside others.
     *
     * Unlike the others this is not a cached list of its own. It is the other
     * lists, so it is resolved from their caches at connect time and its count in
     * the bridge stats is their sum: one number to keep right instead of a fifth
     * copy of the same bridges on disk.
     */
    val COMBINED_SOURCES = listOf(
        TRANSPORT_VANILLA,
        TRANSPORT_OBFS4,
        TRANSPORT_WEBTUNNEL
    )

    /**
     * Suffix of the memory twin runner. Every transport a user can select on its
     * own also gets a `<transport>-memory` companion, so choosing e.g. webtunnel
     * races the full webtunnel list *and* the webtunnel bridges that provably
     * worked before, instead of leaving that knowledge unused.
     */
    const val MEMORY_SUFFIX = "-memory"

    /**
     * How many remembered bridges a memory runner connects on.
     *
     * The newest fifty, in the order they were proven, and deliberately not
     * shuffled. A pool is already ranked -- [BridgeMemory] puts each connect's
     * proven bridges at the front and drops the oldest past its ceiling -- so
     * shuffling a pool throws away the only information it carries to try a bridge
     * the app knows is older than one that just worked. Fifty is a list Tor can
     * get through without spending minutes on it, and the rest of the pool waits
     * for a later connect to prove itself again and move up.
     */
    const val MEMORY_RUNNER_LINES = 50

    fun memoryNameFor(transport: String): String = "$transport$MEMORY_SUFFIX"

    /**
     * Whether this runner exists only to reuse remembered bridges: the mixed
     * `memory` runner or any `<transport>-memory` twin. Those are the runners the
     * [shuffled] order does not apply to.
     */
    fun isMemoryRunner(name: String): Boolean =
        name == TRANSPORT_MEMORY || name.endsWith(MEMORY_SUFFIX)

    /** The newest [MEMORY_RUNNER_LINES] of a pool, which is what it arrives as. */
    private fun memoryRunnerLines(lines: String): String =
        lines.lineSequence().filter { it.isNotBlank() }.take(MEMORY_RUNNER_LINES).joinToString("\n")

    /** The real transport behind a runner name (`webtunnel-memory` -> `webtunnel`). */
    fun baseTransportOf(name: String): String =
        name.substringBefore(CopySep).substringBefore(MEMORY_SUFFIX)

    /**
     * Separator between a mode and its copy index (`combined~2`).
     *
     * Deliberately not `#`: the runner name becomes the Tor data-directory path
     * (`tor_data_combined~2`), and Tor's torrc parser treats `#` as the start of a
     * comment wherever it appears -- mid-token included. With `#` every copy's
     * `DataDirectory` truncated back to the first copy's path, so copies 2 and 3
     * hit that directory's lock, Tor refused to start, and only copy 1 survived.
     * `~` is not special to torrc and is safe in a path.
     */
    private const val CopySep = "~"

    /**
     * The name of the [index]th copy of one mode.
     *
     * The first copy keeps the plain mode name so the log and the pool read
     * normally; the rest carry `~2`, `~3`, and so on. [baseTransportOf] strips
     * that suffix, so every copy still files its proven bridges under the real
     * transport in the memory pool.
     */
    private fun copyName(mode: String, index: Int): String =
        if (index <= 1) mode else "$mode$CopySep$index"

    private const val BRIDGE_BASE_URL =
        "https://raw.githubusercontent.com/center2055/OnionHop-Bridges-Collector/refs/heads/main/bridge"

    /**
     * Remote bridge lists per transport. webtunnel is published as two files and
     * both are used: they are merged into a single list before anything is handed
     * to Tor. Every list is also bundled in the APK, so the bundled copy is the
     * first fallback before the network is tried.
     */
    val BRIDGE_SOURCES: Map<String, List<String>> = mapOf(
        TRANSPORT_VANILLA to listOf("$BRIDGE_BASE_URL/vanilla.txt"),
        TRANSPORT_OBFS4 to listOf("$BRIDGE_BASE_URL/obfs4.txt"),
        TRANSPORT_WEBTUNNEL to listOf(
            "$BRIDGE_BASE_URL/webtunnel.txt",
            "$BRIDGE_BASE_URL/webtunnel_ipv6.txt"
        ),
        TRANSPORT_SNOWFLAKE to listOf("$BRIDGE_BASE_URL/snowflake.txt"),
        TRANSPORT_DNSTT to listOf("$BRIDGE_BASE_URL/dnstt.txt"),
        TRANSPORT_MEEK_LITE to listOf("$BRIDGE_BASE_URL/meek-azure.txt"),
        TRANSPORT_FRESH to listOf(
            "$BRIDGE_BASE_URL/webtunnel_72h.txt",
            "$BRIDGE_BASE_URL/vanilla_72h.txt",
            "$BRIDGE_BASE_URL/obfs4_72h.txt",
            "$BRIDGE_BASE_URL/obfs4_ipv6_72h.txt",
            "$BRIDGE_BASE_URL/webtunnel_ipv6_72h.txt",
            "$BRIDGE_BASE_URL/vanilla_ipv6_72h.txt"
        )
    )

    /**
     * The same files are bundled in the APK under assets/bridges/, so a connect
     * works on the first launch and while the network is unavailable. The asset
     * name is the last path segment of its URL, so the two lists can never drift
     * apart.
     */
    const val BUNDLED_ASSET_DIR = "bridges"

    /**
     * Modes with a bridge list of their own, which are exactly the modes that get
     * a memory twin. [TRANSPORT_COMBINED] has no list on disk but does have
     * bridges, so it belongs here even though it is not in [BRIDGE_SOURCES].
     */
    val TWINNED_MODES: Set<String> = BRIDGE_SOURCES.keys + TRANSPORT_COMBINED

    /**
     * How long auto waits on one step before dropping it, and how long the first-run
     * check's rounds are capped at.
     *
     * Ten seconds is roughly how long a Tor core needs to either climb past the first
     * directory fetch or prove it is stuck. Auto gives each transport (and its memory
     * twin) that window; if neither moved a single percent in it, the transport is
     * dropped and the next step starts. A step that is climbing keeps its window --
     * the clock only runs out on a step that has gone quiet.
     */
    private const val STAGGER_MS = 10_000L

    /**
     * Past this percentage, a quiet step is no longer escalated.
     *
     * A step that has reached half way has proved it is on a path that works, and
     * the rest of its bootstrap is the Tor network taking its time rather than the
     * transport being blocked. Ten silent seconds there is not a stall, so the step
     * is held and left to finish instead of being dropped for the next transport.
     * Below it, silence still means "try the next one".
     */
    private const val HOLD_PERCENT = 50

    /**
     * One step of auto's escalation: a transport, its own memory twin, and whether
     * that twin exists at all.
     *
     * [twinLines] is null when the pool for [base] has nothing proven yet, which is
     * always the case on a fresh install. That is not an error: the step is then the
     * transport alone, and nothing downstream may assume the twin is there.
     */
    private data class AutoStep(
        val base: String,
        val baseLines: String,
        val twinName: String,
        val twinLines: String?
    )

    fun bundledAssetName(url: String): String = url.substringAfterLast('/')

    private const val RACE_TIMEOUT_MS = 1_800_000L

    /** A recovery restart is expected to be quick: proven bridges, same port. */
    private const val RECOVERY_TIMEOUT_MS = 120_000L
    private const val POLL_INTERVAL_MS = 1_000L
    private const val PORT_FREE_TIMEOUT_MS = 15_000L
    private const val PORT_FREE_POLL_MS = 250L

    /** Runners take basePort+1 .. basePort+[MAX_PORT_OFFSET]. */
    private const val MAX_PORT_OFFSET = 39

    /**
     * A runner's `DNSPort` is its `SocksPort` plus this offset. The socks ports
     * cover +1..+19, so the resolver ports land on +21..+39: disjoint, and both
     * ends of the range fit inside [MAX_PORT_OFFSET] so the pre-connect sweep and
     * the teardown wait cover them exactly like the socks ports.
     */
    const val DNS_PORT_OFFSET = 20

    /** The `DNSPort` that belongs to a runner listening on [socksPort]. */
    fun dnsPortFor(socksPort: Int): Int = socksPort + DNS_PORT_OFFSET

    /**
     * The whole port reservation of a connect: [basePort] itself, the app's
     * TUN<->Tor bridge port, plus every runner offset [runnerPorts] maps onto it
     * and each runner's `DNSPort` ([dnsPortFor]). Every single source that
     * asserts this range -- the teardown wait in [stopAllAndWait] and the
     * pre-connect sweep in [ConnectCleanup] -- reads it from here, so a change to
     * [MAX_PORT_OFFSET] cannot leave a second copy of the range behind.
     */
    fun reservedPorts(basePort: Int): List<Int> =
        (basePort..basePort + MAX_PORT_OFFSET).toList()

    /**
     * The same lines in a new order.
     *
     * Blank lines are dropped instead of being shuffled about, since nothing reads
     * them. Each runner is shuffled on its own, so two runners racing in the same
     * connect do not hand Tor the same sequence. Memory runners are not passed
     * through here at all; see [isMemoryRunner].
     */
    private fun shuffled(lines: String): String =
        lines.lineSequence().filter { it.isNotBlank() }.toList().shuffled().joinToString("\n")

    /**
     * The fixed runner<->port assignment. It is a function of [basePort] only, so a
     * runner keeps the same port across a recovery, and a runner that was not part
     * of the last race still has a known, reserved port to be restarted on.
     */
    private fun runnerPorts(basePort: Int): Map<String, Int> = mapOf(
        TRANSPORT_VANILLA to basePort + 1,
        TRANSPORT_OBFS4 to basePort + 2,
        TRANSPORT_WEBTUNNEL to basePort + 3,
        TRANSPORT_MEMORY to basePort + 4,
        TRANSPORT_SNOWFLAKE to basePort + 5,
        TRANSPORT_CUSTOM to basePort + 6,
        TRANSPORT_DIRECT to basePort + 7,
        memoryNameFor(TRANSPORT_VANILLA) to basePort + 8,
        memoryNameFor(TRANSPORT_OBFS4) to basePort + 9,
        memoryNameFor(TRANSPORT_WEBTUNNEL) to basePort + 10,
        memoryNameFor(TRANSPORT_SNOWFLAKE) to basePort + 11,
        TRANSPORT_FRESH to basePort + 12,
        memoryNameFor(TRANSPORT_FRESH) to basePort + 13,
        TRANSPORT_COMBINED to basePort + 14,
        memoryNameFor(TRANSPORT_COMBINED) to basePort + 15,
        TRANSPORT_DNSTT to basePort + 16,
        memoryNameFor(TRANSPORT_DNSTT) to basePort + 17,
        TRANSPORT_MEEK_LITE to basePort + 18,
        memoryNameFor(TRANSPORT_MEEK_LITE) to basePort + 19
    )


    private val runnersLock = Any()
    @Volatile private var runners = mutableMapOf<String, TorRunner>()

    /**
     * Bridge lines and ports of the last race, kept so a recovery can rebuild the
     * winning transport without going back to the network for its bridge list.
     */
    @Volatile private var lastPlans: Map<String, String> = emptyMap()
    @Volatile private var lastPorts: Map<String, Int> = emptyMap()

    /**
     * Bumped whenever the runner map is emptied. A start captures it and checks
     * it every poll, so a stop or a second connect that empties the map under a
     * running race is reported as the supersession it is, instead of the race
     * waking up to an empty snapshot and blaming the transports it was watching.
     */
    private val generation = AtomicLong(0)

    /** Current bootstrap % per transport (-1 = failed). Safe for UI reads. */
    fun progressSnapshot(): Map<String, Int> = synchronized(runnersLock) {
        runners.mapValues { (_, r) -> if (r.failed != null) -1 else r.progress() }
    }

    fun isBusy(): Boolean = synchronized(runnersLock) {
        runners.values.any { it.started && (it.failed == null || !it.ready) && it.isRunning() }
    }

    /**
     * Fetch bridge lists, launch every runner and wait for the first to reach
     * 100% bootstrap. Returns the winning [TorRunner]; the losers are stopped and
     * their processes torn down.
     *
     * @param basePort the app's own TUN<->Tor bridge port. It is reserved and NOT
     *        handed to any runner: the runners take basePort+1 .. basePort+7, so a
     *        runner that wins can never hold the port the bridge needs to bind.
     * @param autoTransports the transports auto mode may race, **in the user's
     *        stagger order**. A list rather than a set because position decides when
     *        each one starts (see [STAGGER_MS]); ignored by every other mode, which
     *        always runs exactly one transport.
     * @param onProgress called every [POLL_INTERVAL_MS] with a live snapshot,
     *        including runners that have not finished starting yet.
     * @param runMemory whether to race the proven bridges as well. False starts
     *        the chosen mode's runner alone. It does not stop the log being read:
     *        whatever proves itself on this connect is still recorded into the
     *        pool for its transport, it just does not get raced for this one.
     * @param plan overrides what to race: an explicit list of transports, in the
     *        order they should be started, duplicates allowed. Null (every normal
     *        connect) builds the plan from [transportMode]. The first-run check
     *        passes `[webtunnel, webtunnel, obfs4]` so it explores webtunnel two
     *        ways at once with obfs4 beside them. When set, memory twins are not
     *        raced: the check is about which path works now, not about the pool.
     */
    suspend fun race(
        context: Context,
        basePort: Int,
        sessionId: Int,
        transportMode: String,
        customBridges: String,
        autoTransports: List<String>,
        runMemory: Boolean = true,
        plan: List<String>? = null,
        onProgress: (Map<String, TorRunner>) -> Unit
    ): TorRunner {
        stopAll()

        // Unknown or missing values fall back to auto, so a stale preference can
        // never leave the user with no way to connect.
        val mode = transportMode.lowercase().let {
            if (it in MODES) it else TRANSPORT_AUTO
        }
        val customLines = customBridges.lineSequence()
            .map { it.trim() }
            .filter { it.isNotEmpty() && !it.startsWith("#") }
            .toList()

        if (mode == TRANSPORT_CUSTOM && customLines.isEmpty()) {
            stopAll()
            throw RuntimeException("No custom bridges provided")
        }

        // Auto races exactly what the user ticked, in the order they arranged it. A
        // blank or fully stale list falls back to the default order so auto can
        // never end up with nothing. Kept as a List: the position is the stagger
        // order, so collapsing it to a Set here would throw away the only thing
        // that decides which transport starts first.
        val autoNames = autoTransports
            .filter { it in AUTO_SOURCES }
            .distinct()
            .ifEmpty { AUTO_SOURCES.toList() }

        // Only the lists this mode actually needs are resolved, which keeps a
        // direct connect from waiting on any download at all. An explicit plan
        // overrides the mode entirely: the lists fetched are exactly the distinct
        // transports it names.
        val needed = when {
            mode == TRANSPORT_COMBINED -> COMBINED_SOURCES.toSet()
            plan != null -> plan.filter { it in BRIDGE_SOURCES }.toSet()
            mode == TRANSPORT_AUTO -> autoNames.toSet()
            mode == TRANSPORT_DIRECT -> emptySet()
            mode == TRANSPORT_CUSTOM -> emptySet()
            mode == TRANSPORT_COMBINED -> COMBINED_SOURCES.toSet()
            else -> setOf(mode)
        }
        val fetched = if (mode == TRANSPORT_CUSTOM) {
            mapOf(TRANSPORT_CUSTOM to customLines.joinToString("\n"))
        } else {
            withContext(Dispatchers.IO) { fetchBridgeLines(context, needed) }
        }

        // Combined has no list of its own, so it is assembled here out of the
        // lists it covers. Merged rather than concatenated: the merge alternates
        // between the sources and drops repeats by fingerprint, so the per-runner
        // line cap in TorRunner takes an even slice of vanilla, obfs4, webtunnel
        // and snowflake instead of the first hundred vanilla bridges.
        val combinedLines = if (mode == TRANSPORT_COMBINED) {
            mergeBridgeLists(COMBINED_SOURCES.mapNotNull { fetched[it] })
        } else {
            null
        }
        if (combinedLines != null) {
            val n = combinedLines.lines().count { it.isNotBlank() }
            Log.i(TAG, "Combined-Bridge: $n bridge(s) from ${COMBINED_SOURCES.joinToString("/")}")
            Log.transport(sessionId, TRANSPORT_COMBINED, 'I', TAG, "combined list: $n bridge(s)")
        }
        val lines = if (combinedLines != null) {
            fetched + (TRANSPORT_COMBINED to combinedLines)
        } else {
            fetched
        }

        // The memory runner, in the two shapes it can take:
        //  - auto with several transports: one mixed runner over every pool
        //  - a single selected transport (or auto that resolved to one): a twin
        //    of that very transport, `webtunnel-memory` next to `webtunnel`
        // Direct and custom mode have no memory twin: there are no bridges to
        // remember, or the user asked for one exact set.
        //
        // With runMemory off there is no memory runner in any shape, so a connect
        // is exactly the mode that was chosen and one runner's worth of bridges.
        // Auto does not use either shape below: it races each transport together
        // with its own memory twin, one transport at a time (see the steps built
        // further down). Both remain for the single-mode paths.
        val singleTransport: String? = if (mode in TWINNED_MODES) mode else null
        val twinMemoryLines =
            if (runMemory) singleTransport?.let { BridgeMemory.bridgeLinesFor(context, lines, it) } else null
        val twinName = singleTransport?.let { memoryNameFor(it) }
        if (twinMemoryLines != null && twinName != null) {
            val n = twinMemoryLines.lines().count { it.isNotBlank() }
            Log.i(TAG, "Memory twin: $n proven $singleTransport bridge(s) for $twinName")
            Log.transport(
                sessionId, twinName, 'I', TAG,
                "reusing $n previously proven $singleTransport bridge(s)"
            )
        }
        if (!runMemory) {
            // Only the runners are off. The runner that does start still reads its
            // own log and still records what worked, so the pools for this
            // transport keep filling from this connect; only the chance to connect
            // through a remembered bridge is gone.
            Log.i(TAG, "Memory runner: off by choice, racing the selected mode only")
            Log.i(TAG, "Memory runner: proven bridges from this connect are still recorded")
        }

        // Auto's steps: one per ticked transport, in the user's order, and each step is
        // the transport plus its own memory twin. They are not all planned up front:
        // only step 0 is built here, and the race promotes to the next step when the
        // current one stops making progress (see the poll loop). Building the twin's
        // lines needs the transport's own pool, which is read here once per step.
        val autoSteps = if (mode == TRANSPORT_AUTO && plan == null) {
            autoNames.map { base ->
                val twin = memoryNameFor(base)
                val twinLines = if (runMemory) BridgeMemory.bridgeLinesFor(context, lines, base) else null
                AutoStep(
                    base = base,
                    baseLines = lines[base] ?: "",
                    twinName = twin,
                    // A twin with no proven bridges is simply absent: the step is the
                    // transport alone, and nothing downstream assumes the twin
                    // exists. That is what keeps a fresh install (empty pools) from
                    // failing at start-up.
                    twinLines = twinLines?.takeIf { it.isNotBlank() }
                )
            }
        } else {
            emptyList()
        }

        // basePort belongs to the app's TUN bridge, so the runners start above it.
        val allPorts = runnerPorts(basePort)
        val plans = buildList {
            if (plan != null) {
                // An explicit plan: the transports the caller named, in that order,
                // duplicates kept. A duplicate gets the `~N` copy name so its data
                // directory and log file are its own (see CopySep), and
                // baseTransportOf strips that suffix so both copies still file their
                // proven bridges under the real transport. Memory twins are
                // deliberately not planned here: the check is about which path works
                // now, not about the pool.
                val seen = mutableMapOf<String, Int>()
                for (name in plan) {
                    val n = (seen[name] ?: 0) + 1
                    seen[name] = n
                    add(copyName(name, n) to (lines[name] ?: ""))
                }
            } else {
                when (mode) {
                    // Auto plans nothing here: its runners come from the step the
                    // race is on, promoted as the race escalates.
                    TRANSPORT_AUTO -> {}
                    TRANSPORT_FRESH -> add(TRANSPORT_FRESH to (lines[TRANSPORT_FRESH] ?: ""))
                    TRANSPORT_COMBINED -> add(TRANSPORT_COMBINED to (lines[TRANSPORT_COMBINED] ?: ""))
                    TRANSPORT_VANILLA -> add(TRANSPORT_VANILLA to (lines[TRANSPORT_VANILLA] ?: ""))
                    TRANSPORT_OBFS4 -> add(TRANSPORT_OBFS4 to (lines[TRANSPORT_OBFS4] ?: ""))
                    TRANSPORT_WEBTUNNEL -> add(TRANSPORT_WEBTUNNEL to (lines[TRANSPORT_WEBTUNNEL] ?: ""))
                    TRANSPORT_SNOWFLAKE -> add(TRANSPORT_SNOWFLAKE to (lines[TRANSPORT_SNOWFLAKE] ?: ""))
                    TRANSPORT_DNSTT -> add(TRANSPORT_DNSTT to (lines[TRANSPORT_DNSTT] ?: ""))
                    TRANSPORT_MEEK_LITE -> add(TRANSPORT_MEEK_LITE to (lines[TRANSPORT_MEEK_LITE] ?: ""))
                    TRANSPORT_DIRECT -> add(TRANSPORT_DIRECT to "")
                    TRANSPORT_CUSTOM -> add(TRANSPORT_CUSTOM to (lines[TRANSPORT_CUSTOM] ?: ""))
                }
                if (twinMemoryLines != null && twinName != null) {
                    add(twinName to twinMemoryLines)
                }
            }
        }

        // Ports, in two shapes that must not be mixed.
        //
        // With no explicit plan, the fixed map decides: a name keeps the same port
        // across a recovery, and every mode's runners are already in it.
        //
        // With a plan, ports are purely positional -- basePort+1, +2, +3 ... in plan
        // order -- because the plan may name the same transport twice (`webtunnel`,
        // `webtunnel~2`) and one of those names is not in the map. Deriving some
        // entries from the map and some positionally is what broke the check the
        // first time: `webtunnel~2` was handed the next free slot (+2) while `obfs4`
        // took its map port, which was also +2, so the two collided and only one
        // webtunnel ever started. Purely positional, there is nothing to collide.
        val portsForPlans = if (plan != null) {
            plans.mapIndexed { index, (name, _) -> name to basePort + 1 + index }.toMap()
        } else {
            allPorts
        }

        // One runner's start, so every path below cannot drift apart. The port is passed
        // in rather than looked up, because auto's runners are not in the fixed map
        // until they are started.
        fun startRunner(name: String, bridgeLines: String, port: Int) {
            val runner = TorRunner(
                context,
                name,
                port,
                dnsPortFor(port),
                bridgeLines
            )
            synchronized(runnersLock) { runners[name] = runner }
            val bridgeCount = bridgeLines.lines().count { it.isNotBlank() }
            Log.transport(sessionId, name, 'I', TAG, "starting ($bridgeCount bridges)")
            val result = runner.start()
            if (result.isFailure) {
                val reason = result.exceptionOrNull()?.message ?: "failed to start"
                runner.failed = reason
                Log.transport(sessionId, name, 'E', TAG, "failed to start: $reason")
                Log.e(TAG, "$name failed to start: $reason")
            } else {
                Log.transport(sessionId, name, 'I', TAG, "tor + transport started")
            }
        }

        // Bumped whenever a stop or a newer connect empties the runner map, which
        // makes auto's poll loop unwind instead of reading an empty snapshot it did
        // not expect.
        val gen = beginRunners()

        if (plan != null || mode != TRANSPORT_AUTO) {
            // Everything except auto plans its runners up front and starts them
            // together -- the check's webtunnel x2 + obfs4, and every single mode.
            // Starting them one after another would serialise the slowest part (each
            // start() waits up to ten seconds for lyrebird's CMETHODS DONE), so they
            // go on their own threads.
            if (plans.isEmpty()) {
                stopAll()
                throw RuntimeException("No bridges available for $mode")
            }
            val preparedPlans = plans.map { (name, bridgeLines) ->
                if (isMemoryRunner(name)) name to memoryRunnerLines(bridgeLines)
                else name to shuffled(bridgeLines)
            }
            lastPlans = plans.toMap()
            lastPorts = portsForPlans.filterKeys { it in plans.map { p -> p.first }.toSet() }
            if (preparedPlans.size == 1) {
                val (onlyName, onlyLines) = preparedPlans.first()
                startRunner(onlyName, onlyLines, portsForPlans.getValue(onlyName))
            } else {
                val starters = preparedPlans.map { (name, bridgeLines) ->
                    Thread(
                        { startRunner(name, bridgeLines, portsForPlans.getValue(name)) },
                        "race-start-$name"
                    ).also { it.start() }
                }
                starters.forEach { it.join() }
            }
        }

        // Auto's escalation state. [autoStep] indexes [autoSteps]; the runners of
        // the current step are the ones in the map. [stepStartedAt] and
        // [stepBestPercent] are what "no progress for ten seconds" is measured
        // against, so a step is only dropped when it genuinely stalls.
        var autoStep = 0
        var stepStartedAt = 0L
        var stepBestPercent = -1

        // Auto fills lastPlans/lastPorts per started runner (below), so clear them
        // for this connect first: a recovery only ever wants the runners this race
        // actually started, and a stale entry from a previous connect would let it
        // rebuild a runner nobody is holding.
        if (mode == TRANSPORT_AUTO && plan == null) {
            lastPlans = emptyMap()
            lastPorts = emptyMap()
        }

        /** Start auto step [index]: its transport and its memory twin, together. */
        fun startAutoStep(index: Int) {
            val step = autoSteps.getOrNull(index) ?: return
            Log.i(TAG, "Auto step ${index + 1}/${autoSteps.size}: ${step.base}" +
                if (step.twinLines != null) " + ${step.twinName}" else " (no memory twin)")
            Log.transport(sessionId, step.base, 'I', TAG,
                "auto step ${index + 1}/${autoSteps.size}: starting with" +
                    (if (step.twinLines != null) " its memory twin" else " no memory twin"))
            // Ports come from the low end of the reserved range, skipping any that a
            // runner carried over from the previous step is still holding: a memory
            // twin that was kept is still listening, so handing its port to the new
            // transport would kill one of them. Copied under the lock so a concurrent
            // stop cannot change the set mid-read.
            val taken = synchronized(runnersLock) {
                runners.values.map { it.torSocksPort }.toSet()
            }
            var next = basePort + 1
            fun claimPort(): Int {
                while (next in taken) next++
                return next++
            }
            val basePort_ = claimPort()
            val baseLines = shuffled(step.baseLines)
            // Recorded like any other race, so a link-loss recovery can rebuild this
            // exact runner on its exact port without a full reconnect. Auto never
            // went through the up-front plan block that normally fills these, so
            // without this a recovery of an auto winner would fail with "no cached
            // bridges for ...".
            lastPlans = lastPlans + (step.base to baseLines)
            lastPorts = lastPorts + (step.base to basePort_)
            startRunner(step.base, baseLines, basePort_)
            if (step.twinLines != null) {
                val twinPort = claimPort()
                val twinBody = memoryRunnerLines(step.twinLines)
                lastPlans = lastPlans + (step.twinName to twinBody)
                lastPorts = lastPorts + (step.twinName to twinPort)
                startRunner(step.twinName, twinBody, twinPort)
            }
            stepStartedAt = System.currentTimeMillis()
            stepBestPercent = -1
        }

        // Auto with no transports to try is a real failure, not an empty race.
        if (mode == TRANSPORT_AUTO && plan == null && autoSteps.isEmpty()) {
            stopAll()
            throw RuntimeException("No transports selected for auto")
        }

        // Auto starts its first step now: the first transport and its memory twin
        // side by side. Every later step waits for the escalation decision below.
        if (mode == TRANSPORT_AUTO && plan == null) {
            startAutoStep(0)
        }

        // Runners already proven in an earlier poll, so two runners finishing in
        // the same tick both contribute their bridges to the memory.
        val recorded = mutableSetOf<String>()
        var lastSeen = emptyMap<String, TorRunner>()

        val deadline = System.currentTimeMillis() + RACE_TIMEOUT_MS
        val isAuto = mode == TRANSPORT_AUTO && plan == null
        try {
            while (true) {
                checkGeneration(gen)

                val snapshot = synchronized(runnersLock) { runners.toMap() }
                lastSeen = snapshot
                onProgress(snapshot)

                // Mark runners whose Tor process died before completing. Read the
                // real reason from their own per-transport log tail first.
                snapshot.values.forEach { r ->
                    if (r.failed == null && r.started && !r.isReady() && !r.isRunning()) {
                        val reason = r.failureSummary()
                        r.failed = reason
                        Log.w(TAG, "${r.name} exited early: $reason")
                        Log.transport(sessionId, r.name, 'E', TAG, "tor died: $reason")
                    }
                }

                // Every runner that reached 100% teaches the memory its working
                // bridges there and then, so the win is banked before the losers are
                // stopped rather than at the end of the race.
                snapshot.values.filter { it.isReady() && recorded.add(it.name) }
                    .forEach { recordMemory(context, sessionId, it) }

                val winner = snapshot.values.firstOrNull { it.isReady() }
                if (winner != null) {
                    Log.i(TAG, "Winner: ${winner.name} at ${winner.progress()}%")
                    Log.transport(sessionId, winner.name, 'I', TAG, "*** WINNER *** bootstrapped 100%")
                    snapshot.values.filter { it !== winner }.forEach {
                        Log.i(TAG, "Stopping losing transport: ${it.name}")
                        if (it.failed != null) {
                            Log.transport(sessionId, it.name, 'E', TAG, "lost the race: ${it.failed}")
                        }
                        it.stop()
                    }
                    return winner
                }

                // Auto's escalation. The current step is the transport and its
                // memory twin; if nothing in it has made progress for STAGGER_MS,
                // the transport is dropped and the next step starts -- but a memory
                // twin that already proved itself stays up, because dropping a
                // runner that is still climbing is throwing away the one thing that
                // was working. "Progress" is any runner in the step beating its own
                // best percentage, so a slow-but-moving bootstrap keeps its step.
                if (isAuto) {
                    val best = snapshot.values
                        .filter { it.failed == null }
                        .maxOfOrNull { it.progress() } ?: -1
                    if (best > stepBestPercent) {
                        stepBestPercent = best
                        stepStartedAt = System.currentTimeMillis()
                    } else if (System.currentTimeMillis() - stepStartedAt >= STAGGER_MS) {
                        // Past half way, a quiet ten seconds is not a stall: a step
                        // that has already reached HOLD_PERCENT is left to finish
                        // rather than dropped for the next transport. Only a step
                        // that never got that far is escalated on silence.
                        if (stepBestPercent >= HOLD_PERCENT) {
                            Log.i(TAG, "Auto step ${autoStep + 1} quiet at $stepBestPercent% " +
                                "(>= $HOLD_PERCENT%); holding it instead of escalating")
                            Log.transport(sessionId, autoSteps[autoStep].base, 'I', TAG,
                                "auto step ${autoStep + 1} quiet at $stepBestPercent% " +
                                    "(>= $HOLD_PERCENT%); kept running, not escalated")
                            stepStartedAt = System.currentTimeMillis()
                        } else {
                            val step = autoSteps[autoStep]
                            val next = autoStep + 1
                            if (next < autoSteps.size) {
                                val keepTwin = step.twinLines != null &&
                                    snapshot[step.twinName]?.let {
                                        it.failed == null && it.progress() > 0
                                    } == true
                                Log.i(TAG, "Auto step ${autoStep + 1} stalled at $stepBestPercent%; " +
                                    "dropping ${step.base}, moving to step ${next + 1}" +
                                    if (keepTwin) " (keeping ${step.twinName})" else "")
                                Log.transport(sessionId, step.base, 'W', TAG,
                                    "auto step ${autoStep + 1} stalled at $stepBestPercent% after " +
                                        "${STAGGER_MS / 1000}s; starting step ${next + 1}")
                                // Stop the stalled transport, and its twin only if the
                                // twin did not prove anything itself.
                                synchronized(runnersLock) { runners[step.base]?.stop() }
                                synchronized(runnersLock) { runners.remove(step.base) }
                                if (!keepTwin && step.twinLines != null) {
                                    synchronized(runnersLock) { runners[step.twinName]?.stop() }
                                    synchronized(runnersLock) { runners.remove(step.twinName) }
                                }
                                autoStep = next
                                startAutoStep(autoStep)
                            }
                            // On the last step there is nothing to escalate to: the
                            // per-step clock still resets (so the timeout below is
                            // measured honestly) but the runners are left to keep
                            // trying until the outer race timeout.
                            stepStartedAt = System.currentTimeMillis()
                            stepBestPercent = -1
                        }
                    }
                }

                val live = snapshot.values.count { it.failed == null }
                // Only a step that has nothing left in it and no step after it is a
                // real "everything failed": earlier failures are expected while auto
                // still has transports to try.
                val autoExhausted = isAuto &&
                    (autoStep >= autoSteps.size - 1) &&
                    snapshot.values.none { it.failed == null }
                if (live == 0 && (!isAuto || autoExhausted)) {
                    val details = snapshot.values.joinToString(", ") { "${it.name}=${it.failed}" }
                    snapshot.values.forEach {
                        Log.transport(sessionId, it.name, 'E', TAG, "final: ${it.failed}")
                        it.logLines().takeLast(12).forEach { line ->
                            Log.transport(sessionId, it.name, 'D', TAG, line)
                        }
                    }
                    stopAll()
                    throw RuntimeException("All transports failed ($details)")
                }

                if (System.currentTimeMillis() >= deadline) {
                    stopAll()
                    val minutes = RACE_TIMEOUT_MS / 60_000
                    throw RuntimeException("No transport reached 100% within $minutes min")
                }

                delay(POLL_INTERVAL_MS)
            }
        } finally {
            // Whatever any runner proved is kept, on every way out of here: a
            // winner, a race where every runner failed, a timeout, a cancellation.
            // A fetched bridge descriptor is the proof; the percentage is not. A
            // runner that got two bridges and stalled at 60% knows those two
            // bridges work, and without this they are thrown away with the runner
            // that was stopped for losing.
            lastSeen.values.filter { recorded.add(it.name) }
                .forEach { recordMemory(context, sessionId, it) }
        }
    }

    /**
     * Store the bridges a runner proved.
     *
     * The proof is always filed under the real transport, never under the runner
     * name: a `webtunnel-memory` twin teaches the webtunnel pool, so both the
     * twin and the plain webtunnel runner benefit from it next time.
     *
     * The pool is only ever added to. A bridge that stops working is not noticed
     * from here -- it is one line in a list of hundreds, and the runner does not
     * say which one it gave up on -- so the cost of carrying one is a wasted
     * attempt now and then, against a pool capped at sixty per transport, where
     * each connect puts its own proven bridges at the front.
     */
    private fun recordMemory(context: Context, sessionId: Int, runner: TorRunner) {
        val proven = runner.healthyBridges()
        if (proven.isEmpty()) {
            Log.transport(sessionId, runner.name, 'I', TAG, "100% but no bridge descriptor seen, memory unchanged")
            return
        }
        val transport = baseTransportOf(runner.name)
        val added = BridgeMemory.remember(context, transport, proven)
        BridgeMemory.recordSuccess(context, transport, proven)
        Log.transport(
            sessionId, runner.name, 'I', TAG,
            "memory[$transport] updated: ${proven.size} working bridge(s), +$added new " +
                "(pool ${BridgeMemory.count(context, transport)})"
        )
        // The stats on screen carry a mem figure, and it was just written, so it
        // moves now rather than at the next app start.
        BridgeStore.refreshMemory(context)
    }

    /**
     * Stop and discard every runner. [TorRunner.stop] blocks until the processes
     * are really gone, so this returns with no Tor/lyrebird process of ours left
     * holding a socket.
     */
    /**
     * Bring one transport back after the network dropped under it.
     *
     * A full [race] is the wrong tool for a link that just blipped: it would go
     * back to the bridge lists, race every transport again and hand the caller a
     * new port. This re-runs just the transport that was carrying traffic, on the
     * port it already had, with the same lines it had, plus its memory twin when
     * the pool has something proven. Nothing else is touched, so the caller's
     * listener (the app's fixed SOCKS bridge) survives and only needs a repoint.
     *
     * Returns the new winner, or throws if it cannot bootstrap in
     * [RECOVERY_TIMEOUT_MS]; the caller then falls back to a full reconnect.
     */
    suspend fun restartTransport(
        context: Context,
        basePort: Int,
        sessionId: Int,
        name: String,
        onProgress: (Map<String, TorRunner>) -> Unit = {}
    ): TorRunner {
        val cached = lastPlans[name]
        if (cached == null) {
            throw RuntimeException("No cached bridges for $name")
        }
        if (lastPorts[name] == null) {
            throw RuntimeException("No cached port for $name")
        }

        // The twin is looked up fresh: the pool may have grown since the race,
        // and a transport that had no twin then can have one now. The mixed
        // auto-mode memory runner is skipped, it already carries every pool and
        // has no twin of its own.
        val base = baseTransportOf(name)
        val twin = memoryNameFor(base)
        val twinLines = if (twin == name || name == TRANSPORT_MEMORY) {
            null
        } else {
            BridgeMemory.bridgeLinesFor(context, mapOf(base to cached), base) ?: lastPlans[twin]
        }

        // A twin that has no port of its own cannot be started. Its port is
        // reserved by [runnerPorts], not by the last race: on the first connect
        // the memory pool is empty, so no twin races and no port is recorded for
        // it, while the race itself fills the pool. Recovery looks the twin up
        // again and used to find no port for it, throw, and escalate the whole
        // connection into a reconnect from zero. It now takes the reserved port.
        val fixedPorts = runnerPorts(basePort)
        val plans = buildList {
            // Re-shuffled, like any other attempt: the lines that just failed are
            // the ones this restart is least likely to get through first. A memory
            // runner keeps the pool's own order and takes its newest fifty.
            add(name to if (isMemoryRunner(name)) memoryRunnerLines(cached) else shuffled(cached))
            if (twinLines != null && fixedPorts.containsKey(twin)) {
                add(twin to memoryRunnerLines(twinLines))
            }
        }
        val ports = plans.associate { (planName, _) ->
            planName to (lastPorts[planName] ?: fixedPorts.getValue(planName))
        }

        // What this recovery builds becomes the last plan, the same way a race
        // records its own. Without it the twin it just started is unreachable:
        // in auto mode the race never plans a twin at all, so lastPlans holds no
        // twin, yet the twin is the one holding the proven bridges and it is the
        // one that wins. The next recovery asked for the active transport, got
        // that twin, found no cached bridges for it and threw before it even
        // started a process, which escalated a working connection into a
        // reconnect from zero. Merged, not replaced: a transport proven by an
        // earlier race is still a transport this recovery can rebuild.
        lastPlans = lastPlans + plans
        lastPorts = lastPorts + ports

        Log.i(TAG, "Recovery: restarting $name on port ${ports.getValue(name)}" +
            if (plans.size > 1) " with $twin" else "")

        // The dying processes still hold their listeners, and a replacement that
        // binds too early just fails to start, so wait the ports out.
        stopAll()
        withContext(Dispatchers.IO) {
            ports.values.forEach { awaitPortFree("127.0.0.1", it) }
        }

        val gen = beginRunners()
        val recorded = mutableSetOf<String>()
        var lastSeen = emptyMap<String, TorRunner>()
        plans.forEach { (planName, bridgeLines) ->
            val runner = TorRunner(
                context,
                planName,
                ports.getValue(planName),
                dnsPortFor(ports.getValue(planName)),
                bridgeLines
            )
            synchronized(runnersLock) { runners[planName] = runner }
            val bridgeCount = bridgeLines.lines().count { it.isNotBlank() }
            Log.transport(sessionId, planName, 'I', TAG, "recovery restart ($bridgeCount bridges)")
            val result = runner.start()
            if (result.isFailure) {
                val reason = result.exceptionOrNull()?.message ?: "failed to start"
                runner.failed = reason
                Log.transport(sessionId, planName, 'E', TAG, "recovery start failed: $reason")
            }
        }

        val deadline = System.currentTimeMillis() + RECOVERY_TIMEOUT_MS
        try {
            while (true) {
                checkGeneration(gen)
                val snapshot = synchronized(runnersLock) { runners.toMap() }
                lastSeen = snapshot
                onProgress(snapshot)
                snapshot.values.forEach { r ->
                    if (r.failed == null && r.started && !r.isReady() && !r.isRunning()) {
                        r.failed = r.failureSummary()
                        Log.transport(sessionId, r.name, 'E', TAG, "recovery: tor died: ${r.failed}")
                    }
                }
                snapshot.values.filter { it.isReady() && recorded.add(it.name) }
                    .forEach { recordMemory(context, sessionId, it) }

                snapshot.values.firstOrNull { it.isReady() }?.let { winner ->
                    snapshot.values.filter { it !== winner }.forEach {
                        Log.i(TAG, "Recovery: stopping ${it.name}")
                        it.stop()
                    }
                    Log.transport(sessionId, winner.name, 'I', TAG, "*** RECOVERED *** 100% on port ${winner.torSocksPort}")
                    return winner
                }

                if (snapshot.values.all { it.failed != null }) {
                    val details = snapshot.values.joinToString(", ") { "${it.name}=${it.failed}" }
                    stopAll()
                    throw RuntimeException("Recovery failed ($details)")
                }
                if (System.currentTimeMillis() >= deadline) {
                    stopAll()
                    throw RuntimeException("Recovery of $name did not bootstrap in ${RECOVERY_TIMEOUT_MS / 1000}s")
                }
                delay(POLL_INTERVAL_MS)
            }
        } finally {
            // As in race(): the descriptor lines this restart produced are proof
            // whatever became of the restart itself.
            lastSeen.values.filter { recorded.add(it.name) }
                .forEach { recordMemory(context, sessionId, it) }
        }
    }

    fun stopAll() {
        detachRunners().forEach { it.stop() }
    }

    /** Take the runner list out of the map so a stop cannot race a new start. */
    private fun detachRunners(): List<TorRunner> = synchronized(runnersLock) {
        val copy = runners.values.toList()
        runners = mutableMapOf()
        generation.incrementAndGet()
        copy
    }

    /**
     * Empty the map for a fresh start and take the generation that start owns.
     * Any poll loop still running on an older generation is watching runners
     * that no longer exist and is told so instead of failing on its own.
     */
    private fun beginRunners(): Long = synchronized(runnersLock) {
        runners = mutableMapOf()
        generation.incrementAndGet()
    }

    private fun checkGeneration(gen: Long) {
        if (generation.get() != gen) {
            throw RuntimeException("Start was superseded by a stop or a newer connect")
        }
    }

    /**
     * Block until [port] on [host] can actually be bound, or the timeout expires.
     * A killed process keeps its listening socket until the kernel reaps it, so
     * anything that binds right after a teardown has to wait for this.
     * Returns true when the port is free.
     */
    fun awaitPortFree(host: String, port: Int, timeoutMs: Long = PORT_FREE_TIMEOUT_MS): Boolean {
        val deadline = System.currentTimeMillis() + timeoutMs
        var attempt = 0
        while (true) {
            val free = try {
                java.net.ServerSocket().use { it.reuseAddress = true; it.bind(java.net.InetSocketAddress(host, port)); true }
            } catch (_: Exception) {
                false
            }
            if (free) {
                if (attempt > 0) Log.i(TAG, "port $port free after $attempt wait(s)")
                return true
            }
            if (System.currentTimeMillis() >= deadline) {
                Log.e(TAG, "port $port still in use after ${timeoutMs}ms")
                return false
            }
            attempt++
            Log.w(TAG, "port $port still held, waiting (attempt $attempt)")
            Thread.sleep(PORT_FREE_POLL_MS)
        }
    }

    /**
     * Stop everything and wait for every runner port to be released. Used on
     * disconnect and on a user stop so a following connect never races the
     * previous teardown.
     *
     * The return value is not just "we sent the signal": every runner reports
     * whether its processes were seen to exit, and a port only frees once the
     * kernel has reaped the listener, so a true here means the cores are really
     * down and the ports are really back.
     */
    fun stopAllAndWait(basePort: Int, host: String = "127.0.0.1"): Boolean {
        // basePort itself is the app's own TUN bridge; runners take +1 .. +MAX_PORT_OFFSET.
        val ports = reservedPorts(basePort)
        val list = detachRunners()
        list.forEach { it.stop() }
        val survivors = list.filter { !it.confirmedStopped }
        survivors.forEach { Log.e(TAG, "runner ${it.name} still has a live process after SIGKILL") }
        Log.i(
            TAG,
            "stopped ${list.size} runner(s), ${list.size - survivors.size} confirmed dead, " +
                "${survivors.size} unconfirmed"
        )
        val free = ports.all { awaitPortFree(host, it) }
        Log.i(TAG, if (free) "every port free" else "some ports are still held")
        return free
    }

    /**
     * Read the bridge list for every transport. Preference order:
     * disk cache -> bundled assets -> network. A transport may be backed by
     * several files, which are merged by [mergeBridgeLists] into one list.
     */
    private fun fetchBridgeLines(context: Context, only: Set<String>? = null): Map<String, String> {
        val lines = LinkedHashMap<String, String>()
        BRIDGE_SOURCES.forEach { (name, urls) ->
            if (only != null && name !in only) return@forEach
            val cached = BridgeStore.lines(context, name)
            val content = when {
                !cached.isNullOrBlank() -> cached
                else -> readBundled(context, urls)?.also { BridgeStore.saveLines(context, name, it) }
                    ?: downloadLists(urls).also { if (it.isNotBlank()) BridgeStore.saveLines(context, name, it) }
            }
            lines[name] = content
        }
        // Let the UI (exit-node ranking, bridge counts) see the cache we just wrote.
        BridgeStore.refreshState(context)
        return lines
    }

    /** The bundled copies of every file this transport is built from. */
    private fun readBundled(context: Context, urls: List<String>): String? {
        val bodies = urls.mapNotNull { url ->
            readBundledAsset(context, "$BUNDLED_ASSET_DIR/${bundledAssetName(url)}")
        }
        return mergeBridgeLists(bodies).ifBlank { null }
    }

    /** One bundled asset file, or null when it is missing or empty. */
    private fun readBundledAsset(context: Context, asset: String): String? = try {
        context.assets.open(asset).use { it.readBytes().toString(Charsets.UTF_8) }
            .takeIf { it.isNotBlank() }
            ?.also { Log.i(TAG, "bundled $asset (${it.length} chars)") }
    } catch (e: Exception) {
        Log.w(TAG, "no bundled $asset: ${e.message}")
        null
    }

    private fun downloadLists(urls: List<String>): String {
        val bodies = urls.mapNotNull { url ->
            val text = runCatching { downloadText(url) }.getOrElse {
                Log.e(TAG, "download failed for $url: ${it.message}")
                ""
            }
            text.takeIf { it.isNotBlank() }
        }
        return mergeBridgeLists(bodies)
    }

    /**
     * Merge several bridge files into one list, keeping every bridge exactly once
     * (identified by its fingerprint) and alternating between the sources so a
     * transport backed by two files still draws from both once Tor's per-runner
     * line cap is applied. Comment and blank lines are dropped.
     *
     * A bridge is republished whenever the client protocol changes, so the same
     * fingerprint shows up with an older and a newer `ver=`. The newest one wins,
     * because a stale protocol version is rejected during the handshake.
     */
    fun mergeBridgeLists(bodies: List<String>): String {
        val lists = bodies.map { body ->
            body.lines().map { it.trim() }
                .filter { it.isNotEmpty() && !it.startsWith("#") }
                .map { it to BridgeMemory.fingerprintOf(it) }
        }
        if (lists.isEmpty()) return ""
        if (lists.size == 1) return lists[0].joinToString("\n") { it.first }

        val merged = LinkedHashMap<String, String>()
        val longest = lists.maxOf { it.size }
        for (i in 0 until longest) {
            lists.forEach { list ->
                val (line, fp) = list.getOrNull(i) ?: return@forEach
                val key = fp ?: line
                val kept = merged[key]
                if (kept == null || newerWebtunnelVersion(line, kept)) {
                    // A re-published line replaces the older one in place, so the
                    // order the bridges were first seen in is preserved.
                    merged[key] = line
                }
            }
        }
        Log.i(TAG, "merged ${lists.size} bridge files into ${merged.size} unique bridge(s)")
        return merged.values.joinToString("\n")
    }

    /**
     * True when [candidate] carries a webtunnel protocol version newer than the one
     * in [kept]. Lines without a `ver=` never replace a kept line, so every other
     * transport keeps the first-seen-wins behaviour.
     */
    private fun newerWebtunnelVersion(candidate: String, kept: String): Boolean {
        val a = webtunnelVersion(candidate) ?: return false
        val b = webtunnelVersion(kept) ?: return false
        if (a.first != b.first) return a.first > b.first
        if (a.second != b.second) return a.second > b.second
        return a.third > b.third
    }

    /**
     * The `ver=` of a webtunnel line, or null when the line has none.
     */
    private fun webtunnelVersion(line: String): Triple<Int, Int, Int>? {
        val raw = line.split(' ').firstOrNull { it.startsWith("ver=") }
            ?: return null
        val parts = raw.removePrefix("ver=").split('.').mapNotNull { it.toIntOrNull() }
        if (parts.isEmpty()) return null
        return Triple(parts.getOrElse(0) { 0 }, parts.getOrElse(1) { 0 }, parts.getOrElse(2) { 0 })
    }


    private fun downloadText(url: String): String {
        Log.i(TAG, "Downloading $url")
        val conn = URL(url).openConnection() as HttpURLConnection
        conn.connectTimeout = 20_000
        conn.readTimeout = 20_000
        conn.setRequestProperty("User-Agent", "DeltaTor/1.0")
        return try {
            if (conn.responseCode == HttpURLConnection.HTTP_OK) {
                BufferedReader(InputStreamReader(conn.inputStream)).use { it.readText() }
            } else {
                Log.e(TAG, "HTTP ${conn.responseCode} for $url")
                ""
            }
        } finally {
            conn.disconnect()
        }
    }
}