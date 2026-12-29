using DeltaTor.Core.Util;

namespace DeltaTor.Core;

/// <summary>
/// The Proxy Chain: Tor is still alive underneath its SOCKS bridge, and on top
/// of that a tunneled connection lands on a ProtonVPN server over OpenVPN:
///
///     apps → [chain TUN] → OpenVPN(TCP/tls-crypt) → SOCKS5 → Tor → ProtonVPN → internet
///
/// The OpenVPN protocol runs in ovpn-helper.exe (<see cref="OvpnHelper"/>);
/// this class owns the policy (retry, fallback, switching), the Wintun chain
/// adapter, and the lifecycle state published to the UI. DNS read off the
/// chain TUN is answered by Tor's own resolver inside the helper, never by the
/// ProtonVPN server behind the chain. Tor's own outbound links are pinned to
/// the physical route so they never follow the chain's default route back into
/// the tunnel they sit under.
/// </summary>
public sealed class OvpnChainEngine
{
    private const string Tag = "Chain";

    /// <summary>The same server gets three consecutive chances before the next one is tried.</summary>
    private const int RetriesPerHost = 3;

    /// <summary>Space between the attempts of one server: a Tor circuit change breathes.</summary>
    private const long RetryDelayMs = 4_000L;

    /// <summary>Next-best servers probed before the chain gives up and hands back to Tor.</summary>
    private const int FallbackServers = 2;

    private readonly Func<TorRunner?> _runner;
    private readonly Action<string, int> _onEstablished;
    private readonly Action<string> _onExhausted;
    private readonly Action _onStoppedByUser;
    private readonly Action _onStateChanged;

    private readonly object _sync = new();

    private Task? _job;
    private CancellationTokenSource? _jobCts;
    private CancellationTokenSource? _sessionCts;
    private OvpnHelper? _helper;
    private IChainTun? _tun;

    private bool _running;
    private bool _deliberate;

    private bool _restoreOnEnd = true;
    private string? _pendingSwitch;

    public OvpnChainEngine(
        Func<TorRunner?> runner,
        Action<string, int> onEstablished,
        Action<string> onExhausted,
        Action onStoppedByUser,
        Action onStateChanged)
    {
        _runner = runner;
        _onEstablished = onEstablished;
        _onExhausted = onExhausted;
        _onStoppedByUser = onStoppedByUser;
        _onStateChanged = onStateChanged;
    }

    /// <summary>True while the chain owns the VPN interface (or is trying to).</summary>
    public bool IsActive
    {
        get { lock (_sync) return _running; }
    }

    public void Start(string serverId)
    {
        var server = ProxyChainManager.FindById(serverId);
        if (server is null)
        {
            AppLog.W(Tag, $"chain start for unknown server: {serverId}");
            return;
        }

        lock (_sync)
        {
            if (_running)
            {
                AppLog.I(Tag, "chain start ignored: already running");
                return;
            }

            _running = true;
            _deliberate = false;
            _restoreOnEnd = true;
            _pendingSwitch = null;
        }

        SetChain(s => s with
        {
            Status = ChainStatus.Connecting,
            Host = server.Host,
            Port = server.Port,
            Message = "",
            UrlMs = -1,
            Tested = -1,
            TestTotal = -1
        });

        _jobCts = new CancellationTokenSource();
        var token = _jobCts.Token;
        _job = Task.Run(() => RunPolicyGuardedAsync(serverId, token), token);
    }

    public void SwitchTo(string serverId)
    {
        if (!IsActive)
        {
            Start(serverId);
            return;
        }

        var server = ProxyChainManager.FindById(serverId);
        lock (_sync)
        {
            _pendingSwitch = serverId;
            _restoreOnEnd = false;
            _deliberate = true;
        }

        SetChain(s => s with
        {
            Status = ChainStatus.Stopping,
            Host = server?.Host ?? s.Host,
            Port = server?.Port ?? s.Port,
            Message = "switching..."
        });
        InterruptCurrent();
    }

    /// <summary>
    /// The service itself is taking the chain down (STOP VPN): no restore is
    /// asked for, because whoever calls knows what the next state should be.
    /// </summary>
    public void StopWithoutRestore()
    {
        if (!IsActive) return;

        lock (_sync)
        {
            _restoreOnEnd = false;
            _deliberate = true;
        }

        SetChain(s => s with { Status = ChainStatus.Stopping });
        InterruptCurrent();
    }

    /// <summary>The user pulled the plug: disconnect the OpenVPN session properly.</summary>
    public void Stop()
    {
        if (!IsActive) return;

        lock (_sync)
        {
            _restoreOnEnd = true;
            _deliberate = true;
        }

        SetChain(s => s with { Status = ChainStatus.Stopping });
        InterruptCurrent();
    }

    /// <summary>The whole service is going down; no polite bye message is needed.</summary>
    public void Shutdown()
    {
        lock (_sync)
        {
            _deliberate = true;
        }

        InterruptCurrent();
        try { _jobCts?.Cancel(); } catch { /* already cancelled */ }
        lock (_sync)
        {
            _running = false;
        }

        AppState.UpdateChain(_ => new ChainState());
    }

    private void InterruptCurrent()
    {
        // Cancelling the session token wakes WaitAsync immediately; a connect
        // still inside OvpnHelper.Start kills the helper process, and the
        // session's finally block closes the adapter and stops the helper.
        CancellationTokenSource? cts;
        lock (_sync)
        {
            cts = _sessionCts;
        }

        try { cts?.Cancel(); } catch { /* already gone */ }
    }

    private async Task RunPolicyGuardedAsync(string serverId, CancellationToken token)
    {
        try
        {
            await RunPolicyAsync(serverId, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // shutdown cancelled the loop; nothing to report
        }
        catch (Exception e)
        {
            AppLog.E(Tag, "chain policy crashed", e);
            if (!IsDeliberate)
            {
                _onExhausted(e.Message.Length > 0 ? e.Message : "internal error");
            }
        }
        finally
        {
            bool restore;
            string? next;
            lock (_sync)
            {
                restore = _deliberate && _restoreOnEnd && _pendingSwitch is null;
                next = _pendingSwitch;
                _pendingSwitch = null;
                _restoreOnEnd = true;
                _deliberate = false;
                _running = false;
            }

            if (restore)
            {
                _onStoppedByUser();
            }
            else if (next is not null)
            {
                Start(next);
            }
            else
            {
                var status = AppState.Chain.Status;
                if (status is ChainStatus.Connecting or ChainStatus.Stopping)
                {
                    AppState.UpdateChain(_ => new ChainState());
                }
            }
        }
    }

    private bool IsDeliberate
    {
        get { lock (_sync) return _deliberate; }
    }

    private async Task RunPolicyAsync(string serverId, CancellationToken token)
    {
        var runner = _runner();
        var physical = ChainNetwork.PrepareHostRoutes(runner?.ActiveBridgeLines() ?? Array.Empty<string>());
        if (physical is null)
        {
            AppLog.W(Tag, "no physical IPv4 path; the chain cannot open without it");
            _onExhausted("no physical network path");
            return;
        }

        // Tor itself must keep leaving through the interface it bootstrapped
        // on; lyrebird's bridge endpoints are pinned by the host routes above.
        if (runner is not null && !runner.SetOutboundBindAddress(physical.Address))
        {
            AppLog.W(Tag, "could not pin Tor's outbound address; loop prevention is weaker");
        }

        try
        {
            await RunAttemptsAsync(serverId, token).ConfigureAwait(false);
        }
        finally
        {
            runner?.SetOutboundBindAddress(null);
            ChainNetwork.ReleaseHostRoutes();
            ChainNetwork.FlushDns();
        }
    }

    private async Task RunAttemptsAsync(string serverId, CancellationToken token)
    {
        var candidates = BuildCandidates(serverId);
        var reason = "no attempt succeeded";

        foreach (var candidate in candidates)
        {
            if (IsDeliberate || token.IsCancellationRequested) return;

            for (var attempt = 1; attempt <= RetriesPerHost; attempt++)
            {
                if (IsDeliberate || token.IsCancellationRequested) return;

                var message = attempt == 1 ? "" : $"attempt {attempt}/{RetriesPerHost}";
                SetChain(s => s with
                {
                    Status = ChainStatus.Connecting,
                    Host = candidate.Host,
                    Port = candidate.Port,
                    Message = message
                });
                AppLog.I(Tag, $"chain attempt {candidate.Id} {candidate.Host}:{candidate.Port} {message}");

                var outcome = await RunSessionAsync(candidate, token).ConfigureAwait(false);

                if (outcome.Negotiated && IsDeliberate)
                {
                    return;
                }

                if (outcome.Negotiated)
                {
                    reason = outcome.Log.Length > 0 ? outcome.Log : "tunnel dropped";
                    AppLog.I(Tag, $"chain drop: {reason}");
                }
                else
                {
                    reason = outcome.Log;
                    AppLog.W(Tag, $"chain fail: {reason}");
                }

                if (IsDeliberate || token.IsCancellationRequested) return;
                await Task.Delay((int)RetryDelayMs, token).ConfigureAwait(false);
            }

            SetChain(s => s with { Message = "next server..." });
        }

        if (IsDeliberate || token.IsCancellationRequested) return;
        _onExhausted(reason);
    }

    private static List<ProxyChainManager.Server> BuildCandidates(string serverId)
    {
        var list = new List<ProxyChainManager.Server>();
        var server = ProxyChainManager.FindById(serverId);
        if (server is null) return list;
        list.Add(server);
        if (Config.ChainAutoFallback)
        {
            foreach (var next in ProxyChainManager.BestServers(serverId, FallbackServers))
            {
                list.Add(next);
            }
        }

        return list;
    }

    private sealed record Outcome(bool Negotiated, string Log);

    private sealed record TunnelInfo(string Ip, string Gw, int Mtu, int PeerId, string NetMask);

    private static TunnelInfo ParseInfo(string raw)
    {
        var p = raw.Split('|');
        return new TunnelInfo(
            Ip: p.Length > 0 ? p[0] : "",
            Gw: p.Length > 1 ? p[1] : "",
            Mtu: p.Length > 2 && int.TryParse(p[2], out var mtu) ? mtu : 1500,
            PeerId: p.Length > 3 && int.TryParse(p[3], out var peer) ? peer : -1,
            NetMask: p.Length > 4 ? p[4] : "");
    }

    private static bool IsIpv4(string s)
    {
        var parts = s.Split('.');
        if (parts.Length != 4) return false;
        foreach (var p in parts)
        {
            if (p.Length == 0 || !p.All(char.IsDigit)) return false;
            if (!int.TryParse(p, out var v) || v is < 0 or > 255) return false;
        }
        return true;
    }

    private static int PrefixForNetmask(string mask)
    {
        if (!IsIpv4(mask)) return 32;
        var parts = mask.Split('.').Select(int.Parse).ToArray();
        var value = (uint)((parts[0] << 24) | (parts[1] << 16) | (parts[2] << 8) | parts[3]);
        var inverted = ~value;
        if ((inverted & (inverted + 1)) != 0) return 32;
        var bits = 0;
        for (var i = 0; i < 32; i++)
        {
            if ((value & (1u << (31 - i))) != 0) bits++;
            else break;
        }
        return bits;
    }

    /// <summary>
    /// One full session lifecycle. Returns once the negotiation either succeeded
    /// and the tunnel later ended, or failed never having carried a packet.
    /// </summary>
    private async Task<Outcome> RunSessionAsync(ProxyChainManager.Server server, CancellationToken token)
    {
        var configText = ProxyChainManager.ConfigText(server.Id);
        if (configText is null)
        {
            return new Outcome(false, $"config {server.Id} is not available");
        }

        var ended = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        lock (_sync)
        {
            _sessionCts = sessionCts;
        }

        IChainTun? tun = null;
        OvpnHelper? helper = null;
        try
        {
            var runner = _runner();
            var dnsPort = runner?.DnsPort ?? 0;
            helper = OvpnHelper.Start(
                configText,
                Config.ProxyPort,
                dnsPort,
                log: line => AppLog.I(Tag, $"[{server.Id}] {line}"),
                onPacket: packet =>
                {
                    var t = tun;
                    if (t is null) return;
                    try { t.Write(packet, 0, packet.Length); } catch { /* tunnel closing */ }
                },
                onEnded: message => ended.TrySetResult(message),
                sessionCts.Token);
            lock (_sync)
            {
                _helper = helper;
            }

            if (sessionCts.IsCancellationRequested)
            {
                return new Outcome(false, "cancelled");
            }

            var info = ParseInfo(helper.Info);
            if (info.Ip.Length == 0)
            {
                return new Outcome(false, "no tunnel address from server");
            }

            var factory = ChainTun.Factory;
            if (factory is null)
            {
                return new Outcome(false, "chain tunnel adapter is not available");
            }
            tun = factory();
            if (tun is null)
            {
                return new Outcome(false, "chain tunnel adapter is not available");
            }
            lock (_sync)
            {
                _tun = tun;
            }

            var dns = IsIpv4(info.Gw) ? info.Gw : IsIpv4(info.Ip) ? info.Ip : "1.1.1.1";
            var mtu = info.Mtu is >= 1280 and <= 1500 ? info.Mtu : 1500;
            tun.Configure(info.Ip, PrefixForNetmask(info.NetMask), mtu, new[] { dns }, routeAll: true);
            if (!tun.Establish())
            {
                return new Outcome(false, "could not establish the chain adapter");
            }

            var localTun = tun;
            var localHelper = helper;
            _ = Task.Run(() =>
            {
                var buf = new byte[65535];
                while (!sessionCts.IsCancellationRequested)
                {
                    int n;
                    try
                    {
                        n = localTun.Read(buf, 0, buf.Length);
                    }
                    catch
                    {
                        break;
                    }
                    if (n <= 0) break;
                    if (!localHelper.WritePacket(buf, n)) break;
                }
            });

            SetChain(s => s with
            {
                Status = ChainStatus.Connected,
                Host = server.Host,
                Port = server.Port,
                Message = ""
            });
            _onEstablished(server.Host, server.Port);
            AppLog.I(Tag, $"chain established {server.Id} ip={info.Ip} gw={info.Gw} mtu={info.Mtu}");

            string dropLog;
            try
            {
                dropLog = await ended.Task.WaitAsync(sessionCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new Outcome(false, "cancelled");
            }

            return new Outcome(true, dropLog.Length > 0 ? dropLog : "tunnel closed");
        }
        catch (OperationCanceledException)
        {
            return new Outcome(false, "cancelled");
        }
        catch (Exception e)
        {
            return new Outcome(false, e.Message.Length > 0 ? e.Message : "session error");
        }
        finally
        {
            lock (_sync)
            {
                _sessionCts = null;
                _helper = null;
                _tun = null;
            }
            try { tun?.Close(); } catch { /* already gone */ }
            try { helper?.Dispose(); } catch { /* already gone */ }
        }
    }

    private void SetChain(Func<ChainState, ChainState> block)
    {
        AppState.UpdateChain(block);
        _onStateChanged();
    }
}
