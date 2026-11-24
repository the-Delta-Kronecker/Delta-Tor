using DeltaTor.Core.Util;

namespace DeltaTor.Core;

/// <summary>
/// The first-run network check: the one time the app connects before the user
/// asks it to, to give a brand-new install a starting memory pool.
///
/// A fresh install starts with nothing proven, so its first connect grinds
/// through whatever the collector published that day, and every bridge that
/// fails on the way costs the same timeout again on the next attempt. The check
/// races the normal plan <see cref="Rounds"/> times in a row, stopping each
/// round as soon as a bridge has actually proven itself, and keeps whatever the
/// runners learned (the race banks every bridge descriptor it saw, on every way
/// out -- see ParallelTorManager.Race's finally). The connect the user waits
/// for then starts with those bridges in front of the list.
///
/// First run only, and the decision is frozen once, at launch, from
/// <see cref="Config.FirstRunNoticeShown"/>: a fresh install has not shown the
/// notice yet, an install that is being updated set that flag long ago. Using
/// the notice flag directly is not enough -- the UI sets it moments after the
/// screen is up -- which is why <see cref="Init"/> writes its own key before
/// anything can change it.
/// </summary>
public static class FirstRunWarmup
{
    private const string TAG = "FirstRunWarmup";

    /// <summary>How many times the plan is raced before the user's own connect.</summary>
    public const int Rounds = 4;

    /// <summary>
    /// Where a round stops once a bridge has proven itself. Tor crosses it in a
    /// few seconds on a workable bridge, so no round sits for long.
    ///
    /// The percentage alone does not end a round: the proof that seeds the memory
    /// is the bridge-descriptor log line, and Tor logs that while it is loading
    /// relay descriptors, which is later than this. Stopping here regardless would
    /// often bank nothing at all and make every round pure waste.
    /// </summary>
    public const int StopPercent = 25;

    /// <summary>
    /// The backstop for a round that is moving but has not proved anything yet.
    /// Tor's "Loading relay descriptors" phase, where the descriptor line lands,
    /// runs from about 40% to about 95%, so cutting a moving round any earlier
    /// than this would routinely kill it just before the line that makes it
    /// worthwhile. <see cref="RoundTimeoutMs"/> is the real bound; this only
    /// catches a round that has climbed past the point where the line could
    /// still be coming.
    /// </summary>
    private const int HardStopPercent = 80;

    /// <summary>
    /// The other end of the same idea, for a plan that reports no percentage at
    /// all. Long enough for a slow-but-real bridge to get to
    /// <see cref="StopPercent"/>, short enough that four rounds cannot add up to
    /// a connect the user would call hung.
    /// </summary>
    private const long RoundTimeoutMs = 60_000L;

    /// <summary>
    /// Unwinds a round from inside the race's progress callback -- the only
    /// place the stopping condition can be seen. Not an error: the round did
    /// what it was for.
    /// </summary>
    private sealed class WarmupStop : Exception { }

    /// <summary>Rounds finished so far, as <see cref="Init"/> froze them.</summary>
    public static int RoundsDone => Config.WarmupRoundsDone;

    /// <summary>True while the check still owes the install a round.</summary>
    public static bool Pending => RoundsDone < Rounds;

    /// <summary>
    /// Freeze the first-run decision, once, before the first-run notice can set
    /// the flag this reads. An install that is not fresh records the check as
    /// already done, so it never runs.
    /// </summary>
    public static void Init()
    {
        if (Config.WarmupDecided) return;
        var fresh = !Config.FirstRunNoticeShown;
        Config.WarmupRoundsDone = fresh ? 0 : Rounds;
        Config.WarmupDecided = true;
        AppLog.I(TAG, fresh
            ? $"fresh install: {Rounds} network-check round(s) before the first connect"
            : "existing install: the first-run network check is not needed");
    }

    /// <summary>
    /// Run the rounds that are still owed, publishing each round's live
    /// percentages through <paramref name="onRoundProgress"/> as
    /// (round, total, per-transport percent).
    ///
    /// Every round ends by stopping the runners outright, so the next round
    /// starts from the same empty state a connect does. A round that stops at
    /// the target, and a round whose plan bootstrapped all the way, both count
    /// as done; a round that fails for any other reason is logged and still
    /// counts, because the check exists to make the connect faster and must
    /// never be the reason one fails. The one outcome that does not count is a
    /// stop superseding the round: nothing was learned, and the check resumes on
    /// the next launch.
    ///
    /// Returns false when a stop is in progress, so the caller must not go on to
    /// start the connect's own runners: the teardown owns the ports, and a race
    /// started into it would only lose them.
    /// </summary>
    public static bool Run(
        int basePort,
        int sessionId,
        string transportMode,
        string customBridges,
        IReadOnlySet<string> autoTransports,
        bool runMemory,
        Action<int, int, IReadOnlyDictionary<string, int>> onRoundProgress)
    {
        while (Pending)
        {
            // Nothing may be started while a teardown owns the ports, and a
            // round started into one would only lose them. The check resumes on
            // the next launch.
            if (AppState.State.Stopping) return false;
            var round = RoundsDone + 1;
            var high = 0;
            var proved = false;
            var startedAt = Environment.TickCount64;
            try
            {
                ParallelTorManager.Race(
                    basePort,
                    sessionId,
                    transportMode,
                    customBridges,
                    autoTransports,
                    runMemory,
                    onProgress: snapshot =>
                    {
                        var progress = snapshot.ToDictionary(
                            kv => kv.Key,
                            kv => kv.Value.Failed != null ? -1 : kv.Value.Progress(),
                            StringComparer.Ordinal);
                        // The descriptor line is the proof, the percentage is
                        // not: stopping on the percentage alone can leave the
                        // memory exactly as empty as it was, which would make
                        // every round here pure waste.
                        if (!proved && snapshot.Values.Any(r => r.HealthyBridges().Count > 0))
                            proved = true;
                        var live = progress.Values.Where(v => v >= 0).DefaultIfEmpty(0).Max();
                        if (live > high) high = live;
                        onRoundProgress(round, Rounds, progress);

                        var forced = high >= HardStopPercent ||
                            Environment.TickCount64 - startedAt >= RoundTimeoutMs;
                        if ((high >= StopPercent && proved) || forced)
                        {
                            ParallelTorManager.StopAll();
                            throw new WarmupStop();
                        }
                    });
                // No exception: the plan reached 100% and the race banked the
                // winner's bridges. That is the best a round can do.
                AppLog.I(TAG, $"round {round}/{Rounds} bootstrapped fully");
            }
            catch (WarmupStop)
            {
                AppLog.I(TAG,
                    $"round {round}/{Rounds} stopped at {high}% (bridge proven: {proved})");
            }
            catch (Exception e)
            {
                // A stop tears the cores down underneath this: the round learned
                // nothing and must not be counted, or the check would consider
                // itself done without ever having seeded anything.
                if (AppState.State.Stopping)
                {
                    AppLog.I(TAG, "network check interrupted by a stop; it resumes next launch");
                    return false;
                }
                // Any other failure belongs to the user's own connect below,
                // which reports it properly; here it is only a round that taught
                // the memory nothing.
                AppLog.W(TAG, $"round {round} ended early: {e.Message}");
            }
            finally
            {
                // Every round ends with the cores fully down and the ports back,
                // not merely with a stop request: the next round races the same
                // runner ports, and a bind that lost to a dying socket would fail
                // a transport that has nothing wrong with it.
                ParallelTorManager.StopAllAndWait(basePort);
            }
            Config.WarmupRoundsDone = round;
        }
        AppLog.I(TAG, "network check finished");
        return !AppState.State.Stopping;
    }
}
