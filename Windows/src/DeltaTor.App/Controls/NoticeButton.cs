namespace DeltaTor.App.Controls;

/// <summary>
/// The dialog action button (Compose NoticeButton 1:1): 44px tall with a 13px
/// radius and two looks. <see cref="Primary"/> is a solid <see cref="DeltaTorTheme.Accent"/>
/// fill with a transparent border and a white label; the secondary look is a
/// transparent fill with the app's <see cref="DeltaTorTheme.BorderLight"/> hairline
/// and a <see cref="DeltaTorTheme.Text"/> label.
///
/// The label is label-small (10sp) bold with the 1.2 letter spacing Compose asks
/// for, dropped to zero for a right-to-left label because tracking breaks the
/// joined letterforms of Persian. It is one line, ellipsized, like Compose's
/// maxLines = 1.
/// </summary>
public sealed class NoticeButton : Control
{
    private string _label = "";
    private bool _primary = true;
    private bool _rtl;
    private float _radius = 13f;
    private float _labelPt = DeltaTorTheme.CaptionPt;
    private float _letterSpacing = 1.2f;
    private Color _primaryLabelColor = Color.White;

    public NoticeButton()
    {
        // The corners outside the rounded path must show the card behind the
        // button, so this paints the parent's background and then its own shape.
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Height = 44;
        Cursor = Cursors.Hand;
    }

    public event EventHandler? Clicked;

    public string Label
    {
        get => _label;
        set { _label = value ?? ""; Invalidate(); }
    }

    public bool Primary
    {
        get => _primary;
        set { _primary = value; Invalidate(); }
    }

    /// <summary>True for a right-to-left label: drops the letter spacing.</summary>
    public bool Rtl
    {
        get => _rtl;
        set { _rtl = value; Invalidate(); }
    }

    /// <summary>Corner radius. NoticeButton is 13; the warm-up START is a
    /// Material Button and uses half its 40px height instead.</summary>
    public float Radius
    {
        get => _radius;
        set { _radius = value; Invalidate(); }
    }

    /// <summary>Label size. NoticeButton is label-small (10sp/7.25pt); the
    /// warm-up START is label-medium (12sp/8pt).</summary>
    public float LabelPt
    {
        get => _labelPt;
        set { _labelPt = value; Invalidate(); }
    }

    /// <summary>Letter spacing in px. NoticeButton is 1.2; the warm-up START
    /// is labelMedium's 1.4.</summary>
    public float LetterSpacing
    {
        get => _letterSpacing;
        set { _letterSpacing = value; Invalidate(); }
    }

    /// <summary>The label colour of the primary look (White for NoticeButton;
    /// #001611 on the accent-filled warm-up START).</summary>
    public Color PrimaryLabelColor
    {
        get => _primaryLabelColor;
        set { _primaryLabelColor = value; Invalidate(); }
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
        // Paint the transparent background first: an unpainted buffer shows the
        // control's default colour in the four corners outside the rounded path.
        base.OnPaintBackground(e);
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

        var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
        using var path = DrawUtil.RoundedRect(rect, Math.Min(_radius, Height / 2f));
        if (_primary)
        {
            // Compose fills the primary button with the accent and asks for a
            // transparent border, so no stroke is drawn at all.
            using var fill = new SolidBrush(DeltaTorTheme.Accent);
            g.FillPath(fill, path);
        }
        else
        {
            using var pen = new Pen(DeltaTorTheme.BorderLight);
            g.DrawPath(pen, path);
        }

        var labelColor = _primary
            ? _primaryLabelColor
            : Enabled
                ? DeltaTorTheme.Text
                : Color.FromArgb(102, DeltaTorTheme.Text);

        using var font = new Font(
            DeltaTorTheme.FontFamilyName, _labelPt, FontStyle.Bold);
        var spacing = _rtl ? 0f : _letterSpacing;
        var inner = new RectangleF(rect.X + 6f, rect.Y, rect.Width - 12f, rect.Height);
        using var brush = new SolidBrush(labelColor);
        DrawUtil.DrawSpacedCentered(g, _label, font, brush, inner, spacing);
    }
}