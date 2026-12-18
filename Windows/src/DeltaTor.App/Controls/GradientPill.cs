namespace DeltaTor.App.Controls;

/// <summary>
/// The drawer/pill button (Compose GradientPill 1:1): 40px tall, fully
/// rounded, filled = AccentSoft→Accent horizontal gradient, outline =
/// Surface→SurfaceAlt; bold letter-spaced label (1.2), ellipsized single
/// line; a dimmed label (Text 40%) is the only cue while disabled.
/// </summary>
public sealed class GradientPill : Control
{
    private string _label = "";
    private bool _filled;
    private bool _showBorder = true;
    private bool _telegramIcon;
    private float _labelPt = DeltaTorTheme.BodyPt;
    private float _radius = 20f;
    private bool _flatFill;

    public GradientPill()
    {
        // The corners outside the rounded path must show whatever is behind
        // the pill, not the control's default system colour: on the dark card
        // that default painted a light ring, and an uncleared double buffer
        // painted a black one. Transparent + an explicit background pass in
        // OnPaint lets the parent (the card gradient, the drawer, the main
        // window) paint those corners.
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Height = 40;
        Cursor = Cursors.Hand;
    }

    public event EventHandler? Clicked;

    public string Label
    {
        get => _label;
        set { _label = value ?? ""; Invalidate(); }
    }

    public bool Filled
    {
        get => _filled;
        set { _filled = value; Invalidate(); }
    }

    /// <summary>Outline pills draw a BorderLight hairline by default; the
    /// home-screen action pills turn it off (the user reads it as a stray
    /// box around the button).</summary>
    public bool ShowBorder
    {
        get => _showBorder;
        set { _showBorder = value; Invalidate(); }
    }

    public float LabelPt
    {
        get => _labelPt;
        set { _labelPt = value; Invalidate(); }
    }

    public float Radius
    {
        get => _radius;
        set { _radius = value; Invalidate(); }
    }

    /// <summary>
    /// Draw the Telegram mark in front of the label.
    ///
    /// The two contact pills at the foot of the drawer are the only users. The
    /// plane is drawn rather than shipped as a bitmap so it scales with the pill
    /// and needs no asset in the bundle.
    /// </summary>
    public bool TelegramIcon
    {
        get => _telegramIcon;
        set { _telegramIcon = value; Invalidate(); }
    }

    /// <summary>Fill with plain Surface instead of the Surface→SurfaceAlt
    /// gradient (Android's TelegramPill).</summary>
    public bool FlatFill
    {
        get => _flatFill;
        set { _flatFill = value; Invalidate(); }
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button == MouseButtons.Left && Enabled) Clicked?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Enabled && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter))
        {
            Clicked?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        // UserPaint + AllPaintingInWmPaint does not promise the background
        // pass, and the four corners outside the rounded path are exactly where
        // an unpainted buffer shows as a black frame. Painting the transparent
        // background here makes the parent's gradient show through instead.
        base.OnPaintBackground(e);
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

        var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        var radius = Math.Min(_radius, Height / 2f);

        using var path = DrawUtil.RoundedRect(rect, radius);
        if (_flatFill)
        {
            using var fill = new SolidBrush(DeltaTorTheme.Surface);
            g.FillPath(fill, path);
        }
        else
        {
            Color from, to;
            if (_filled)
            {
                from = DeltaTorTheme.AccentSoft;
                to = DeltaTorTheme.Accent;
            }
            else
            {
                from = DeltaTorTheme.Surface;
                to = DeltaTorTheme.SurfaceAlt;
            }
            using var brush = new System.Drawing.Drawing2D.LinearGradientBrush(rect, from, to, 0f);
            g.FillPath(brush, path);
        }

        if (_showBorder)
        {
            using var pen = new Pen(
                _filled ? Color.FromArgb(102, DeltaTorTheme.AccentLight) : DeltaTorTheme.BorderLight);
            g.DrawPath(pen, path);
        }

        // Label color: dimmed when inert is the only cue for a temporarily
        // disabled pill, so the button keeps its size instead of blinking
        // out of the row while a teardown runs.
        Color labelColor = !Enabled
            ? Color.FromArgb(102, DeltaTorTheme.Text)
            : _filled
                ? Color.White
                : DeltaTorTheme.Text;

        using var font = new Font(DeltaTorTheme.FontFamilyName, _labelPt, FontStyle.Bold);
        // GradientPill and TelegramPill both pin 1.2sp tracking (MainActivity
        // 3167 and 1842), whatever the pill's height.
        const float spacing = 1.2f;
        var inner = new RectangleF(rect.X + 6f, rect.Y, rect.Width - 12f, rect.Height);

        if (_telegramIcon)
        {
            // Icon + label as one centred group: measure the label, offset both so
            // the pair sits in the middle rather than the label alone.
            var labelW = DrawUtil.SpacedWidth(_label, font, spacing);
            const float icon = 16f;
            const float gap = 8f;
            var total = icon + gap + labelW;
            var startX = rect.X + (rect.Width - total) / 2f;
            var cy = rect.Y + rect.Height / 2f;
            using (var plane = new System.Drawing.Drawing2D.GraphicsPath())
            {
                var x = startX;
                var y = cy - icon / 2f;
                plane.AddPolygon(new[]
                {
                    new PointF(x + icon * 0.06f, y + icon * 0.44f),
                    new PointF(x + icon * 0.94f, y + icon * 0.08f),
                    new PointF(x + icon * 0.74f, y + icon * 0.94f),
                    new PointF(x + icon * 0.50f, y + icon * 0.62f),
                    new PointF(x + icon * 0.34f, y + icon * 0.80f),
                    new PointF(x + icon * 0.34f, y + icon * 0.60f)
                });
                using var brush = new SolidBrush(Color.FromArgb(0xFF, 0x29, 0xB6, 0xF6));
                g.FillPath(brush, plane);
            }
            using (var b = new SolidBrush(labelColor))
                DrawUtil.DrawSpaced(g, _label, font, b,
                    startX + icon + gap, cy - font.Height / 2f, labelW + 4f, spacing);
        }
        else
        {
            using (var brush = new SolidBrush(labelColor))
                DrawUtil.DrawSpacedCentered(g, _label, font, brush, inner, spacing);
        }
    }
}
