using System.Runtime.InteropServices;

namespace DeltaTor.App;

/// <summary>
/// Pinning DeltaTor to the taskbar, the only way Windows still allows it.
///
/// Since Windows 10 1607 the shell refuses pin requests from any process but
/// itself: the old "TaskbarPin" verb reports success, pins nothing and merely
/// launches the target, and dropping a .lnk into the User Pinned folder is
/// ignored (both measured on Windows 11 build 26300). The supported route is
/// <see cref="Windows.UI.Shell.TaskbarManager"/>, and Microsoft is explicit that
/// the app must make the call, never its installer ("Don't use installers to
/// call the API" - learn.microsoft.com/windows/apps/develop/windows-integration/
/// pin-to-taskbar). That is why this lives here and not in setup.exe.
///
/// <see cref="RequestAsync"/> makes Windows show its own confirmation dialog, so
/// the user always consents; the app only offers.
///
/// The identity matters. The gate stays shut unless the process carries an
/// AppUserModelID the shell knows as a Start Menu entry, and for a plain Win32
/// shortcut that entry reports the executable's own path. Adopting the exe path
/// explicitly is what makes <see cref="IsPinningAllowed"/> return true; with any
/// invented id, or with none, Windows denies the request without saying why.
/// </summary>
internal static class TaskbarPin
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    /// <summary>
    /// Adopt the identity the shell already knows this app by. Must run before
    /// any window exists, and is harmless when it fails: the pin offer is simply
    /// skipped later.
    /// </summary>
    public static void AdoptIdentity()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe)) SetCurrentProcessExplicitAppUserModelID(exe);
        }
        catch
        {
            // No identity: IsPinningAllowed stays false and the offer is skipped.
        }
    }

    private static Windows.UI.Shell.TaskbarManager? Manager()
    {
        try
        {
            var m = Windows.UI.Shell.TaskbarManager.GetDefault();
            return m.IsSupported ? m : null;
        }
        catch
        {
            // Absent on pre-Windows-10-1809-style builds and remote sessions.
            return null;
        }
    }

    /// <summary>True when the taskbar exists and policy allows pinning there.</summary>
    public static bool CanOffer()
    {
        try
        {
            return Manager()?.IsPinningAllowed == true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Whether DeltaTor is already on the taskbar (a query, not a request).</summary>
    public static async Task<bool> IsPinnedAsync()
    {
        try
        {
            var m = Manager();
            return m != null && await m.IsCurrentAppPinnedAsync();
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Ask Windows to pin the app: it shows the user a confirmation dialog and
    /// returns false if they decline. Must be called on a foreground UI thread.
    /// </summary>
    public static async Task<bool> RequestAsync()
    {
        try
        {
            var m = Manager();
            return m != null && await m.RequestPinCurrentAppAsync();
        }
        catch
        {
            return false;
        }
    }
}