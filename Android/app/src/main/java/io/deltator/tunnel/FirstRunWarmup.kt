package io.deltator.tunnel

import android.content.Context
import io.deltator.AppState
import io.deltator.Config
import io.deltator.util.AppLog as Log
import kotlinx.coroutines.CancellationException

/**
 * The first-run network check: the one time the app connects before the user
 * asks it to, to give a brand-new install a starting memory pool.
 *
 * A fresh install starts with nothing proven, so its first connect grinds
 * through whatever the collector published that day, and every bridge that
 * fails on the way costs the same timeout again on the next attempt. The check
 * races the normal plan [ROUNDS] times in a row, stopping each round as soon as
 * a bridge has actually proven itself, and keeps whatever the runners learned
 * (the race banks every bridge descriptor it saw, on every way out -- see
 * ParallelTorManager.race's finally). The connect the user waits for then
 * starts with those bridges in front of the list.
 *
 * First run only, and the decision is frozen once, at application start, from
 * [Config.firstRunNoticeShown]: a fresh install has not shown the notice yet, an
 * install that is being updated set that flag long ago. Using the notice flag
 * directly is not enough -- MainActivity sets it moments after the screen is up
 * -- which is why [init] writes its own key before anything can change it.
 */
object FirstRunWarmup {
    private const val TAG = "FirstRunWarmup"

    /** How many times the plan is raced before the user's own connect. */
    const val ROUNDS = 4

    /**
     * Where a round stops: as soon as the race reaches this percentage, the round
     * is over and the next one starts. This is the stop that was asked for.
     */
    private const val STOP_PERCENT = 25

    /**
     * How long a round keeps running after it first reaches [STOP_PERCENT], so the
     * bridge-descriptor line has time to land and the round actually banks
     * something. Ends the moment the proof arrives, so this is an upper bound.
     */
    private const val PROOF_GRACE_MS = 4_000L

    /**
     * The backstop for a round that never reaches the stop percentage at all: a
     * plan stuck below 25% for this long is not going to get there, and four such
     * rounds would add up to a wait the user would call hung.
     */
    private const val ROUND_TIMEOUT_MS = 60_000L

    /**
     * The other backstop: a round that is climbing but has not proved anything and
     * has gone well past the stop point is cut here rather than left to run to
     * 100%, which is not what this check is for.
     */
    private const val HARD_STOP_PERCENT = 80

    /**
     * Unwinds a round from inside the race's progress callback -- the only place
     * the stopping condition can be seen. Not an error: the round did what it was
     * for.
     */
    private class WarmupStop : RuntimeException("warmup round finished")

    /** Rounds finished so far. */
    val roundsDone: Int get() = Config.warmupRoundsDone

    /** True while the check still owes the install a round. */
    val pending: Boolean get() = roundsDone < ROUNDS

    /**
     * Freeze the first-run decision, once, before the first-run notice can set
     * the flag this reads. An install that is not fresh records the check as
     * already done, so it never runs.
     */
    fun init() {
        if (Config.warmupDecided) return
        val fresh = !Config.firstRunNoticeShown
        Config.warmupRoundsDone = if (fresh) 0 else ROUNDS
        Config.warmupDecided = true
        Log.i(
            TAG,
            if (fresh) {
                "fresh install: $ROUNDS network-check round(s) before the first connect"
            } else {
                "existing install: the first-run network check is not needed"
            }
        )
    }

    /**
     * Run the rounds that are still owed, publishing each round's live
     * percentages through [onRoundProgress] as (round, total, per-transport
     * percent).
     *
     * Every round ends by stopping the runners outright, so the next round starts
     * from the same empty state a connect does. A round that stops at the target,
     * and a round whose plan bootstrapped all the way, both count as done; a round
     * that fails for any other reason is logged and still counts, because the
     * check exists to make the connect faster and must never be the reason one
     * fails. The one outcome that does not count is a stop superseding the round:
     * nothing was learned, and the check resumes on the next launch. Suspending,
     * so a round that is racing is cancellable with the scope that owns it.
     *
     * Returns false when a stop is in progress, so the caller must not go on to
     * start the connect's own runners: the teardown owns the ports, and a race
     * started into it would only lose them.
     */
    suspend fun run(
        context: Context,
        basePort: Int,
        sessionId: Int,
        transportMode: String,
        customBridges: String,
        autoTransports: Set<String>,
        runMemory: Boolean,
        onRoundProgress: (round: Int, total: Int, progress: Map<String, Int>) -> Unit
    ): Boolean {
        while (pending) {
            // Nothing may be started while a teardown owns the ports, and a
            // round started into one would only lose them. The check resumes on
            // the next launch.
            if (AppState.state.value.stopping) return false
            val round = roundsDone + 1
            var high = 0
            var proved = false
            var reachedStopAt = 0L
            val startedAt = System.currentTimeMillis()
            try {
                ParallelTorManager.race(
                    context = context,
                    basePort = basePort,
                    sessionId = sessionId,
                    transportMode = transportMode,
                    customBridges = customBridges,
                    autoTransports = autoTransports,
                    runMemory = runMemory
                ) { snapshot ->
                    val progress = snapshot.mapValues { (_, r) ->
                        if (r.failed != null) -1 else r.progress()
                    }
                    // The descriptor line is the proof, the percentage is not:
                    // stopping on the percentage alone can leave the memory
                    // exactly as empty as it was, which would make every round
                    // here pure waste.
                    if (!proved && snapshot.values.any { it.healthyBridges().isNotEmpty() }) {
                        proved = true
                    }
                    val live = progress.values.filter { it >= 0 }.maxOrNull() ?: 0
                    if (live > high) high = live
                    onRoundProgress(round, ROUNDS, progress)

                    val now = System.currentTimeMillis()
                    if (reachedStopAt == 0L && high >= STOP_PERCENT) reachedStopAt = now

                    // The round is done when it has reached the stop percentage AND
                    // the descriptor line has had its grace to arrive, or the moment
                    // it has proved a bridge at the percentage, or when either
                    // backstop fires.
                    val pastGrace = reachedStopAt != 0L && now - reachedStopAt >= PROOF_GRACE_MS
                    val atStop = high >= STOP_PERCENT
                    val done = (atStop && proved) || (pastGrace && atStop)
                    val forced = high >= HARD_STOP_PERCENT ||
                        now - startedAt >= ROUND_TIMEOUT_MS
                    if (done || forced) {
                        // Tear the runners down here rather than waiting for the
                        // race to notice: stopAll bumps the generation, so the
                        // loop unwinds on its next checkGeneration instead of
                        // polling a set of processes that are already gone.
                        ParallelTorManager.stopAll()
                        throw WarmupStop()
                    }
                }
                // No exception: the plan reached 100% and the race banked the
                // winner's bridges. That is the best a round can do.
                Log.i(TAG, "round $round/$ROUNDS bootstrapped fully")
            } catch (_: WarmupStop) {
                Log.i(TAG, "round $round/$ROUNDS stopped at $high% (bridge proven: $proved)")
            } catch (e: CancellationException) {
                // Skip: the user abandoned the check. Rethrow so the caller's
                // finally still runs and the state is cleared - swallowing it here
                // would leave warmupRunning true and the screen stuck open.
                Log.i(TAG, "network check cancelled during round $round")
                throw e
            } catch (e: Exception) {
                // A stop tears the cores down underneath this: the round learned
                // nothing and must not be counted, or the check would consider
                // itself done without ever having seeded anything.
                if (AppState.state.value.stopping) {
                    Log.i(TAG, "network check interrupted by a stop; it resumes next launch")
                    return false
                }
                // Any other failure belongs to the user's own connect below, which
                // reports it properly; here it is only a round that taught the
                // memory nothing.
                Log.w(TAG, "round $round ended early: ${e.message}")
            } finally {
                // Every round ends with the cores fully down and the ports back,
                // not merely with a stop request: the next round races the same
                // runner ports, and a bind that lost to a dying socket would fail
                // a transport that has nothing wrong with it.
                ParallelTorManager.stopAllAndWait(basePort)
            }
            Config.warmupRoundsDone = round
        }
        Log.i(TAG, "network check finished")
        return !AppState.state.value.stopping
    }
}
