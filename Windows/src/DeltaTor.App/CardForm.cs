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
    /// <summary>The Compose dialogs' 22dp corner (see <see cref="CardChrome"/>:
    /// DWM's own rounding is fixed on Windows 11, so this only shapes the
    /// Windows 10 region fallback).</summary>
    protected const int Radius = 22;
    protected const int ButtonHeight = 44;
    protected const int ButtonGap = 10;
    protected const int IconBox = 34;

    /// <summary>The card's top colour; its bottom is <see cref="DeltaTorTheme.Surface"/>.</summary>
    private static readonly Color CardTop = Color.FromArgb(0xFF, 0x20, 0x24, 0x2F);

    /// <summary>A flat card fill. Null keeps the 20242F→Surface gradient the
    /// startup dialogs share; the chain warning is a Material AlertDialog with
    /// a flat #14171F surface instead.</summary>
    protected virtual Color? FlatCardColor => null;

    /// <summary>The frame hairline: DWM draws it on Windows 11, this class on
    /// Windows 10. Material's AlertDialog has no outline, so the chain warning
    /// sets it to its own container colour.</summary>
    protected virtual Color CardBorderColor => DeltaTorTheme.BorderLight;

    /// <summary>Padding below the last drawn element.</summary>
    protected virtual int BottomPad => Pad;

    protected CardForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = true;
        KeyPreview = true;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = DeltaTorTheme.Bg;
        DoubleBuffered = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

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
        CardChrome.Apply(Handle, CardBorderColor);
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
            {
                if (FlatCardColor is { } flat)
                {
                    using var brush = new SolidBrush(flat);
                    g.FillPath(brush, path);
                }
                else
                {
                    using var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                        full, CardTop, DeltaTorTheme.Surface, 90f);
                    g.FillPath(brush, path);
                }
            }

            using (var stroke = DrawUtil.RoundedRect(
                new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f), Radius))
            using (var pen = new Pen(CardBorderColor))
                g.DrawPath(pen, stroke);
        }
        else
        {
            // Windows 11: a plain rectangle. DWM supplies the rounded outline and
            // its border, so drawing our own curve here would double it up.
            var full = new Rectangle(0, 0, Width, Height);
            if (FlatCardColor is { } flat)
            {
                using var brush = new SolidBrush(flat);
                g.FillRectangle(brush, full);
            }
            else
            {
                using var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                    full, CardTop, DeltaTorTheme.Surface, 90f);
                g.FillRectangle(brush, full);
            }
        }

        PaintCard(g);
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
        Height = contentHeight + BottomPad;
        FitRegion();
    }

    /// <summary>Measure wrapped text the way <see cref="Draw"/> renders it.</summary>
    protected static Size Measure(string text, Font font, int width, bool rtl = false) =>
        TextRenderer.MeasureText(text, font, new Size(width, int.MaxValue), Flags(rtl));

    /// <summary>Measure wrapped text centered across <paramref name="width"/>.</summary>
    protected static Size MeasureCentered(string text, Font font, int width, bool rtl = false) =>
        TextRenderer.MeasureText(text, font, new Size(width, int.MaxValue),
            Flags(rtl) | TextFormatFlags.HorizontalCenter);

    /// <summary>
    /// Draw one block of text. GDI (not GDI+) with the same flags used to
    /// measure, so the last line cannot be clipped by a rounding difference, and
    /// RTL blocks lay out right to left.
    /// </summary>
    protected static void Draw(Graphics g, string text, Font font, Rectangle box,
        Color color, bool rtl = false) =>
        TextRenderer.DrawText(g, text, font, box, color, Flags(rtl));

    /// <summary>Draw a block of text centered across its rectangle.</summary>
    protected static void DrawCentered(Graphics g, string text, Font font, Rectangle box,
        Color color, bool rtl = false) =>
        TextRenderer.DrawText(g, text, font, box, color,
            Flags(rtl) | TextFormatFlags.HorizontalCenter);

    /// <summary>Draw a block that is capped by its rectangle and ends in an
    /// ellipsis when the text overflows (Compose maxLines + ellipsis).</summary>
    protected static void DrawEllipsized(Graphics g, string text, Font font, Rectangle box,
        Color color, bool rtl = false) =>
        TextRenderer.DrawText(g, text, font, box, color,
            Flags(rtl) | TextFormatFlags.EndEllipsis);

    private static TextFormatFlags Flags(bool rtl) =>
        TextFormatFlags.WordBreak | TextFormatFlags.NoPadding |
        TextFormatFlags.GlyphOverhangPadding |
        (rtl ? TextFormatFlags.RightToLeft | TextFormatFlags.Right : TextFormatFlags.Left);

    /// <summary>Put a half-width pair of buttons on one row.</summary>
    protected static void PlacePair(Control left, Control right, int y, int width)
    {
        var innerW = width - Pad * 2;
        var halfW = (innerW - ButtonGap) / 2;
        left.SetBounds(Pad, y, halfW, ButtonHeight);
        right.SetBounds(Pad + halfW + ButtonGap, y, halfW, ButtonHeight);
    }

    /// <summary>Put one full-width button on its own row.</summary>
    protected static void PlaceFull(Control button, int y, int width) =>
        button.SetBounds(Pad, y, width - Pad * 2, ButtonHeight);
}