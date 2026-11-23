using DeltaTor.App.Controls;

namespace DeltaTor.App;

/// <summary>
/// The one window shape every dialog in the app uses.
///
/// All of them are the same object: a borderless, dark, rounded card floating
/// over the main window, with painted text and pill buttons. Each used to carry
/// its own copy of that chrome — its own gradient fill, its own Region clip, its
/// own nested panel to host the pills so their transparent corners had something
/// that paints the card behind them — and the copies drifted. In particular the
/// corner treatment disagreed with Windows: the form clipped itself to a rounded
/// path, but DWM still drew its own 1px border and its own, differently-rounded
/// corner around the borderless window, so slivers of the system frame showed
/// outside the card as a light halo at every corner.
///
/// This base class owns that in one place:
/// <list type="bullet">
/// <item><see cref="CardChrome"/> strips the DWM border and DWM corner rounding,
/// so no system frame survives to peek out;</item>
/// <item>the window is clipped to exactly the same path it paints, edge to edge,
/// so there is no unpainted sliver along the outline either;</item>
/// <item>the pills are children of the form itself. They ask their parent to
/// paint behind their transparent corners, and the parent here *is* what paints
/// the card, so no nested panel is needed;</item>
/// <item>sizing is driven by <see cref="LayoutCard"/> once the content has been
/// measured, and the Region is recomputed from that size.</item>
/// </list>
///
/// Subclasses supply copy, measure their body with <see cref="Measure"/> (GDI, so
/// it matches what the paint renders), lay out their pills, and call
/// <see cref="FinishLayout"/> with the resulting content height.
/// </summary>
public abstract class CardForm : Form
{
    protected const int Pad = 20;
    protected const int Radius = 22;
    protected const int ButtonHeight = 44;
    protected const int ButtonGap = 10;
    protected const int IconBox = 34;

    /// <summary>The card's top colour; its bottom is <see cref="DeltaTorTheme.Surface"/>.</summary>
    private static readonly Color CardTop = Color.FromArgb(0xFF, 0x20, 0x24, 0x2F);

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
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        CardChrome.Apply(Handle);
        FitRegion();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        FitRegion();
    }

    /// <summary>
    /// Clip the window to the card outline. Set from the full client area, not
    /// an inset one: the paint fills that same path edge to edge, so the region
    /// and the painted card coincide and nothing shows between them.
    /// </summary>
    private void FitRegion()
    {
        if (Width <= 0 || Height <= 0) return;
        using var path = DrawUtil.RoundedRect(new RectangleF(0f, 0f, Width, Height), Radius);
        var previous = Region;
        Region = new Region(path);
        previous?.Dispose();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

        // Fill the whole client area with the card path, then stroke a hairline
        // half a pixel inside it so the 1px pen is not chopped by the clip.
        var full = new RectangleF(0f, 0f, Width, Height);
        using (var path = DrawUtil.RoundedRect(full, Radius))
        using (var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
            full, CardTop, DeltaTorTheme.Surface, 90f))
            g.FillPath(brush, path);

        using (var strokePath = DrawUtil.RoundedRect(
            new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f), Radius))
        using (var pen = new Pen(DeltaTorTheme.BorderLight))
            g.DrawPath(pen, strokePath);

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