using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeltaTor.Core.Util;

namespace DeltaTor.Core;

/// <summary>
/// The ProtonVPN server pool behind the Proxy Chain: fetches the OVPN config
/// archive once a day (direct first, from behind Tor if the direct route is
/// censored away), probes each config with a *real* OpenVPN handshake through
/// Tor, ranks the pool by measured delay, and measures the live chain with a
/// URL request once it exists.
///
/// The archive embeds the account's OpenVPN credentials, so it is cached only
/// in the private app data folder and never written to logs.
/// </summary>
public static class ProxyChainManager
{
    private const string Tag = "ChainList";

    /// <summary>The daily-updated ProtonVPN OpenVPN TCP configuration archive.</summary>
    private const string ConfigUrl =
        "https://github.com/the-Delta-Kronecker/ProtonVPN-Configs/raw/refs/heads/main/zips/ProtonVPN_OVPN_TCP.zip";

    private const int ListVersion = 2;
    private const int MaxArchiveBytes = 32 * 1024 * 1024;

    /// <summary>What an untested/failed measurement is stored as.</summary>
    private const long NoDelay = -1L;

    /// <summary>One day, with a margin so an update is not skipped over midnight drift.</summary>
    private const long RefreshMillis = 20L * 60 * 60 * 1000;

    private const int BatchSize = 10;
    private const long ProbeTimeoutMs = 45_000L;

    /// <summary>The request the live chain is measured with.</summary>
    public const string DefaultTestUrl = "http://connectivitycheck.gstatic.com/generate_204";

    private const int UrlTimeoutMs = 10_000;

    private static readonly Dictionary<string, string> CountryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CA"] = "Canada",
        ["CH"] = "Switzerland",
        ["JP"] = "Japan",
        ["MX"] = "Mexico",
        ["NL"] = "Netherlands",
        ["NO"] = "Norway",
        ["PL"] = "Poland",
        ["RO"] = "Romania",
        ["SG"] = "Singapore",
        ["US"] = "United States",
    };

    /// <summary>A section header for the config sheet: one country, any count.</summary>
    public sealed record Country(string Code, string Name);

    public sealed record Server(
        string Id,
        string Host,
        int Port,
        long DelayMs = NoDelay,
        string CountryCode = "",
        string CountryName = "")
    {
        public string Key => Id;
        public bool Tested => DelayMs >= 0;

        /// <summary><c>nl-free-2.protonvpn.tcp.ovpn</c> -> <c>NL-FREE#2</c>.</summary>
        public string DisplayName
        {
            get
            {
                var dot = Id.IndexOf('.');
                var baseName = (dot > 0 ? Id[..dot] : Id).ToUpperInvariant();
                return Regex.Replace(baseName, "-(\\d+)$", "#$1");
            }
        }
    }

    private static readonly object Gate = new();
    private static readonly object ListGate = new();

    private static bool _initialized;
    private static long _updatedAtMillis;
    private static List<Country> _countries = new();
    private static List<Server> _servers = new();
    private static int _fetching;
    private static volatile bool _testing;

    private static string ListFile => Path.Combine(AppPaths.Root, "proxy_chain.json");
    private static string ArchiveFile => Path.Combine(AppPaths.Root, "proton_ovpn_tcp.zip");

    /// <summary>Snapshots for the config sheet, grouped by country and already ranked.</summary>
    public static IReadOnlyList<Server> Servers
    {
        get { lock (Gate) return _servers.ToArray(); }
    }

    public static IReadOnlyList<Country> Countries
    {
        get { lock (Gate) return _countries.ToArray(); }
    }

    public static long UpdatedAtMillis
    {
        get { lock (Gate) return _updatedAtMillis; }
    }

    public static bool Testing => _testing;

    public static bool Fetching => Volatile.Read(ref _fetching) != 0;

    public static Server? FindById(string id)
    {
        lock (Gate) return _servers.FirstOrDefault(s => s.Id == id);
    }

    public static void Init()
    {
        if (_initialized) return;
        lock (Gate)
        {
            if (_initialized) return;
            _initialized = true;
        }

        Load();
        ClearProbes();
    }

    /// <summary>
    /// One update of the ProtonVPN config pool per day, the Windows stand-in
    /// for the Android daily worker.
    /// </summary>
    public static async Task DailyLoopAsync(CancellationToken token = default)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromHours(24), token).ConfigureAwait(false);
                await UpdateIfNeededAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                AppLog.W(Tag, $"daily chain update failed: {e.Message}");
            }
        }
    }

    // -------------------------------------------------------------- freshness

    /// <summary>
    /// Drop every stored probe delay. Runs at app start and whenever the user
    /// disconnects, so the sheet only carries numbers from this session.
    /// </summary>
    public static void ClearProbes()
    {
        bool changed;
        lock (ListGate)
        {
            lock (Gate)
            {
                changed = _servers.Any(s => s.DelayMs >= 0);
                if (!changed) return;
                _servers = _servers.Select(s => s with { DelayMs = NoDelay }).ToList();
            }
        }

        if (!changed) return;
        Publish();
        _ = Task.Run(Save);
        AppLog.I(Tag, "probe delays cleared");
    }

    // ------------------------------------------------------------------ store

    private sealed class FileRoot
    {
        public int v { get; set; }
        public long updated { get; set; }
        public List<FileCountry> countries { get; set; } = new();
        public List<FileServer> servers { get; set; } = new();
    }

    private sealed class FileCountry
    {
        public string c { get; set; } = "";
        public string n { get; set; } = "";
    }

    private sealed class FileServer
    {
        public string id { get; set; } = "";
        public string h { get; set; } = "";
        public int p { get; set; }
        public long? ms { get; set; }
        public string cc { get; set; } = "";
        public string cn { get; set; } = "";
    }

    private static void Load()
    {
        try
        {
            var path = ListFile;
            if (!File.Exists(path)) return;
            var root = JsonSerializer.Deserialize<FileRoot>(File.ReadAllText(path));
            if (root is null) return;
            if (root.v != ListVersion)
            {
                AppLog.I(Tag, "cached chain list is from an older format; refetching");
                return;
            }

            lock (Gate)
            {
                _updatedAtMillis = root.updated;
                _countries = root.countries
                    .Select(c => new Country(c.c, c.n))
                    .ToList();
                _servers = Sorted(root.servers
                    .Where(s => !string.IsNullOrEmpty(s.id))
                    .Select(s => new Server(s.id, s.h, s.p, s.ms ?? NoDelay, s.cc, s.cn)));
            }

            Publish();
        }
        catch (Exception e)
        {
            AppLog.W(Tag, $"chain list restore failed: {e.Message}");
        }
    }

    private static void Save()
    {
        try
        {
            FileRoot root;
            lock (Gate)
            {
                root = new FileRoot
                {
                    v = ListVersion,
                    updated = _updatedAtMillis,
                    countries = _countries
                        .Select(c => new FileCountry { c = c.Code, n = c.Name })
                        .ToList(),
                    servers = _servers
                        .Select(s => new FileServer
                        {
                            id = s.Id,
                            h = s.Host,
                            p = s.Port,
                            ms = s.DelayMs,
                            cc = s.CountryCode,
                            cn = s.CountryName
                        })
                        .ToList()
                };
            }

            var json = JsonSerializer.Serialize(root);
            var tmp = ListFile + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, ListFile, overwrite: true);
        }
        catch (Exception e)
        {
            AppLog.W(Tag, $"chain list save failed: {e.Message}");
        }
    }

    private static void SaveArchive(byte[] bytes)
    {
        try
        {
            var tmp = ArchiveFile + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, ArchiveFile, overwrite: true);
        }
        catch (Exception e)
        {
            AppLog.W(Tag, $"config archive save failed: {e.Message}");
        }
    }

    private static void Publish() => AppState.UpdateChain(state => state);

    private static int CountryIndex(Server server)
    {
        var code = server.CountryCode;
        if (string.IsNullOrWhiteSpace(code)) return int.MaxValue;
        lock (Gate)
        {
            var index = _countries.FindIndex(c => c.Code == code);
            return index < 0 ? int.MaxValue - 1 : index;
        }
    }

    private static long DelayOrder(Server server) =>
        server.DelayMs < 0 ? long.MaxValue : server.DelayMs;

    private static List<Server> Sorted(IEnumerable<Server> servers)
    {
        var list = servers.ToList();
        list.Sort((a, b) =>
        {
            var byCountry = CountryIndex(a).CompareTo(CountryIndex(b));
            return byCountry != 0 ? byCountry : DelayOrder(a).CompareTo(DelayOrder(b));
        });
        return list;
    }

    // ------------------------------------------------------------------ daily

    public static async Task UpdateIfNeededAsync()
    {
        Init();

        bool freshEnough;
        lock (Gate)
        {
            freshEnough = _servers.Count > 0 &&
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _updatedAtMillis < RefreshMillis &&
                File.Exists(ArchiveFile);
        }

        if (freshEnough) return;

        await UpdateNowAsync().ConfigureAwait(false);
    }

    public static async Task<bool> UpdateNowAsync()
    {
        if (Interlocked.CompareExchange(ref _fetching, 1, 0) != 0) return false;
        try
        {
            var bytes = await FetchAsync(viaTor: false).ConfigureAwait(false);
            if (bytes is null)
            {
                AppLog.I(Tag, "direct fetch failed, retrying behind Tor");
                bytes = await FetchAsync(viaTor: true).ConfigureAwait(false);
            }

            if (bytes is null)
            {
                AppLog.W(Tag, "config archive fetch failed on both routes");
                return false;
            }

            var parsed = ParseArchive(bytes);
            if (parsed.Count == 0)
            {
                AppLog.W(Tag, "config archive came back empty");
                return false;
            }

            var orderedCountries = new List<Country>();
            var seenCountries = new HashSet<string>(StringComparer.Ordinal);
            foreach (var server in parsed)
            {
                if (server.CountryCode.Length == 0) continue;
                if (seenCountries.Add(server.CountryCode))
                {
                    orderedCountries.Add(new Country(server.CountryCode, server.CountryName));
                }
            }

            List<Server> merged;
            lock (Gate)
            {
                var previous = _servers.ToDictionary(s => s.Key, s => s, StringComparer.Ordinal);
                merged = Sorted(parsed.Select(fresh =>
                {
                    if (previous.TryGetValue(fresh.Key, out var prior))
                    {
                        return fresh with { DelayMs = prior.DelayMs };
                    }

                    return fresh;
                }));

                _countries = orderedCountries;
                _updatedAtMillis = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _servers = merged;
            }

            SaveArchive(bytes);
            Save();
            Publish();
            AppLog.I(Tag,
                $"config archive updated: {merged.Count} servers, {orderedCountries.Count} countries");
            return true;
        }
        finally
        {
            Interlocked.Exchange(ref _fetching, 0);
        }
    }

    private static async Task<byte[]?> FetchAsync(bool viaTor)
    {
        try
        {
            using var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(15),
                UseProxy = viaTor
            };
            if (viaTor)
            {
                handler.Proxy = new WebProxy($"socks5://127.0.0.1:{Config.ProxyPort}");
            }

            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            var bytes = await client.GetByteArrayAsync(ConfigUrl).ConfigureAwait(false);
            if (bytes.Length > MaxArchiveBytes)
            {
                AppLog.W(Tag, $"config archive too large: {bytes.Length} bytes");
                return null;
            }
            return bytes.Length > 0 ? bytes : null;
        }
        catch (Exception e)
        {
            AppLog.D(Tag, $"fetch ({(viaTor ? "tor" : "direct")}) failed: {e.Message}");
            return null;
        }
    }

    private static List<Server> ParseArchive(byte[] bytes)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var output = new List<Server>();
        var countryPattern = new Regex(@"^([A-Za-z]{2})-");
        using var stream = new MemoryStream(bytes);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        foreach (var entry in zip.Entries)
        {
            var slash = entry.FullName.LastIndexOf('/');
            var name = slash >= 0 ? entry.FullName[(slash + 1)..] : entry.FullName;
            if (!name.EndsWith(".ovpn", StringComparison.OrdinalIgnoreCase)) continue;

            string text;
            using (var reader = new StreamReader(entry.Open(), Encoding.UTF8))
            {
                text = reader.ReadToEnd();
            }

            var remotes = ParseRemotes(text);
            if (remotes.Count == 0) continue;
            var chosen = remotes.FirstOrDefault(r => r.Port == 443);
            if (chosen.Host is null) chosen = remotes[0];

            var match = countryPattern.Match(name);
            var cc = match.Success ? match.Groups[1].Value.ToUpperInvariant() : "";
            var cn = CountryNames.TryGetValue(cc, out var mapped) ? mapped : cc;

            if (seen.Add(name))
            {
                output.Add(new Server(name, chosen.Host, chosen.Port, NoDelay, cc, cn));
            }
        }
        return output;
    }

    private static List<(string Host, int Port)> ParseRemotes(string text)
    {
        var output = new List<(string Host, int Port)>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("remote ", StringComparison.Ordinal)) continue;
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2) continue;
            var host = fields[1].ToLowerInvariant();
            var port = fields.Length > 2 && int.TryParse(fields[2], out var p) ? p : 443;
            if (host.Length > 0 && port is >= 1 and <= 65535) output.Add((host, port));
        }
        return output;
    }

    /// <summary>The raw .ovpn content for a cached server, or null if unavailable.</summary>
    public static string? ConfigText(string id)
    {
        try
        {
            if (!File.Exists(ArchiveFile)) return null;
            using var stream = File.OpenRead(ArchiveFile);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                var slash = entry.FullName.LastIndexOf('/');
                var name = slash >= 0 ? entry.FullName[(slash + 1)..] : entry.FullName;
                if (name != id) continue;
                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                return reader.ReadToEnd();
            }
            return null;
        }
        catch (Exception e)
        {
            AppLog.W(Tag, $"config read failed for {id}: {e.Message}");
            return null;
        }
    }

    // ---------------------------------------------------------------- ranking

    public static IReadOnlyList<Server> BestServers(string? excludeId, int limit)
    {
        lock (Gate)
        {
            return _servers
                .Where(s => s.Id != excludeId)
                .OrderBy(DelayOrder)
                .Take(limit)
                .ToArray();
        }
    }

    // ------------------------------------------------------------ probing

    public static async Task<bool> TestAllAsync()
    {
        if (_testing) return false;
        List<Server> pool;
        lock (Gate) pool = _servers.ToList();
        if (pool.Count == 0) return false;
        if (!TorSocksBridge.IsRunning())
        {
            AppLog.W(Tag, "probe skipped: the Tor bridge is not running");
            return false;
        }

        _testing = true;
        AppState.UpdateChain(s => s with { Tested = 0, TestTotal = pool.Count });

        try
        {
            using var semaphore = new SemaphoreSlim(BatchSize, BatchSize);
            var done = 0;
            var results = new System.Collections.Concurrent.ConcurrentDictionary<string, long>(
                StringComparer.Ordinal);

            var tasks = pool.Select(async server =>
            {
                await semaphore.WaitAsync().ConfigureAwait(false);
                try
                {
                    var delay = await ProbeServerAsync(server).ConfigureAwait(false);
                    if (delay is not null) results[server.Key] = delay.Value;
                    ApplyDelay(server.Key, delay ?? NoDelay);
                    var finished = Interlocked.Increment(ref done);
                    AppState.UpdateChain(s => s with { Tested = finished });
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks).ConfigureAwait(false);

            lock (Gate)
            {
                _servers = Sorted(_servers.Select(s =>
                    s with { DelayMs = results.TryGetValue(s.Key, out var ms) ? ms : NoDelay }));
            }

            Save();
            Publish();
            AppLog.I(Tag, $"probe finished: {results.Count}/{pool.Count} reachable");
            return results.Count > 0;
        }
        finally
        {
            _testing = false;
            AppState.UpdateChain(s => s with { Tested = -1, TestTotal = -1 });
        }
    }

    private static void ApplyDelay(string key, long delayMs)
    {
        lock (ListGate)
        {
            lock (Gate)
            {
                _servers = Sorted(_servers.Select(s => s.Key == key ? s with { DelayMs = delayMs } : s));
            }
        }

        Publish();
    }

    /// <summary>
    /// One full OpenVPN handshake against a single server through Tor. Returns
    /// the measured handshake time in milliseconds, or null on failure.
    /// </summary>
    private static async Task<long?> ProbeServerAsync(Server server)
    {
        var text = ConfigText(server.Id);
        if (text is null) return null;
        var ms = await Task.Run(() => OvpnHelper.Probe(text, Config.ProxyPort, (int)ProbeTimeoutMs))
            .ConfigureAwait(false);
        return ms > 0 ? ms : null;
    }

    // -------------------------------------------------------------- URL test

    public static async Task<int> MeasureChainUrlAsync()
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var handler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromMilliseconds(UrlTimeoutMs),
                UseProxy = false
            };
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromMilliseconds(UrlTimeoutMs)
            };

            using var response = await client.GetAsync(Config.ChainTestUrl).ConfigureAwait(false);
            await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            return (int)stopwatch.ElapsedMilliseconds;
        }
        catch (Exception e)
        {
            AppLog.W(Tag, $"chain URL test failed: {e.Message}");
            return -1;
        }
    }
}
