namespace DeltaTor.Core;

/// <summary>
/// The record <c>setup.exe</c> writes when the app is installed:
/// <c>%LOCALAPPDATA%\DeltaTor\install.ini</c>. Its <em>presence</em> is what
/// tells the app it is an installed copy rather than an unpacked portable one,
/// and that is what decides where state is kept (see <see cref="AppPaths"/>).
///
/// The recorded <c>InstallDir</c> is the installed program folder. The installer
/// also reads this file back for an upgrade, so the user does not have to pick
/// the folder again, and the uninstaller deletes it.
///
/// The format is a plain INI with one section, <c>[DeltaTor]</c>: nothing here
/// needs a parser, and a user can read it in Notepad.
/// </summary>
public static class InstallRecord
{
    private const string Section = "DeltaTor";
    private const string FileName = "install.ini";

    /// <summary><c>%LOCALAPPDATA%\DeltaTor</c> — also the installed copy's state root.</summary>
    public static string Directory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeltaTor");

    public static string FilePath => Path.Combine(Directory, FileName);

    /// <summary>True when setup.exe installed this copy (false for an unpacked portable build).</summary>
    public static bool Exists
    {
        get
        {
            try { return File.Exists(FilePath); }
            catch { return false; }
        }
    }

    /// <summary>A recorded value, or null when the file, the section or the key is absent.</summary>
    public static string? Read(string key)
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            var inSection = false;
            foreach (var raw in File.ReadAllLines(FilePath))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#')) continue;
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    inSection = string.Equals(
                        line[1..^1].Trim(), Section, StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (!inSection) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                if (!string.Equals(line[..eq].Trim(), key, StringComparison.OrdinalIgnoreCase)) continue;
                return line[(eq + 1)..].Trim();
            }
        }
        catch
        {
            // A half-written record must never stop the app from starting.
        }
        return null;
    }

    /// <summary>The installed program folder, or null when not installed or not recorded.</summary>
    public static string? InstallDir
    {
        get
        {
            var dir = Read("InstallDir");
            return string.IsNullOrWhiteSpace(dir) ? null : dir.Trim();
        }
    }

    /// <summary>
    /// Whether this running copy is the one the record describes. A record left
    /// by an installed copy must not capture an unpacked portable build of the
    /// same version that the user runs side by side, so the running program
    /// folder has to be inside the recorded one.
    /// </summary>
    /// <param name="programDir">
    /// The folder the exe runs from (its parent: the app keeps the runtime at the
    /// install root and everything else in <c>data</c>).
    /// </param>
    public static bool Matches(string? programDir)
    {
        if (string.IsNullOrEmpty(programDir)) return false;
        var recorded = InstallDir;
        if (string.IsNullOrEmpty(recorded)) return false;
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(recorded));
            var here = Path.TrimEndingDirectorySeparator(Path.GetFullPath(programDir));
            if (string.Equals(root, here, StringComparison.OrdinalIgnoreCase)) return true;
            return here.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}