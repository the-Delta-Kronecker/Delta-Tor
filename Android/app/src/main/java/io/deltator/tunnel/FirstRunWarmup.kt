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
 * races a small plan [ROUNDS] times in a row, stopping each round as soon as a
 * bridge has actually proven itself, and keeps whatever the runners learned
 * (the race banks every bridge descriptor it saw, on every way out -- see
 * ParallelTorManager.race's finally). The connect the user waits for then
 * starts with those bridges in front of the list.
 *
 * Six rounds, three cores each, and a 10-second cap per round: about a minute
 * end to end, which is what the screen tells the user to expect. Every round
 * races the Combined-Bridge plan -- the same mode a fresh install connects with,
 * which covers vanilla, obfs4 and webtunnel at once -- as three independent cores
 * side by side, so the pool is seeded from one plan explored three ways rather
 * than one ordering of it.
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
    const val ROUNDS = 6

    /**
     * The mode every round races: the same Combined-Bridge a fresh install
     * connects with, not the user's own pick. It is the mode that covers
     * vanilla, obfs4 and webtunnel at once, so a round seeds all three pools.
     */
    private const val MODE = ParallelTorManager.TRANSPORT_COMBINED

    /**
     * How many copies of [MODE] race side by side in one round.
     *
     * Three, so the check explores the one merged list three ways at once instead
     * of betting the round on a single ordering of it: the copies are independent
     * Tor cores over the same bridges, each shuffled differently, and the round
     * waits for all of them. They file their proven bridges under the real
     * transport (the `#N` suffix is stripped), so the pool fills from all three.
     */
    private const val COPIES = 3

    /**
     * Where a round stops, and the part that matters: the round waits until *every*
     * live transport has reached this percentage, not until the first one does.
     *
     * One transport clearing it proves one path; the point of a round here is to
     * give each pool its own proof, so stopping the moment the quickest one arrives
     * would leave the other two empty and make the round mostly wasted. A transport
     * that has failed (progress -1) is not waited for -- it cannot get there.
     */
    private const val STOP_PERCENT = 25

    /**
     * How long a round keeps running after the last live transport has reached
     * [STOP_PERCENT], so the bridge-descriptor lines have time to land and the round
     * actually banks something. Ends early the moment the proof arrives, so this is
     * an upper bound.
     */
    private const val PROOF_GRACE_MS = 2_000L

    /**
     * The hard cap on a round. Whatever the plan has done by then, it is stopped: a
     * round that has transports still short of the stop point in this long is not
     * going to get them there, and six rounds at this cap is the minute the screen
     * promises. This is the only backstop -- there is no "run to 100%" cut, because
     * a transport already past the stop point must be allowed to keep climbing
     * while the slower ones catch up, right up to this timeout.
     */
    private const val ROUND_TIMEOUT_MS = 10_000L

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
        onRoundProgress: (round: Int, total: Int, progress: Map<String, Int>) -> Unit
    ): Boolean {
        while (pending) {
            // Nothing may be started while a teardown owns the ports, and a
            // round started into one would only lose them. The check resumes on
            // the next launch.
            if (AppState.state.value.stopping) return false
            val round = roundsDone + 1
            var proved = false
            var allAtStopAt = 0L
            // Set on the first progress tick, not before race(): race() spends time
            // launching three Tor cores and their lyrebirds before it reports
            // anything, and a cap counted from before that would expire during
            // startup and cut the round the instant it began -- which is what made
            // only the first copy ever appear to run.
            var racingSince = 0L
            try {
                ParallelTorManager.race(
                    context = context,
                    basePort = basePort,
                    sessionId = sessionId,
                    transportMode = MODE,
                    customBridges = "",
                    autoTransports = emptySet(),
                    // The check races the plan itself and nothing else: the memory
                    // twins are what the real connect uses, and each round already
                    // banks whatever it proves into the pools.
                    runMemory = false,
                    copies = COPIES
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
                    onRoundProgress(round, ROUNDS, progress)

                    val now = System.currentTimeMillis()
                    if (racingSince == 0L) racingSince = now

                    // The round waits for *every* live transport, not the first:
                    // each one seeds its own pool, so a round cut when the quickest
                    // arrives would leave the others empty. A failed transport
                    // (progress -1) is dead, not slow, and is not waited for; if
                    // they all failed the race itself throws below.
                    val live = progress.values.filter { it >= 0 }
                    val allAtStop = live.isNotEmpty() && live.all { it >= STOP_PERCENT }
                    if (allAtStop && allAtStopAt == 0L) allAtStopAt = now

                    val pastGrace = allAtStopAt != 0L && now - allAtStopAt >= PROOF_GRACE_MS
                    val forced = now - racingSince >= ROUND_TIMEOUT_MS
                    if ((allAtStop && proved) || pastGrace || forced) {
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
                Log.i(TAG, "round $round/$ROUNDS stopped (bridge proven: $proved)")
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
