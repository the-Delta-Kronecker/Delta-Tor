using System.Runtime.InteropServices;

namespace DeltaTor.App;

/// <summary>
/// Window chrome for the app's own card dialogs.
///
/// These dialogs are borderless and clip themselves to a rounded path, but
/// Windows 11 still draws its own frame around a borderless window: a 1px DWM
/// border (which reads as a white/light hairline against the dark card) plus
/// DWM's own corner rounding, at a different radius from the app's path. The
/// two outlines disagree, so slivers of the system frame show outside the app's
/// rounded corners — the stray light edge at every dialog corner.
///
/// The fix is to take the frame away instead of trying to match it:
/// <list type="bullet">
/// <item>dark mode, so anything the shell still paints is dark;</item>
/// <item><c>DWMWA_BORDER_COLOR</c> = <c>DWMWA_COLOR_NONE</c>, which removes the
/// 1px border outright (Windows 11 only; a harmless no-op elsewhere);</item>
/// <item><c>DWMWA_WINDOW_CORNER_PREFERENCE</c> = <c>DWMWCP_DONOTROUND</c>, so
/// DWM stops rounding the window and the app's own path is the only outline
/// left to see.</item>
/// </list>
/// With no system frame and no system rounding, the card's own path is the whole
/// silhouette.
/// </summary>
internal static class CardChrome
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;

    private const int DwmcpDoNotRound = 1;
    private const uint DwmColorNone = 0xFFFFFFFE;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd, int attr, ref int value, int size);

    public static void Apply(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;

        var on = 1;
        if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref on, sizeof(int)) != 0)
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref on, sizeof(int));

        // Windows 11: no border at all. (COLOR_NONE is the documented sentinel;
        // passing a normal COLORREF would paint a visible outline.)
        var none = unchecked((int)DwmColorNone);
        _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref none, sizeof(int));

        // Windows 11: do not round, so the app's own path defines the shape.
        var noRound = DwmcpDoNotRound;
        _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref noRound, sizeof(int));
    }
}