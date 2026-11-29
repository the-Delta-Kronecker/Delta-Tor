using DeltaTor.Core.Util;

namespace DeltaTor.Core;

/// <summary>
/// The first-run network check: the one time the app connects before the user
/// asks it to, to give a brand-new install a starting memory pool.
///
/// A fresh install starts with nothing proven, so its first connect grinds
/// through whatever the collector published that day, and every bridge that
/// fails on the way costs the same timeout again on the next attempt. The check
/// races a small plan <see cref="Rounds"/> times in a row, stopping each round
/// as soon as a bridge has actually proven itself, and keeps whatever the
/// runners learned (the race banks every bridge descriptor it saw, on every way
/// out -- see ParallelTorManager.Race's finally). The connect the user waits
/// for then starts with those bridges in front of the list.
///
/// Six rounds, three cores each, and a 10-second cap per round: about a minute
/// end to end, which is what the dialog tells the user to expect. Every round
/// races the Combined-Bridge plan -- the same mode a fresh install connects with,
/// which covers vanilla, obfs4 and webtunnel at once -- as three independent cores
/// side by side, so the pool is seeded from one plan explored three ways rather
/// than one ordering of it.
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
    public const int Rounds = 6;

    /// <summary>
    /// The mode every round races: the same Combined-Bridge a fresh install
    /// connects with, not the user's own pick. It is the mode that covers
    /// vanilla, obfs4 and webtunnel at once, so a round seeds all three pools.
    /// </summary>
    private const string Mode = ParallelTorManager.TransportCombined;

    /// <summary>
    /// How many copies of <see cref="Mode"/> race side by side in one round.
    ///
    /// Three, so the check explores the one merged list three ways at once instead
    /// of betting the round on a single ordering of it: the copies are independent
    /// Tor cores over the same bridges, each shuffled differently, and the round
    /// waits for all of them. They file their proven bridges under the real
    /// transport (the `#N` suffix is stripped), so the pool fills from all three.
    /// </summary>
    private const int Copies = 3;

    /// <summary>
    /// Where a round stops, and the part that matters: the round waits until
    /// *every* live transport has reached this percentage, not until the first one
    /// does.
    ///
    /// One transport clearing it proves one path; the point of a round here is to
    /// give each pool its own proof, so stopping the moment the quickest one
    /// arrives would leave the other two empty and make the round mostly wasted. A
    /// transport that has failed (progress -1) is not waited for -- it cannot get
    /// there.
    /// </summary>
    public const int StopPercent = 25;

    /// <summary>
    /// How long a round keeps running after the last live transport has reached
    /// <see cref="StopPercent"/>, so the bridge-descriptor lines have time to land
    /// and the round actually banks something. Ends early the moment the proof
    /// arrives, so this is an upper bound, not a wait.
    /// </summary>
    private const long ProofGraceMs = 2_000L;

    /// <summary>
    /// The hard cap on a round. Whatever the plan has done by then, it is stopped:
    /// a round that has transports still short of the stop point in this long is
    /// not going to get them there, and six rounds at this cap is the minute the
    /// dialog promises. This is the only backstop -- there is no "run to 100%" cut,
    /// because a transport already past the stop point must be allowed to keep
    /// climbing while the slower ones catch up, right up to this timeout.
    /// </summary>
    private const long RoundTimeoutMs = 10_000L;

    /// <summary>
    /// Unwinds a round from inside the race's progress callback -- the only
    /// place the stopping condition can be seen. Not an error: the round did
    /// what it was for.
    /// </summary>
    private sealed class WarmupStop : Exception { }

    /// <summary>
    /// Thrown when the user skips the check: unwinds the running round through its
    /// own finally, so the cores come down and the ports are released, and is
    /// reported as a skip rather than a failure by whoever started the check.
    /// </summary>
    public sealed class Cancelled : Exception { }

    /// <summary>Rounds finished so far, as <see cref="Init"/> froze them.</summary>
    public static int RoundsDone => Config.WarmupRoundsDone;

    /// <summary>
    /// Set when the user skips the check. Read between polls so a round that is
    /// running ends at the next tick through its own finally, rather than being cut
    /// with the cores still up.
    /// </summary>
    private static volatile bool _cancelled;

    /// <summary>Ask a running check to stop. Safe to call when none is running.</summary>
    public static void Cancel() => _cancelled = true;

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
        Action<int, int, IReadOnlyDictionary<string, int>> onRoundProgress)
    {
        // A skip from a previous run must not cut this one before it starts.
        _cancelled = false;

        while (Pending)
        {
            // Nothing may be started while a teardown owns the ports, and a
            // round started into one would only lose them. The check resumes on
            // the next launch.
            if (AppState.State.Stopping) return false;
            var round = RoundsDone + 1;
            var proved = false;
            var allAtStopAt = 0L;   // tick when every live transport last hit StopPercent
            // Set on the first progress tick, not before Race(): Race() spends time
            // launching three Tor cores and their lyrebirds before it reports
            // anything, and a cap counted from before that would expire during
            // startup and cut the round the instant it began -- which is what made
            // only the first copy ever appear to run.
            var racingSince = 0L;
            try
            {
                ParallelTorManager.Race(
                    basePort,
                    sessionId,
                    Mode,
                    customBridges: "",
                    autoTransports: new HashSet<string>(StringComparer.Ordinal),
                    // The check races the plan itself and nothing else: the memory
                    // twins are what the real connect uses, and each round already
                    // banks whatever it proves into the pools.
                    runMemory: false,
                    copies: Copies,
                    onProgress: snapshot =>
                    {
                        var progress = snapshot.ToDictionary(
                            kv => kv.Key,
                            kv => kv.Value.Failed != null ? -1 : kv.Value.Progress(),
                            StringComparer.Ordinal);
                        // The proof that seeds the memory is the bridge-descriptor
                        // line, not the percentage.
                        if (!proved && snapshot.Values.Any(r => r.HealthyBridges().Count > 0))
                            proved = true;
                        onRoundProgress(round, Rounds, progress);

                        // The user skipped between polls: unwind this round now,
                        // through its own finally, instead of starting another.
                        if (_cancelled) throw new Cancelled();

                        var now = Environment.TickCount64;
                        if (racingSince == 0) racingSince = now;

                        // The round waits for *every* live transport, not the first:
                        // each one seeds its own pool, so a round cut when the
                        // quickest arrives would leave the others empty. A failed
                        // transport (progress -1) is dead, not slow, and is not
                        // waited for; if they all failed the race itself throws.
                        var live = progress.Values.Where(v => v >= 0).ToList();
                        var allAtStop = live.Count > 0 && live.All(v => v >= StopPercent);
                        if (allAtStop && allAtStopAt == 0) allAtStopAt = now;

                        var pastGrace = allAtStopAt != 0 && now - allAtStopAt >= ProofGraceMs;
                        var forced = now - racingSince >= RoundTimeoutMs;
                        if ((allAtStop && proved) || pastGrace || forced)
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
                AppLog.I(TAG, $"round {round}/{Rounds} stopped (bridge proven: {proved})");
            }
            catch (Cancelled)
            {
                // The user skipped. The round's own finally below is about to run and
                // bring the cores down; this is rethrown so the caller reports a
                // skip rather than a finished check, and so the round is not counted
                // as done (it is not owed a re-run, but it must not look complete).
                AppLog.I(TAG, "network check skipped during round " + round);
                throw;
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
