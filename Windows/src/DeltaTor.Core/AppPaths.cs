namespace DeltaTor.Core;

/// <summary>
/// Where the app keeps its files.
///
/// Two roots, because the app ships in two shapes:
/// <list type="bullet">
/// <item><see cref="Assets"/> is the shipped-files root — the <c>data</c> folder
/// next to DeltaTor.exe. Read-only in an installed copy (it sits in Program
/// Files), and it is where the app finds its assemblies, the Tor bundle, the
/// bundled bridge lists and the shipped torrc default.</item>
/// <item><see cref="Root"/> is the state root — everything the app writes:
/// prefs.json, torrc.template, the bridge caches, the memory pool, the route
/// snapshot, the recorded logs and the per-runner tor data.</item>
/// </list>
///
/// For an unpacked portable copy the two are the same folder: a portable app
/// writes nothing outside itself, this being the Windows counterpart of
/// Android's app-private filesDir. For a copy that <c>setup.exe</c> installed
/// (the <c>install.ini</c> record in %LOCALAPPDATA% proves it, see
/// <see cref="InstallRecord"/>), state moves to %LOCALAPPDATA%\DeltaTor, so the
/// program folder stays a pure payload and uninstalling does not take the
/// user's settings with it.
///
/// <see cref="MigratePortableLayout"/> moves the state an older build kept next
/// to the exe into <see cref="Root"/>, and <see cref="MigrateLegacy"/> copies
/// the pre-portable locations (%APPDATA%\DeltaTor, %LOCALAPPDATA%\DeltaTor) in
/// on first launch, so an install that used either older layout keeps its
/// settings and caches.
/// </summary>
public static class AppPaths
{
    /// <summary>
    /// The shipped-files root: the <c>data</c> folder next to the exe. Set
    /// through APP_CONTEXT_BASE_DIRECTORY at startup, so this is just a read of
    /// it. Assets are never written at runtime; everything writable goes to
    /// <see cref="Root"/>.
    /// </summary>
    public static readonly string Assets = AppContext.BaseDirectory;

    /// <summary>
    /// State root: <see cref="Assets"/> for a portable copy, or
    /// %LOCALAPPDATA%\DeltaTor when setup.exe installed this one.
    /// </summary>
    public static readonly string Root = ResolveStateRoot();

    /// <summary>
    /// Pick the state root: the installed location when <c>install.ini</c>
    /// describes <em>this</em> program folder, otherwise the portable one.
    /// Best-effort — any failure leaves the portable layout, which always works.
    /// </summary>
    private static string ResolveStateRoot()
    {
        try
        {
            // The exe sits at the install root and the app's files in data/, so
            // the program folder is the parent of the shipped-files root.
            var programDir = Path.GetDirectoryName(
                Path.TrimEndingDirectorySeparator(Assets));
            if (string.IsNullOrEmpty(programDir)) return Assets;
            if (!InstallRecord.Matches(programDir)) return Assets;
            Directory.CreateDirectory(InstallRecord.Directory);
            return InstallRecord.Directory;
        }
        catch
        {
            return Assets;
        }
    }

    /// <summary>Cached bridge list files (Android: filesDir/bridges).</summary>
    public static readonly string BridgesDir = Path.Combine(Root, "bridges");

    /// <summary>BridgeMemory pool file (Android: prefs file "deltator_bridge_memory").</summary>
    public static readonly string MemoryFile = Path.Combine(Root, "bridge-memory.json");

    /// <summary>InstallCounter one-shot state (Android: prefs file "deltator_install").</summary>
    public static readonly string InstallStateFile = Path.Combine(Root, "install-state.json");

    /// <summary>Bridge export and error-report zips (Android: cacheDir/exports).</summary>
    public static readonly string ExportDir = Path.Combine(Root, "cache", "exports");

    /// <summary>
    /// A crash report written before the process died and turned into a
    /// "send the log" prompt on the next launch (Android: filesDir/crash-pending.txt).
    /// </summary>
    public static readonly string PendingCrashFile = Path.Combine(Root, "crash-pending.txt");

    /// <summary>
    /// Recorded connection logs, one subfolder per transport category and one
    /// file per day inside each. Written only while recording is on.
    /// </summary>
    public static readonly string LogsDir = Path.Combine(Root, "logs");

    /// <summary>Per-Tor-instance data directories (stage 2, TorRunner).</summary>
    public static string TorDataDir(string runnerName)
    {
        var dir = Path.Combine(Root, "tor", runnerName);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>
    /// One-time copy of the state an older build kept next to the exe into
    /// <see cref="Root"/>. Between that layout and the pre-portable AppData
    /// one, this is the third place the app has stored itself; a plain
    /// upgrade must not look like a fresh install.
    ///
    /// Only missing files are copied and directories merge file-by-file, so a
    /// fresh install (whose data/ already holds the shipped defaults) is left
    /// untouched. Runs before <see cref="MigrateLegacy"/> so the AppData copy
    /// cannot shadow the newer state that was actually next to the exe.
    /// </summary>
    public static void MigratePortableLayout()
    {
        try
        {
            // An installed copy has no older portable layout to migrate: setup.exe
            // laid down a fresh tree, and its data/ folder holds the *shipped*
            // files (bundled bridge lists, geoip) rather than someone's state.
            // Copying those into the state root would present bundled bridges as
            // a downloaded cache, so migration only applies while the two roots
            // are the same folder.
            if (!SamePath(Assets, Root)) return;

            // The exe sits at the root and the entry assembly next to it; using
            // its location (not ProcessPath) also covers `dotnet DeltaTor.dll`.
            var entry = System.Reflection.Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrEmpty(entry)) return;
            var oldRoot = Path.GetDirectoryName(entry);
            if (string.IsNullOrEmpty(oldRoot)) return;
            if (string.Equals(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(oldRoot)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(Root)),
                    StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            foreach (var name in LegacyRootFiles)
                CopyFileIfMissing(Path.Combine(oldRoot, name), Path.Combine(Root, name));
            foreach (var name in LegacyRootDirs)
            {
                var from = Path.Combine(oldRoot, name);
                if (Directory.Exists(from)) MergeDirectory(from, Path.Combine(Root, name));
            }
        }
        catch
        {
            // Migration is best-effort; the app must start either way.
        }
    }

    /// <summary>State files an older build wrote directly next to the exe.</summary>
    private static readonly string[] LegacyRootFiles =
    {
        "prefs.json",
        "bridge-memory.json",
        "install-state.json",
        "crash-pending.txt",
        "proxy_chain.json",
        "torrc.template",
        "tor_last.torrc",
        "tunlog.txt"
    };

    /// <summary>State folders an older build kept next to the exe.</summary>
    private static readonly string[] LegacyRootDirs = { "bridges", "logs", "cache", "tor" };

    /// <summary>
    /// One-time copy from the pre-portable locations into the state root.
    /// Every item is copied only while its portable counterpart is missing,
    /// and directories merge file-by-file, so nothing already written is
    /// overwritten. Best-effort: a failed copy means a fresh start, never a
    /// failed launch.
    ///
    /// Skipped when <see cref="Root"/> is not %LOCALAPPDATA%\DeltaTor: an
    /// installed copy already draws from that very folder, and merging a
    /// directory into itself would only walk it for nothing.
    /// </summary>
    public static void MigrateLegacy()
    {
        try
        {
            var local = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeltaTor");
            if (SamePath(local, Root)) return;

            var roaming = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DeltaTor");
            CopyFileIfMissing(
                Path.Combine(roaming, "prefs.json"),
                Path.Combine(Root, "prefs.json"));

            if (!Directory.Exists(local)) return;
            foreach (var entry in Directory.EnumerateFileSystemEntries(local))
            {
                var target = Path.Combine(Root, Path.GetFileName(entry));
                if (File.Exists(entry)) CopyFileIfMissing(entry, target);
                else if (Directory.Exists(entry)) MergeDirectory(entry, target);
            }
        }
        catch
        {
            // Migration is best-effort; the app must start either way.
        }
    }

    /// <summary>Case-insensitive full-path comparison; false when either is unusable.</summary>
    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static void CopyFileIfMissing(string from, string to)
    {
        if (!File.Exists(from) || File.Exists(to)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Copy(from, to);
    }

    private static void MergeDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
        {
            var target = Path.Combine(to, Path.GetFileName(file));
            if (!File.Exists(target)) File.Copy(file, target);
        }
        foreach (var dir in Directory.EnumerateDirectories(from))
            MergeDirectory(dir, Path.Combine(to, Path.GetFileName(dir)));
    }
}
