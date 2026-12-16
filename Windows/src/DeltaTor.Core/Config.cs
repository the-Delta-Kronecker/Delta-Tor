using System.Text.Json;
using DeltaTor.Core.Util;

namespace DeltaTor.Core;

/// <summary>
/// Persistent user configuration, backed by a JSON key/value file
/// next to the exe (prefs.json in the portable app folder, see
/// <see cref="AppPaths"/>) — the Windows counterpart of Android
/// SharedPreferences ("deltator"). Keys and defaults are identical; values are
/// written immediately on every setter, same as SharedPreferences.apply().
///
/// The Android split_tunnel_* keys are intentionally absent: per-app routing
/// (WFP) was cut from the Windows v1 (see PLAN.md, decision 1).
/// </summary>
public static class Config
{
    public const int DefaultProxyPort = 9050;

    /// <summary>
    /// Which transport a fresh install connects with: Combined-Bridge is every
    /// cached list in one runner (vanilla + obfs4 + webtunnel at the same time).
    /// Not auto (snowflake usually contributes nothing at start), not a single
    /// list (betting the first connect on one transport).
    /// </summary>
    public const string DefaultTransportMode = "combined";

    /// <summary>
    /// Which transports take part in auto mode, and in which order. The memory
    /// runner is not listed: it only ever joins auto, and only when it has bridges
    /// that provably worked.
    /// </summary>
    public static readonly IReadOnlyList<string> AutoTransportChoices =
        new[] { "vanilla", "obfs4", "webtunnel", "snowflake" };

    /// <summary>
    /// The default auto order for a fresh install: webtunnel, obfs4, snowflake.
    ///
    /// Ordered by what actually gets through on the censored networks this app is
    /// for -- webtunnel first because it looks like ordinary HTTPS, obfs4 next
    /// because it is the most widely deployed, snowflake last because it is the
    /// slowest and least reliable. Vanilla is left out: a plain bridge is the
    /// easiest thing on the list to block, so paying ten seconds of stagger for it
    /// ahead of a working option is a bad trade.
    ///
    /// Only the default: an install whose stored order already names its transports
    /// keeps that order.
    /// </summary>
    public static readonly IReadOnlyList<string> AutoTransportDefaults =
        new[] { "webtunnel", "obfs4", "snowflake" };

    private static readonly object Lock = new();
    private static Dictionary<string, string> _prefs = new(StringComparer.Ordinal);

    private static string FilePath => Path.Combine(AppPaths.Root, "prefs.json");

    /// <summary>Load the preference file (creates it on first run) and sync AppLog.</summary>
    public static void Init()
    {
        lock (Lock)
        {
            _prefs = LoadFile();
        }
        AppLog.Enabled = LoggingEnabled;
    }

    private static Dictionary<string, string> LoadFile()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var json = File.ReadAllText(FilePath);
                var data = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
                if (data != null) return data;
            }
        }
        catch
        {
            // A corrupt prefs file must not brick the app; start from defaults.
        }
        return new Dictionary<string, string>(StringComparer.Ordinal);
    }

    private static void SaveLocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_prefs, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch
        {
            // Losing a preference write is not worth crashing over.
        }
    }

    private static string GetString(string key, string def)
    {
        lock (Lock) return _prefs.TryGetValue(key, out var v) ? v : def;
    }

    private static void SetString(string key, string value)
    {
        lock (Lock)
        {
            _prefs[key] = value;
            SaveLocked();
        }
    }

    private static bool GetBool(string key, bool def) =>
        GetString(key, def ? "true" : "false") == "true";

    private static void SetBool(string key, bool value) => SetString(key, value ? "true" : "false");

    private static int GetInt(string key, int def) =>
        int.TryParse(GetString(key, def.ToString()), out var v) ? v : def;

    private static void SetInt(string key, int value) => SetString(key, value.ToString());

    // --- raw access for other pref-backed modules (TorrcSettings, ...) --------

    /// <summary>Read a raw string pref (null when unset), same file as everything else.</summary>
    internal static string? GetRaw(string key)
    {
        lock (Lock) return _prefs.TryGetValue(key, out var v) ? v : null;
    }

    internal static void SetRaw(string key, string value)
    {
        lock (Lock)
        {
            _prefs[key] = value;
            SaveLocked();
        }
    }

    internal static void RemoveRaw(string key)
    {
        lock (Lock)
        {
            _prefs.Remove(key);
            SaveLocked();
        }
    }

    public static int ProxyPort
    {
        get => GetInt("proxy_port", DefaultProxyPort);
        set => SetInt("proxy_port", Math.Clamp(value, 1024, 65535));
    }

    public static bool DebugMode
    {
        get => GetBool("debug_mode", false);
        set => SetBool("debug_mode", value);
    }

    /// <summary>
    /// Whether the connection log is recorded. Off by default: writing every
    /// Tor line of every connect attempt across three Tor cores is the most
    /// expensive thing the user never asked for. When on, lines go to the
    /// category folders under <see cref="AppPaths.LogsDir"/>. Bootstrap
    /// percentage and failures still show without it — Tor's output is read
    /// either way.
    /// </summary>
    public static bool LoggingEnabled
    {
        get => GetBool("logging_enabled", false);
        set
        {
            SetBool("logging_enabled", value);
            AppLog.Enabled = value;
        }
    }

    public static string TransportMode
    {
        // "auto","vanilla","obfs4","webtunnel","snowflake","direct","custom"
        get => GetString("transport_mode", DefaultTransportMode);
        set => SetString("transport_mode", value);
    }

    /// <summary>
    /// Whether the one-time "your first connect is the slow one" explainer has
    /// been shown. Persisted so it cannot come back on the next launch.
    /// </summary>
    public static bool FirstRunNoticeShown
    {
        get => GetBool("first_run_notice_v1", false);
        set => SetBool("first_run_notice_v1", value);
    }

    /// <summary>
    /// Whether the one-time "DeltaTor now connects as a full Tun tunnel" tip
    /// has been shown. Its own key, so installs that have already seen the
    /// older system-proxy notice still get this one once — the default mode
    /// changed, so the tip has to be said again.
    /// </summary>
    public static bool TunNoticeShown
    {
        get => GetBool("tun_notice_v1", false);
        set => SetBool("tun_notice_v1", value);
    }

    /// <summary>
    /// Whether the one-time "pin DeltaTor to the taskbar?" offer has been made.
    /// Persisted so a decline is final: Windows will not let the app pin itself
    /// without consent, and asking again after a "no" would only nag.
    /// </summary>
    public static bool PinOfferShown
    {
        get => GetBool("pin_offer_v1", false);
        set => SetBool("pin_offer_v1", value);
    }

    /// <summary>
    /// Whether the first-run decision about the network check has been frozen.
    /// Written once, at launch, before the first-run notice can set the flag the
    /// decision reads — an install being updated must not look like a fresh one.
    /// </summary>
    public static bool WarmupDecided
    {
        get => GetBool("warmup_decided_v1", false);
        set => SetBool("warmup_decided_v1", value);
    }

    /// <summary>
    /// How many network-check rounds this install has finished. The count rather
    /// than a done flag, so a check interrupted by the app being closed resumes
    /// where it stopped instead of starting over or giving up.
    /// </summary>
    public static int WarmupRoundsDone
    {
        get => GetInt("warmup_rounds_v1", 0);
        set => SetInt("warmup_rounds_v1", value);
    }

    /// <summary>The three languages the notices are written in.</summary>
    public const string LanguageEnglish = "en";
    public const string LanguageRussian = "ru";
    public const string LanguagePersian = "fa";

    /// <summary>
    /// The language the user picked from the startup picker, or null until
    /// they pick one. Null is the trigger for the picker, not a default: a
    /// fresh install and an update of an install that predates this key both
    /// arrive here unset and have to choose before either notice is shown.
    /// Anything unrecognised reads back as null, so a hand-edited file cannot
    /// leave the notices with no language to render in.
    /// </summary>
    public static string? Language
    {
        get
        {
            var v = GetString("language", "");
            return v == LanguageEnglish || v == LanguageRussian || v == LanguagePersian
                ? v
                : null;
        }
        set => SetString("language", value ?? "");
    }

    public static bool LanguageChosen => Language is not null;

    /// <summary>
    /// Run Tor as a plain local SOCKS5 proxy and never bring up the tunnel.
    /// The engine side is identical either way: Tor bootstraps through the same
    /// transports and listens on <see cref="ProxyPort"/>; nothing is captured.
    /// Also never touches the machine proxy — the button is "No VPN and
    /// System Proxy" in the UI, both halves off.
    /// </summary>
    public static bool ProxyOnlyMode
    {
        get => GetBool("proxy_only_mode", false);
        set => SetBool("proxy_only_mode", value);
    }

    public const string ModeTun = "tun";
    public const string ModeSystemProxy = "system_proxy";

    /// <summary>
    /// How a connect hands Tor to the machine: "tun" routes everything through
    /// the Se7enTun adapter; "system_proxy" runs Tor as a local SOCKS and points
    /// WinINET at it once bootstrap reaches 100%. The choice takes effect on the
    /// next connect. Tun is the default: a full tunnel that captures every
    /// app, which is what a VPN client is expected to do. System Proxy is the
    /// lighter opt-in for a user who only needs their browser and similar
    /// apps routed.
    /// </summary>
    public static string ConnectionMode
    {
        get
        {
            var v = GetString("connection_mode", ModeTun);
            return v == ModeSystemProxy ? ModeSystemProxy : ModeTun;
        }
        set => SetString("connection_mode", value);
    }

    /// <summary>True while the current mode is the system-proxy one.</summary>
    public static bool SystemProxyMode => ConnectionMode == ModeSystemProxy;

    /// <summary>
    /// Whether the machine's resolvers are pointed at Tor while connected.
    ///
    /// Off by default. This is the one part of a connect that changes every
    /// adapter's DNS rather than a single per-user setting, so it is the thing
    /// most likely to outlive the app after a crash and the thing most likely to
    /// break name resolution for someone who never wanted it routed: with it on,
    /// every lookup on the machine goes through the tunnel, and with it off the
    /// machine keeps resolving through whatever the network gave it.
    ///
    /// The relay itself is unaffected — Tor still resolves for the tunnel's own
    /// traffic; this only decides whether the operating system is pointed at it.
    /// </summary>
    public static bool DnsThroughTor
    {
        get => GetBool("dns_through_tor", false);
        set => SetBool("dns_through_tor", value);
    }

    /// <summary>
    /// Whether a connect also races the bridges this app has already proven.
    /// A toggle about the runners, not the learning: bridges that bootstrapped
    /// are recorded either way; off just stops the memory runner from joining.
    /// On by default, because that is what made later connects faster.
    /// </summary>
    public static bool RunMemory
    {
        get => GetBool("run_memory", true);
        set => SetBool("run_memory", value);
    }

    /// <summary>
    /// Whether the app may change the plan by itself when a connect stops
    /// moving: a connect with no progress for a minute is assumed blocked, the
    /// runners stop, the mode switches to auto and the connect starts again.
    /// Off by default (rewriting a mode the user chose is a big thing to do).
    /// </summary>
    public static bool AutoRecovery
    {
        get => GetBool("auto_recovery", false);
        set => SetBool("auto_recovery", value);
    }

    public static string CustomBridges
    {
        get => GetString("custom_bridges", "");
        set => SetString("custom_bridges", value);
    }

    /// <summary>
    /// The auto transports in the user's chosen order.
    ///
    /// A list, not a set: position is the stagger order now, so index 0 is the
    /// transport that starts at once and the rest follow ten seconds apart. Unknown
    /// names are dropped and duplicates collapse to their first position, so a
    /// hand-edited value cannot start the same transport twice. An empty or fully
    /// invalid value falls back to the default order, so auto never has nothing to
    /// race.
    /// </summary>
    public static IReadOnlyList<string> AutoTransportOrder
    {
        get
        {
            var raw = GetString("auto_transports", "");
            if (raw.Length == 0) return AutoTransportDefaults;
            var stored = raw.Split(',')
                .Select(s => s.Trim())
                .Where(s => AutoTransportChoices.Contains(s))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            return stored.Count == 0 ? AutoTransportDefaults : stored;
        }
        set
        {
            var clean = value.Where(AutoTransportChoices.Contains)
                .Distinct(StringComparer.Ordinal);
            SetString("auto_transports", string.Join(",", clean));
        }
    }

    /// <summary>
    /// The same transports as a set, for code that only asks "is this included".
    /// A set carries no order, so the setter keeps the current order for the
    /// transports still ticked and appends any that were just added.
    /// </summary>
    public static IReadOnlySet<string> AutoTransports
    {
        get => AutoTransportOrder.ToHashSet(StringComparer.Ordinal);
        set
        {
            var kept = AutoTransportOrder.Where(value.Contains).ToList();
            var added = AutoTransportChoices.Where(t => value.Contains(t) && !kept.Contains(t));
            AutoTransportOrder = kept.Concat(added).ToList();
        }
    }

    // --- Proxy chain: Tor → SOCKS → SSTP → VPN Gate ---------------------------

    /// <summary>
    /// The port an SSTP server line opens on when the host list carries none of
    /// its own. VPN Gate's default is 443, and the list honours that: a line
    /// may still override it with an explicit <c>host:port</c>.
    /// </summary>
    public const int DefaultSstpPort = 443;

    public static int SstpPort
    {
        get => GetInt("sstp_default_port", DefaultSstpPort);
        set => SetInt("sstp_default_port", Math.Clamp(value, 1, 65535));
    }

    /// <summary>
    /// Whether the chain checks the server's certificate against the system
    /// trust store. Off by default: VPN Gate hands out self-signed
    /// certificates, so verification on would refuse almost every server in
    /// the pool. The tunnel is authenticated by the PPP layer either way.
    /// </summary>
    public static bool ChainVerifyTlsCert
    {
        get => GetBool("chain_verify_tls_cert", false);
        set => SetBool("chain_verify_tls_cert", value);
    }

    /// <summary>What the live chain is measured with once it exists.</summary>
    public static string ChainTestUrl
    {
        get
        {
            var v = GetString("chain_test_url", ProxyChainManager.DefaultTestUrl);
            return v.Length == 0 ? ProxyChainManager.DefaultTestUrl : v;
        }
        set => SetString("chain_test_url",
            value.Length == 0 ? ProxyChainManager.DefaultTestUrl : value);
    }

    /// <summary>
    /// Whether a dying chain is allowed to pick its own next server. Off, and
    /// a failure reports back instead of silently moving the device to
    /// another country.
    /// </summary>
    public static bool ChainAutoFallback
    {
        get => GetBool("chain_auto_fallback", true);
        set => SetBool("chain_auto_fallback", value);
    }
}
