using System.Net;
using System.Net.Http;
using DeltaTor.Core.Util;

namespace DeltaTor.Core;

/// <summary>
/// The gate every well-known HTTPS request (statistic counters and the
/// update check) must pass before it may touch the network: DeltaTor is a
/// Tor client, so none of its own requests may leak onto the plain network.
/// A request waits until Tor reports connected and the tunnel is
/// confirmed stable (one minute after exit confirmation; see
/// <see cref="TorGate.WaitUntilTunnelStable"/>) and then goes out only
/// through the local SOCKS5 listener (<c>127.0.0.1:<see cref="Config.ProxyPort"/></c>).
/// There is deliberately no direct fallback: when Tor never comes up the
/// request simply does not happen (the install counter retries on the next
/// launch, the update check on the next connect), so this app never has a
/// direct fingerprint on the wire.
/// </summary>
internal static class TorGate
{
    /// <summary>How long a deferred request may wait for Tor to come up.</summary>
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// True when Tor is up and usable: the tunnel reported connected (or a
    /// proxy endpoint / proxy chain is live) and it is not mid-teardown or
    /// mid-reconnect, where the local SOCKS listener may not answer.
    /// </summary>
    public static bool IsConnected
    {
        get
        {
            var s = AppState.State;
            if (s.Stopping || s.Reconnecting) return false;
            return s.Connected
                || s.SocksEndpoint.Length > 0
                || ChainStatus.Connected == AppState.Chain.Status;
        }
    }

    /// <summary>
    /// Polls until Tor is connected or <see cref="WaitTimeout"/> passes.
    /// Callers run this on a background thread: the connect counter is
    /// launched at the moment the user taps connect, i.e. *before* Tor is
    /// up, so it has to wait for the connection instead of failing it.
    /// </summary>
    public static bool WaitUntilConnected()
    {
        var deadline = DateTime.UtcNow + WaitTimeout;
        while (!IsConnected)
        {
            if (DateTime.UtcNow >= deadline) return false;
            Thread.Sleep(PollInterval);
        }
        return true;
    }

    /// <summary>
    /// How long the tunnel gets to settle after it is confirmed usable before
    /// any request (update check or statistic counter) goes out.
    /// </summary>
    private static readonly TimeSpan TunnelSettleDelay = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Polls until the tunnel is <em>confirmed</em> usable -- connected and
    /// <see cref="VpnState.ExitConfirmed"/> set, i.e. the exit locator has
    /// actually carried traffic through it -- and then waits a further
    /// <see cref="TunnelSettleDelay"/> before returning true.
    ///
    /// Bare "connected" is not enough in TUN mode: the moment the tunnel is
    /// created the SOCKS listener may still be warming its first circuit, so
    /// a request fired at connect time rides a half-built circuit and dies
    /// with a transient error that swallows the update banner / loses the
    /// counter hit. Waiting for the confirmed exit plus a settle minute
    /// means every request goes out over an already-proven circuit.
    ///
    /// If the tunnel is connected but never gets confirmed within
    /// <see cref="WaitTimeout"/> (the locator could not resolve a country
    /// even though traffic flows), the caller proceeds on the connected
    /// state alone rather than never checking at all; the settle minute is
    /// then counted from the connection, which has had the whole wait to
    /// stabilise. Returns false only when there is no live connection, or it
    /// drops during the settle.
    /// </summary>
    public static bool WaitUntilTunnelStable()
    {
        var deadline = DateTime.UtcNow + WaitTimeout;
        var confirmedAt = default(DateTime?);
        while (true)
        {
            if (!IsConnected)
            {
                if (confirmedAt != null)
                {
                    // Dropped while settling: the check must not go out over a
                    // half-dead tunnel.
                    return false;
                }
                if (DateTime.UtcNow >= deadline) return false;
            }
            else if (confirmedAt == null && AppState.State.ExitConfirmed)
            {
                confirmedAt = DateTime.UtcNow;
            }

            if (confirmedAt != null &&
                DateTime.UtcNow >= confirmedAt.Value + TunnelSettleDelay)
            {
                return true;
            }

            // Fallback: connected the whole time but the exit never confirmed.
            // By now the tunnel has had <see cref="WaitTimeout"/> to settle.
            if (confirmedAt == null && IsConnected && DateTime.UtcNow >= deadline)
            {
                return true;
            }

            Thread.Sleep(PollInterval);
        }
    }

    /// <summary>An HTTP client whose only route out is the local Tor SOCKS5 listener.</summary>
    public static HttpClient CreateTorClient(TimeSpan timeout)
    {
        var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy($"socks5://127.0.0.1:{Config.ProxyPort}"),
            UseProxy = true,
            ConnectTimeout = timeout,
        };
        return new HttpClient(handler) { Timeout = timeout };
    }
}

/// <summary>
/// One GET for one statistic, retried only when the previous attempt really
/// failed.
///
/// The install and connect numbers are Codeberg release-asset download counters,
/// so the request *is* the event: every request that reaches the asset bumps
/// the number by one. That makes duplicates expensive and retries safe only
/// when the last request genuinely did not complete, which is exactly what this
/// helper enforces:
///
///  - attempts run in sequence, never in parallel, and one asset is never
///    requested twice at the same time (a second caller waits for the first);
///  - the next attempt happens only after a timeout, a network error, or a
///    non-success HTTP status -- a 200 ends the loop immediately;
///  - the body is copied to Stream.Null and discarded. Nothing is written to
///    disk, so there is no file to save, clean up, or leak;
///  - the total number of attempts is bounded, so a machine that is offline
///    does not spin.
/// </summary>
internal static class StatBeacon
{
    private const string TAG = "StatBeacon";

    /// <summary>One try plus three retries. Failures do not count as downloads.</summary>
    private const int MaxAttempts = 4;

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private static readonly object GateLock = new();
    private static readonly Dictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);

    /// <summary>
    /// Requests <paramref name="url"/> until it succeeds or the attempts run
    /// out. Returns true only when the asset was actually served.
    /// </summary>
    public static bool Hit(string name, string url, string userAgent)
    {
        var gate = Gate(name);
        gate.Wait();
        try
        {
            for (var attempt = 1; attempt <= MaxAttempts; attempt++)
            {
                if (attempt > 1) Thread.Sleep(BackoffMs(attempt));
                // Fail closed: no Tor, no request -- never a direct one. The
                // first attempt of a connect counter runs before the tunnel
                // is up, so this waits for it (bounded, see TorGate), and an
                // extra minute after the tunnel is confirmed, so it never
                // rides the half-built first circuit.
                if (!TorGate.WaitUntilTunnelStable())
                {
                    AppLog.W(TAG, $"{name} skipped: tunnel not stable");
                    return false;
                }
                if (TryOnce(name, url, userAgent)) return true;
            }
            AppLog.W(TAG, $"{name} still not counted after {MaxAttempts} attempts");
            return false;
        }
        finally
        {
            gate.Release();
        }
    }

    private static SemaphoreSlim Gate(string name)
    {
        lock (GateLock)
        {
            if (Gates.TryGetValue(name, out var existing)) return existing;
            var created = new SemaphoreSlim(1, 1);
            Gates[name] = created;
            return created;
        }
    }

    /// <summary>1s, 3s, 7s: long enough to clear a dropped link, short enough to finish.</summary>
    private static int BackoffMs(int attempt) => attempt switch
    {
        2 => 1_000,
        3 => 3_000,
        _ => 7_000,
    };

    private static bool TryOnce(string name, string url, string userAgent)
    {
        try
        {
            using var cts = new CancellationTokenSource(RequestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            // Codeberg rejects a request without a UA on some paths; this is not
            // the app's real browsing identity, just a counter ping.
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            request.Headers.TryAddWithoutValidation("Accept", "application/octet-stream");

            using var http = TorGate.CreateTorClient(RequestTimeout);
            using var resp = http.Send(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var code = (int)resp.StatusCode;
            // Read the response out and drop it. The read is what guarantees the
            // transfer finished, and no byte of it ever reaches a file.
            using (var body = resp.Content.ReadAsStream(cts.Token))
            {
                body.CopyTo(Stream.Null);
            }

            if (code is >= 200 and <= 399)
            {
                AppLog.I(TAG, $"{name} counted (HTTP {code})");
                return true;
            }
            AppLog.W(TAG, $"{name} attempt got HTTP {code}");
            return false;
        }
        catch (Exception e)
        {
            AppLog.W(TAG, $"{name} attempt failed: {e.Message}");
            return false;
        }
    }
}