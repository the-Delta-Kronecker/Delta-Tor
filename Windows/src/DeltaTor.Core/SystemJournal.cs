using System.Text.Json;
using DeltaTor.Core.Util;

namespace DeltaTor.Core;

/// <summary>
/// A durable note of the machine changes this app makes, so a run that ends
/// without cleaning up can be repaired on the next launch.
///
/// The problem this exists for: the app points the WinINET proxy and every
/// physical adapter's resolver at its own loopback relay, and undoes that on
/// process exit. On a normal shutdown Windows does not run
/// <c>AppDomain.ProcessExit</c> — it sends WM_QUERYENDSESSION, waits, then ends
/// the process with TerminateProcess, which runs no managed code at all. A power
/// loss, a reset or a Task Manager kill behave the same way. Whatever was
/// applied therefore survives the reboot, and the machine wakes up with its
/// proxy and DNS aimed at a port nothing listens on: no internet, and the user
/// has no idea why.
///
/// So the values that were there <em>before</em> each change are written here
/// first, and removed once they are restored. A journal that is still present at
/// startup means the previous run did not get to clean up.
///
/// Two rules keep this safe to act on:
/// <list type="bullet">
/// <item>Only the values this app set are ever put back. If the live value is
/// something else, the user (or another program) changed it after us, and
/// overwriting that would be the same bug in the other direction.</item>
/// <item>Every failure is silent. A journal that cannot be written or read means
/// no recovery, never a failed launch.</item>
/// </list>
/// </summary>
public static class SystemJournal
{
    private const string Tag = "Recovery";
    private const string FileName = "system-changes.json";

    /// <summary>
    /// What the machine looked like before the app touched it, plus the addresses
    /// it installed so a leftover can be recognised.
    /// </summary>
    public sealed record Snapshot
    {
        /// <summary>WinINET: the proxy state found before this app changed it.</summary>
        public bool ProxyCaptured { get; set; }
        public bool ProxyWasEnabled { get; set; }
        public string ProxyWasServer { get; set; } = "";

        /// <summary>The proxy value this app installed, so a leftover is identifiable.</summary>
        public string ProxyApplied { get; set; } = "";

        /// <summary>
        /// Resolver state per adapter before this app changed it. Keyed by adapter
        /// name; only adapters this app actually touched appear here.
        /// </summary>
        public Dictionary<string, AdapterSnapshot> Dns { get; set; } = new(StringComparer.Ordinal);

        /// <summary>The loopback addresses this app pointed the adapters at.</summary>
        public string DnsAppliedV4 { get; set; } = "";
        public string? DnsAppliedV6 { get; set; }
    }

    /// <summary>One adapter's resolver state as found.</summary>
    public sealed record AdapterSnapshot
    {
        public bool DhcpV4 { get; set; }
        public string[] V4 { get; set; } = Array.Empty<string>();
        public string[] V6 { get; set; } = Array.Empty<string>();
    }

    private static string FilePath => Path.Combine(AppPaths.Root, FileName);
    private static readonly object Gate = new();
    private static Snapshot? _current;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>
    /// Record the machine state to restore later. Called before the first change
    /// of a session, and again as the picture fills in (a second adapter joining
    /// mid-session, for example).
    ///
    /// <paramref name="mutate"/> receives the snapshot to update, so a caller can
    /// add its piece without this class knowing the fields.
    /// </summary>
    public static void Record(Action<Snapshot> mutate)
    {
        lock (Gate)
        {
            try
            {
                _current ??= new Snapshot();
                mutate(_current);

                // Both halves restored means there is nothing left to undo: the
                // file is removed rather than left holding an empty shell, so
                // its mere presence always means "there is something to recover".
                if (!_current.ProxyCaptured && _current.Dns.Count == 0)
                {
                    _current = null;
                    if (File.Exists(FilePath)) File.Delete(FilePath);
                    return;
                }

                Write(_current);
            }
            catch (Exception e)
            {
                AppLog.W(Tag, $"could not write the recovery journal: {e.Message}");
            }
        }
    }

    /// <summary>Drop the journal: everything it described has been restored.</summary>
    public static void Clear()
    {
        lock (Gate)
        {
            _current = null;
            try
            {
                if (File.Exists(FilePath)) File.Delete(FilePath);
            }
            catch (Exception e)
            {
                // A stale journal is only acted on when the live values still
                // match ours, so failing to delete is not dangerous.
                AppLog.W(Tag, $"could not remove the recovery journal: {e.Message}");
            }
        }
    }

    /// <summary>
    /// The journal a previous run left behind, or null when there is none (a
    /// clean run, or none ever) or it cannot be read.
    /// </summary>
    public static Snapshot? Peek()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var text = File.ReadAllText(FilePath);
            if (string.IsNullOrWhiteSpace(text)) return null;
            return JsonSerializer.Deserialize<Snapshot>(text);
        }
        catch (Exception e)
        {
            AppLog.W(Tag, $"could not read the recovery journal: {e.Message}");
            return null;
        }
    }

    /// <summary>The snapshot for the running session, if one has been recorded.</summary>
    public static Snapshot? Current
    {
        get { lock (Gate) return _current; }
    }

    private static void Write(Snapshot snapshot)
    {
        var dir = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(dir);
        // Temp file then rename: a half-written journal read back after a crash
        // would be worse than none, because it could describe a restore that
        // was never really captured.
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, Json));
        File.Move(tmp, FilePath, overwrite: true);
    }
}