using DeltaTor.App.Controls;

namespace DeltaTor.App;

/// <summary>
/// The one window shape every dialog in the app uses.
///
/// All of them are the same object: a borderless, dark card floating over the
/// main window, with painted text and pill buttons.
///
/// <b>How the corners are made.</b> Not by clipping. A Win32 window region is a
/// 1-bit mask, so a rounded clip comes out as visible stair steps and fights the
/// anti-aliased line painted inside it — jagged light pixels at every corner,
/// which is the defect this replaces. On Windows 11 the compositor rounds the
/// window itself with real anti-aliasing and draws the 1px border along that
/// curve (<see cref="CardChrome"/>), so this class paints a plain rectangle and
/// the card's outline is DWM's: correct at any scale, no mask involved. On
/// Windows 10, which cannot do that, it falls back to the region clip — the only
/// option there.
///
/// The rest is shared so the four dialogs cannot drift: the fill, the hairline,
/// the text measuring/rendering pair (GDI both ways, so measurement matches what
/// is drawn), the pill placement, and sizing through <see cref="FinishLayout"/>.
/// Pills are children of the form, which is what paints the card, so their
/// transparent corners need no nested panel.
/// </summary>
public abstract class CardForm : Form
{
    protected const int Pad = 20;
    protected const int Radius = 8;
    protected const int ButtonHeight = 44;
    protected const int ButtonGap = 10;
    protected const int IconBox = 34;

    /// <summary>The card's top colour; its bottom is <see cref="DeltaTorTheme.Surface"/>.</summary>
    private static readonly Color CardTop = Color.FromArgb(0xFF, 0x20, 0x24, 0x2F);

    /// <summary>Size of the app mark drawn in the card's top-left corner.</summary>
    protected const int AppMarkSize = 26;

    /// <summary>
    /// The app mark's own box in the top-left corner of the card. Cards whose
    /// content starts at the top pad shift their content right of it so the
    /// mark never sits under the text.
    /// </summary>
    protected readonly Rectangle AppMarkRect;

    protected CardForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        KeyPreview = true;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = DeltaTorTheme.Bg;
        DoubleBuffered = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

        AppMarkRect = new Rectangle(Pad, Pad, AppMarkSize, AppMarkSize);

        // The app's own icon on every startup card: language picker,
        // warmup check, notices — not the default Windows form icon.
        if (TrayIcon.LoadAppIcon() is { } appIcon)
            Icon = appIcon;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Ask DWM for the rounded, anti-aliased frame first. Only if this build
        // cannot provide one (Windows 10) is the aliased region clip used.
        CardChrome.Apply(Handle);
        FitRegion();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        FitRegion();
    }

    /// <summary>
    /// Windows 10 fallback only: clip the window to the card outline, because
    /// that OS cannot round a window for us. No-op on Windows 11, where a region
    /// would only reintroduce the aliased edge DWM already renders correctly.
    /// </summary>
    private void FitRegion()
    {
        if (!CardChrome.UseRegionClip) return;
        if (Width <= 0 || Height <= 0) return;
        using var path = DrawUtil.RoundedRect(new RectangleF(0f, 0f, Width, Height), Radius);
        var previous = Region;
        Region = new Region(path);
        previous?.Dispose();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;

        if (CardChrome.UseRegionClip)
        {
            // Windows 10: paint the rounded card ourselves, since nothing else
            // will give it a shape.
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var full = new RectangleF(0f, 0f, Width, Height);
            using (var path = DrawUtil.RoundedRect(full, Radius))
            using (var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                full, CardTop, DeltaTorTheme.Surface, 90f))
                g.FillPath(brush, path);

            using (var stroke = DrawUtil.RoundedRect(
                new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f), Radius))
            using (var pen = new Pen(DeltaTorTheme.BorderLight))
                g.DrawPath(pen, stroke);
        }
        else
        {
            // Windows 11: a plain rectangle. DWM supplies the rounded outline and
            // its border, so drawing our own curve here would double it up.
            var full = new Rectangle(0, 0, Width, Height);
            using (var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                full, CardTop, DeltaTorTheme.Surface, 90f))
                g.FillRectangle(brush, full);
        }

        // The DeltaTor mark, so every startup window says who it belongs to.
        DrawAppMark(g);

        PaintCard(g);
    }

    /// <summary>
    /// The app's own glyph in the card's top-left corner: a Delta in a ring,
    /// drawn in the accent colour. The startup windows (language picker, the
    /// first-run check, the notices) are borderless cards with no title bar, so
    /// without this they carry no sign of the program they belong to.
    /// </summary>
    protected virtual void DrawAppMark(Graphics g)
    {
        using (var path = DrawUtil.RoundedRect(AppMarkRect, AppMarkSize / 2f))
        using (var fill = new SolidBrush(Color.FromArgb(41, DeltaTorTheme.Accent)))
            g.FillPath(fill, path);
        Icons.AppIcon(g, AppMarkRect, DeltaTorTheme.AccentLight);
    }

    /// <summary>The card's own content, drawn on top of the filled card.</summary>
    protected abstract void PaintCard(Graphics g);

    /// <summary>
    /// Size the window to the content. <paramref name="contentHeight"/> is the
    /// bottom of the last element drawn; the bottom padding is added here so
    /// every card ends with the same margin.
    /// </summary>
    protected void FinishLayout(int width, int contentHeight)
    {
        Width = width;
        Height = contentHeight + Pad;
        FitRegion();
    }

    /// <summary>Measure wrapped text the way <see cref="Draw"/> renders it.</summary>
    protected static Size Measure(string text, Font font, int width, bool rtl = false) =>
        TextRenderer.MeasureText(text, font, new Size(width, int.MaxValue), Flags(rtl));

    /// <summary>
    /// Draw one block of text. GDI (not GDI+) with the same flags used to
    /// measure, so the last line cannot be clipped by a rounding difference, and
    /// RTL blocks lay out right to left.
    /// </summary>
    protected static void Draw(Graphics g, string text, Font font, Rectangle box,
        Color color, bool rtl = false) =>
        TextRenderer.DrawText(g, text, font, box, color, Flags(rtl));

    private static TextFormatFlags Flags(bool rtl) =>
        TextFormatFlags.WordBreak | TextFormatFlags.NoPadding |
        TextFormatFlags.GlyphOverhangPadding |
        (rtl ? TextFormatFlags.RightToLeft | TextFormatFlags.Right : TextFormatFlags.Left);

    /// <summary>Put a half-width pair of pills on one row.</summary>
    protected static void PlacePair(GradientPill left, GradientPill right, int y, int width)
    {
        var innerW = width - Pad * 2;
        var halfW = (innerW - ButtonGap) / 2;
        left.SetBounds(Pad, y, halfW, ButtonHeight);
        right.SetBounds(Pad + halfW + ButtonGap, y, halfW, ButtonHeight);
    }

    /// <summary>Put one full-width pill on its own row.</summary>
    protected static void PlaceFull(GradientPill pill, int y, int width) =>
        pill.SetBounds(Pad, y, width - Pad * 2, ButtonHeight);
}