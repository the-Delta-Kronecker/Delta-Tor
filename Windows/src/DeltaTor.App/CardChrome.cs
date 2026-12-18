using System.Runtime.InteropServices;

namespace DeltaTor.App;

/// <summary>
/// The window shape and frame for the app's card dialogs, done by Windows
/// itself rather than by clipping.
///
/// <b>Why not a clip region.</b> The obvious way to round a borderless form is
/// <c>Region = new Region(roundedPath)</c>. That cannot look right: a Win32
/// region is a 1-bit mask with no anti-aliasing, so the curve is cut into
/// visible stair steps, and the aliased edge fights the smooth anti-aliased line
/// painted just inside it. Measured on Windows 11, that is exactly what shows at
/// every corner: jagged light pixels along the curve.
///
/// <b>What this does instead.</b> On Windows 11 the compositor rounds top-level
/// windows itself, with real anti-aliasing, and can draw a themed 1px border
/// along that curve:
/// <list type="bullet">
/// <item><c>DWMWA_WINDOW_CORNER_PREFERENCE</c> = <c>DWMWCP_ROUND</c> — DWM rounds
/// the window, corners clipped against the desktop behind rather than against a
/// hard mask;</item>
/// <item><c>DWMWA_BORDER_COLOR</c> = the app's border colour, so the hairline
/// follows the same curve and is drawn by DWM, in one piece;</item>
/// <item>dark mode, so the frame DWM paints is dark.</item>
/// </list>
/// With that, the card paints a plain rectangle and the corners come out correct
/// — the app stops trying to draw a shape Windows is already drawing.
///
/// On Windows 10 there is no compositor rounding, so the region clip remains the
/// only option and <see cref="UseRegionClip"/> stays true; see <see cref="CardForm"/>
/// and <see cref="ChainSheet"/>. The radius there is the app's own and the edge
/// is aliased, which is the best that OS can do.
/// </summary>
internal static class CardChrome
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;

    /// <summary>DWMCP_ROUND: let the compositor round the window (Windows 11).</summary>
    private const int DwmcpRound = 2;

    /// <summary>Windows 11 is build 22000 and up.</summary>
    private static readonly bool CompositorRounds = Environment.OSVersion.Version.Build >= 22000;

    /// <summary>
    /// True when this build cannot round a window itself, so the card has to
    /// clip itself to a region. False on Windows 11, where DWM does it smoothly.
    /// </summary>
    public static bool UseRegionClip => !CompositorRounds;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd, int attr, ref int value, int size);

    /// <param name="borderColor">The frame hairline colour. Defaults to the
    /// app's <see cref="DeltaTorTheme.BorderLight"/>; a card with no outline
    /// (the chain warning's Material AlertDialog) passes its own fill.</param>
    public static void Apply(IntPtr hwnd, Color? borderColor = null)
    {
        if (hwnd == IntPtr.Zero) return;

        var on = 1;
        if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref on, sizeof(int)) != 0)
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref on, sizeof(int));

        if (!CompositorRounds) return;

        // Round it, and give the border the app's own hairline colour so DWM
        // draws that curve too. Setting a border colour is also what keeps DWM
        // from painting its default light frame on a dark window.
        var round = DwmcpRound;
        _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));

        var border = ColorTranslator.ToWin32(borderColor ?? DeltaTorTheme.BorderLight);
        _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref border, sizeof(int));
    }
}