using DeltaTor.App.Controls;

namespace DeltaTor.App;

/// <summary>
/// ChainProxyModeWarning (MainActivity 3106): proxy mode gives the chain nothing
/// to chain onto, and switching is the user's call, never the app's.
///
/// Android draws this one as a Material <c>AlertDialog</c> rather than one of
/// the app's own cards: a flat #14171F surface, the title in headlineSmall
/// (24sp regular), the body in bodyMedium, and two borderless text actions at
/// the end of the card — "Turn proxy mode off" (accent, confirm) and "Keep proxy
/// mode" (muted, dismiss). This mirrors that layout instead of the app's
/// gradient card + pill pair the Windows port used to show.
/// </summary>
public sealed class ChainWarningDialog : CardForm
{
    private const int DialogWidth = 460;
    private const int AlertPad = 24;
    private const int TitleGap = 16;
    private const int TextGap = 24;
    private const int ActionGap = 8;
    private const int ActionHeight = 40;
    private const int ActionMinWidth = 58;
    private const int ActionPadX = 12;

    private const string TitleText = "The chain needs the VPN";

    private const string BodyText =
        "No-VPN proxy mode captures no traffic and opens no tunnel, so there is " +
        "nothing a chain can chain onto. Choosing a server turns the VPN back " +
        "on: the chain will run on top of Tor, exactly like it would in the " +
        "normal mode.";

    private static readonly Color AlertSurface = Color.FromArgb(0xFF, 0x14, 0x17, 0x1F);

    private readonly TextAction _confirm;
    private readonly TextAction _dismiss;
    // Not disposed: the dialog's paint and measure share it for its lifetime.
    private readonly Font _titleFont;
    private readonly Font _actionFont;
    private int _dialogW = DialogWidth;

    public ChainWarningDialog()
    {
        // Material headlineSmall is 24sp regular; the ladder has no 24sp rung,
        // so interpolate between 17sp (11pt) and 28sp (18pt).
        _titleFont = new Font(
            DeltaTorTheme.FontFamilyName, 15.5f, FontStyle.Regular);
        // labelLarge: 14sp medium, letterSpacing 0.1.
        _actionFont = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Regular);

        _confirm = new TextAction
        {
            Label = "Turn proxy mode off",
            LabelColor = DeltaTorTheme.Accent,
            LabelFont = _actionFont
        };
        _dismiss = new TextAction
        {
            Label = "Keep proxy mode",
            LabelColor = DeltaTorTheme.Muted,
            LabelFont = _actionFont
        };

        // Children of the form paint the card behind their transparent text.
        Controls.Add(_confirm);
        Controls.Add(_dismiss);

        _confirm.Clicked += (_, _) => { DialogResult = DialogResult.OK; Close(); };
        _dismiss.Clicked += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Escape) return;
            DialogResult = DialogResult.Cancel;
            Close();
        };

        Rebuild(DialogWidth);
    }

    // The AlertDialog is a flat surface with no outline at all, unlike the
    // gradient startup cards.
    protected override Color? FlatCardColor => AlertSurface;
    protected override Color CardBorderColor => AlertSurface;
    protected override int BottomPad => AlertPad;

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (Owner is not { } owner) return;

        var w = Math.Clamp(owner.ClientSize.Width - AlertPad * 2 - 8, 320, DialogWidth);
        if (w != _dialogW) Rebuild(w);

        // CenterParent can misplace on a borderless owner whose visible frame
        // does not match its client area — center explicitly on the owner.
        Location = new Point(
            owner.Location.X + (owner.Width - Width) / 2,
            owner.Location.Y + (owner.Height - Height) / 2);
    }

    private void Rebuild(int width)
    {
        _dialogW = width;
        var innerW = width - AlertPad * 2;

        var titleH = Measure(TitleText, _titleFont, innerW).Height;
        var bodyTop = AlertPad + titleH + TitleGap;
        var bodyH = Measure(BodyText, DeltaTorTheme.Body, innerW).Height;
        var actionsTop = bodyTop + bodyH + TextGap;

        var confirmW = ActionWidth(_confirm.Label);
        var dismissW = ActionWidth(_dismiss.Label);
        var startX = width - AlertPad - (dismissW + ActionGap + confirmW);
        _dismiss.SetBounds(startX, actionsTop, dismissW, ActionHeight);
        _confirm.SetBounds(startX + dismissW + ActionGap, actionsTop, confirmW, ActionHeight);

        // The bottom of the action row is the content height; BottomPad adds the
        // AlertDialog's 24dp margin below it.
        FinishLayout(width, actionsTop + ActionHeight);
    }

    private int ActionWidth(string label)
    {
        var text = TextRenderer.MeasureText(label, _actionFont, Size.Empty,
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
        return Math.Max(ActionMinWidth, text + ActionPadX * 2);
    }

    protected override void PaintCard(Graphics g)
    {
        var innerW = _dialogW - AlertPad * 2;
        var titleH = Measure(TitleText, _titleFont, innerW).Height;
        Draw(g, TitleText, _titleFont,
            new Rectangle(AlertPad, AlertPad, innerW, titleH), DeltaTorTheme.Text);

        var bodyTop = AlertPad + titleH + TitleGap;
        var bodyH = Measure(BodyText, DeltaTorTheme.Body, innerW).Height;
        Draw(g, BodyText, DeltaTorTheme.Body,
            new Rectangle(AlertPad, bodyTop, innerW, bodyH), DeltaTorTheme.Text);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        _titleFont.Dispose();
        _actionFont.Dispose();
    }

    /// <summary>
    /// A Material text action: no fill, no outline, just a centred label in the
    /// card's own action colour, sized by its text and at least 58px wide.
    /// </summary>
    private sealed class TextAction : Control
    {
        private string _label = "";
        private Color _labelColor = DeltaTorTheme.Accent;

        public TextAction()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
        }

        public event EventHandler? Clicked;

        public string Label
        {
            get => _label;
            set { _label = value ?? ""; Invalidate(); }
        }

        public Color LabelColor
        {
            get => _labelColor;
            set { _labelColor = value; Invalidate(); }
        }

        public Font LabelFont { get; set; } = DeltaTorTheme.Body;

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
            base.OnPaintBackground(e);
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var brush = new SolidBrush(LabelColor);
            DrawUtil.DrawSpacedCentered(g, _label, LabelFont, brush,
                new RectangleF(3f, 0f, Width - 6f, Height), 0.1f);
        }
    }
}