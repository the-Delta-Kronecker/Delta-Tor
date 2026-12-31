using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeltaTor.Core.Util;

namespace DeltaTor.Core;

/// <summary>One exit relay from the shared fast-exits list.</summary>
public sealed record FastExitRelay(
    string Fingerprint,
    string Nickname,
    string Country,
    long ObservedBandwidth,
    double Score,
    int Rank);

/// <summary>
/// Shared fast-exit list published by Tor-Bridges-Collector.
///
/// The list is downloaded from the repository's exits/fast-exits.json, checked
/// against its schema / fingerprint rules / optional SHA-256 file, and cached
/// in the app's state root. When the user enables the feature the cached
/// fingerprints are pushed to Tor as ExitNodes (with StrictNodes 0 so Tor can
/// still fall back if every listed relay disappears). A missing, stale, or
/// invalid list never fails a connect: the runner simply leaves the normal
/// exit selection in place.
/// </summary>
public static class FastExits
{
    private const string TAG = "FastExits";
    public const string JsonUrl =
        "https://raw.githubusercontent.com/the-Delta-Kronecker/Tor-Bridges-Collector/refs/heads/main/exits/fast-exits.json";
    public const string Sha256Url = JsonUrl + ".sha256";

    private const string KeyEnabled = "fast_exits_enabled";
    private const string KeyLastRefresh = "fast_exits_last_refresh_ms";

    public const int MinExits = 20;
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(6);
    private static readonly Regex FingerprintRe = new("^[0-9A-F]{40}$", RegexOptions.Compiled);

    private static readonly object Lock = new();
    private static IReadOnlyList<FastExitRelay> _relays = Array.Empty<FastExitRelay>();
    private static string _generatedAt = "";
    private static DateTimeOffset? _generatedAtUtc;
    private static int _refreshing;
    private static volatile string? _lastError;

    private static readonly HttpClient Http = CreateClient();

    /// <summary>Whether the shared fast-exit list should steer exit selection.</summary>
    public static bool Enabled
    {
        get => string.Equals(Config.GetRaw(KeyEnabled), "true", StringComparison.Ordinal);
        set
        {
            Config.SetRaw(KeyEnabled, value ? "true" : "false");
            AppLog.I(TAG, $"Fast exits {(value ? "enabled" : "disabled")}");
        }
    }

    public static IReadOnlyList<FastExitRelay> Relays
    {
        get
        {
            lock (Lock) return _relays.ToArray();
        }
    }

    public static int Count => Relays.Count;

    public static string GeneratedAt
    {
        get
        {
            lock (Lock) return _generatedAt;
        }
    }

    private static DateTimeOffset? GeneratedAtUtc
    {
        get
        {
            lock (Lock) return _generatedAtUtc;
        }
    }

    public static bool IsRefreshing => Volatile.Read(ref _refreshing) != 0;

    public static string? LastError => _lastError;

    public static bool IsStale
    {
        get
        {
            var at = GeneratedAtUtc;
            return at == null || DateTimeOffset.UtcNow - at.Value > MaxAge;
        }
    }

    /// <summary>True when the option is on and the cached list is usable.</summary>
    public static bool IsUsable => Enabled && Count >= MinExits && !IsStale;

    /// <summary>Fingerprints for ConfluxExitFile, or empty when normal exit selection applies.</summary>
    public static IReadOnlyList<string> ActiveFingerprints =>
        IsUsable
            ? Relays.Select(r => r.Fingerprint).ToList()
            : Array.Empty<string>();

    /// <summary>Why the fast list is not steering right now (for logs/UI).</summary>
    public static string? FallbackReason
    {
        get
        {
            if (!Enabled) return "disabled";
            if (Count < MinExits) return "no valid list cached";
            if (IsStale) return "cached list is older than 24h";
            return null;
        }
    }

    public static string Summary
    {
        get
        {
            var count = Count;
            if (count == 0) return "No list cached";
            var when = GeneratedAt.Length > 0 ? GeneratedAt : "unknown time";
            return IsStale
                ? $"{count} relays - stale ({when})"
                : $"{count} relays - {when}";
        }
    }

    public static string CacheFile => Path.Combine(AppPaths.Root, "fast-exits.json");

    /// <summary>Fingerprint file handed to Tor via ConfluxExitFile.</summary>
    public static string ExitFile => Path.Combine(AppPaths.Root, "fast-exits.txt");

    /// <summary>
    /// Write the active fingerprints to <see cref="ExitFile"/> for Tor's
    /// ConfluxExitFile option. Returns the file path, or null when fast exits
    /// are disabled/stale/invalid (in which case Tor keeps normal exits).
    /// </summary>
    public static string? EnsureExitFile()
    {
        var fps = ActiveFingerprints;
        if (fps.Count == 0) return null;
        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            var tmp = ExitFile + "." + Environment.ProcessId + "." +
                      Environment.CurrentManagedThreadId + ".tmp";
            File.WriteAllText(tmp, string.Join("\n", fps) + "\n");
            try
            {
                File.Move(tmp, ExitFile, true);
            }
            catch
            {
                // Parallel runners can race to replace the same file; if
                // another one landed the identical list, use it.
                try { File.Delete(tmp); } catch { /* best effort */ }
                if (!File.Exists(ExitFile)) throw;
            }
            return ExitFile;
        }
        catch (Exception e)
        {
            AppLog.W(TAG, $"Could not write {ExitFile}: {e.Message}");
            return null;
        }
    }

    private static long LastRefreshMillis
    {
        get
        {
            var raw = Config.GetRaw(KeyLastRefresh);
            return long.TryParse(raw, out var v) ? v : 0L;
        }
        set => Config.SetRaw(KeyLastRefresh, value.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Load the cached list and refresh it in the background when needed.</summary>
    public static void Init()
    {
        LoadCache();
        if (ShouldAutoRefresh())
        {
            AppLog.I(TAG, "Fast exit list is missing or stale; auto-refreshing");
            Refresh();
        }
    }

    private static bool ShouldAutoRefresh()
    {
        var count = Count;
        var at = GeneratedAtUtc;
        if (count < MinExits || at == null) return true;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (now - at.Value.ToUnixTimeMilliseconds() >= RefreshInterval.TotalMilliseconds) return true;
        var last = LastRefreshMillis;
        return last == 0L || now - last >= RefreshInterval.TotalMilliseconds;
    }

    /// <summary>Start a background refresh; no-op when one is already running.</summary>
    public static void Refresh()
    {
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0) return;
        Task.Run(async () =>
        {
            try
            {
                await RefreshCoreAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _lastError = e.Message;
                AppLog.E(TAG, "Fast exit refresh failed", e);
            }
            finally
            {
                Interlocked.Exchange(ref _refreshing, 0);
            }
        });
    }

    /// <summary>One refresh attempt, used by tests and callers that want the result.</summary>
    public static async Task<bool> RefreshAsync()
    {
        if (Interlocked.CompareExchange(ref _refreshing, 1, 0) != 0) return false;
        try
        {
            return await RefreshCoreAsync().ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _lastError = e.Message;
            AppLog.E(TAG, "Fast exit refresh failed", e);
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _refreshing, 0);
        }
    }

    private static async Task<bool> RefreshCoreAsync()
    {
        _lastError = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        var jsonBytes = await DownloadWithRetryAsync(JsonUrl, cts.Token).ConfigureAwait(false);
        if (jsonBytes == null)
        {
            _lastError = "download failed";
            AppLog.W(TAG, "Fast exit list download failed; keeping the cached list");
            return false;
        }

        // The checksum file is optional, but when it is available it must match.
        var shaBytes = await DownloadOnceAsync(Sha256Url, cts.Token).ConfigureAwait(false);
        if (shaBytes is { Length: > 0 })
        {
            var shaText = Encoding.UTF8.GetString(shaBytes);
            var match = Regex.Match(shaText, @"\b[0-9a-fA-F]{64}\b");
            if (!match.Success)
            {
                _lastError = "invalid sha256 file";
                AppLog.W(TAG, "Fast exit checksum file has no valid SHA-256 digest; rejecting download");
                return false;
            }
            var actual = Convert.ToHexString(SHA256.HashData(jsonBytes)).ToLowerInvariant();
            if (!actual.Equals(match.Value.ToLowerInvariant(), StringComparison.Ordinal))
            {
                _lastError = "sha256 mismatch";
                AppLog.W(TAG, "Fast exit checksum mismatch; rejecting download");
                return false;
            }
        }
        else
        {
            AppLog.W(TAG, "Fast exit checksum file unavailable; accepting validated JSON");
        }

        if (!TryParse(jsonBytes, out var relays, out var generatedAt, out var generatedAtUtc, out var parseError))
        {
            _lastError = parseError;
            AppLog.W(TAG, $"Fast exit list rejected: {parseError}");
            return false;
        }

        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            var tmp = CacheFile + ".tmp";
            File.WriteAllBytes(tmp, jsonBytes);
            File.Move(tmp, CacheFile, true);
        }
        catch (Exception e)
        {
            AppLog.W(TAG, $"Could not cache fast exit list: {e.Message}");
        }

        lock (Lock)
        {
            _relays = relays;
            _generatedAt = generatedAt;
            _generatedAtUtc = generatedAtUtc;
        }
        LastRefreshMillis = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _lastError = null;
        AppLog.I(TAG, $"Fast exits refreshed: {relays.Count} relays, generated_at {generatedAt}");
        return true;
    }

    private static void LoadCache()
    {
        try
        {
            if (!File.Exists(CacheFile))
            {
                AppLog.I(TAG, "No cached fast exit list yet");
                return;
            }
            var bytes = File.ReadAllBytes(CacheFile);
            if (!TryParse(bytes, out var relays, out var generatedAt, out var generatedAtUtc, out var error))
            {
                AppLog.W(TAG, $"Cached fast exit list is invalid: {error}");
                return;
            }
            lock (Lock)
            {
                _relays = relays;
                _generatedAt = generatedAt;
                _generatedAtUtc = generatedAtUtc;
            }
            AppLog.I(TAG, $"Loaded cached fast exits: {relays.Count} relays, generated_at {generatedAt}");
        }
        catch (Exception e)
        {
            AppLog.W(TAG, $"Could not read cached fast exit list: {e.Message}");
        }
    }

    private static bool TryParse(
        byte[] bytes,
        out List<FastExitRelay> relays,
        out string generatedAt,
        out DateTimeOffset generatedAtUtc,
        out string error)
    {
        relays = new List<FastExitRelay>();
        generatedAt = "";
        generatedAtUtc = default;
        error = "";
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "root is not an object";
                return false;
            }
            if (!root.TryGetProperty("schema_version", out var schema) ||
                schema.ValueKind != JsonValueKind.Number || schema.GetInt32() != 1)
            {
                error = "unexpected schema_version";
                return false;
            }
            if (!root.TryGetProperty("exits", out var exitsEl) ||
                exitsEl.ValueKind != JsonValueKind.Array)
            {
                error = "missing exits array";
                return false;
            }
            if (!root.TryGetProperty("count", out var countEl) ||
                countEl.ValueKind != JsonValueKind.Number)
            {
                error = "missing count";
                return false;
            }
            var declared = countEl.GetInt32();
            if (declared != exitsEl.GetArrayLength())
            {
                error = "count does not match exits length";
                return false;
            }
            if (declared < MinExits)
            {
                error = $"only {declared} exits (minimum {MinExits})";
                return false;
            }
            if (!root.TryGetProperty("generated_at", out var gaEl) ||
                gaEl.ValueKind != JsonValueKind.String)
            {
                error = "missing generated_at";
                return false;
            }
            generatedAt = gaEl.GetString() ?? "";
            if (!DateTimeOffset.TryParse(
                    generatedAt,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out generatedAtUtc))
            {
                error = "invalid generated_at";
                return false;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in exitsEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    error = "exit entry is not an object";
                    return false;
                }
                var fp = item.TryGetProperty("fingerprint", out var fpEl) &&
                         fpEl.ValueKind == JsonValueKind.String
                    ? (fpEl.GetString() ?? "").Trim()
                    : "";
                if (!FingerprintRe.IsMatch(fp))
                {
                    error = $"invalid fingerprint: {fp}";
                    return false;
                }
                if (!seen.Add(fp))
                {
                    error = $"duplicate fingerprint: {fp}";
                    return false;
                }
                relays.Add(new FastExitRelay(
                    fp,
                    GetString(item, "nickname"),
                    GetString(item, "country").ToUpperInvariant(),
                    GetLong(item, "observed_bandwidth"),
                    GetDouble(item, "score"),
                    (int)GetLong(item, "rank")));
            }
            return true;
        }
        catch (Exception e)
        {
            error = e.Message;
            return false;
        }
    }

    private static string GetString(JsonElement item, string name) =>
        item.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() ?? ""
            : "";

    private static long GetLong(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Number) return 0;
        if (el.TryGetInt64(out var v)) return v;
        return el.TryGetDouble(out var d) ? (long)d : 0;
    }

    private static double GetDouble(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Number) return 0;
        return el.TryGetDouble(out var d) ? d : 0;
    }

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("DeltaTor/1.0");
        return c;
    }

    private static async Task<byte[]?> DownloadWithRetryAsync(string url, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var bytes = await DownloadOnceAsync(url, ct).ConfigureAwait(false);
            if (bytes is { Length: > 0 }) return bytes;
            if (attempt < 2)
            {
                try { await Task.Delay(1500, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
        return null;
    }

    private static async Task<byte[]?> DownloadOnceAsync(string url, CancellationToken ct)
    {
        try
        {
            AppLog.I(TAG, $"Downloading {url}");
            using var resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
            if (resp.StatusCode != System.Net.HttpStatusCode.OK)
            {
                AppLog.W(TAG, $"HTTP {(int)resp.StatusCode} for {url}");
                return null;
            }
            return await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            AppLog.W(TAG, $"Download failed for {url}: {e.Message}");
            return null;
        }
    }
}
