using DeltaTor.App.Controls;

namespace DeltaTor.App;

/// <summary>
/// ChainProxyModeWarning (MainActivity 2352): proxy mode gives the chain nothing
/// to chain onto, and switching is the user's call, never the app's. Two pill
/// choices — "Turn proxy mode off" (<see cref="DialogResult.OK"/>) or "Keep proxy
/// mode" (<see cref="DialogResult.Cancel"/>).
///
/// Built on <see cref="CardForm"/>, which owns the card shape, fill, clip and the
/// removal of the system frame.
/// </summary>
public sealed class ChainWarningDialog : CardForm
{
    private const int DialogWidth = 460;
    private const int TitleGap = 10;

    private const string TitleText = "The chain needs the VPN";

    private const string BodyText =
        "No-VPN proxy mode captures no traffic and opens no tunnel, so there is " +
        "nothing a chain can chain onto. Choosing a server turns the VPN back " +
        "on: the chain will run on top of Tor, exactly like it would in the " +
        "normal mode.";

    private readonly GradientPill _confirm;
    private readonly GradientPill _dismiss;
    private readonly Font _titleFont;
    private int _dialogW = DialogWidth;

    public ChainWarningDialog()
    {
        _titleFont = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Bold);

        _confirm = new GradientPill
        {
            Filled = true,
            Radius = 13,
            Label = "Turn proxy mode off"
        };
        _dismiss = new GradientPill
        {
            Filled = false,
            ShowBorder = true,
            Radius = 13,
            Label = "Keep proxy mode"
        };

        // Children of the form: GradientPill's transparent corners ask the
        // parent to paint, and this form paints the card.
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

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (Owner is not { } owner) return;

        var w = Math.Clamp(owner.ClientSize.Width - Pad * 2 - 8, 320, DialogWidth);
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
        var innerW = width - Pad * 2;

        // The app mark owns the top-left corner, so the title starts to its
        // right and the body follows below it.
        var titleX = Pad + AppMarkSize + 12;
        var titleW = width - titleX - Pad;

        var titleH = Measure(TitleText, _titleFont, titleW).Height;
        var bodyTop = Pad + titleH + TitleGap;
        var bodyH = Measure(BodyText, DeltaTorTheme.Body, innerW).Height;
        var buttonsTop = bodyTop + bodyH + 18;

        PlacePair(_dismiss, _confirm, buttonsTop, width);
        FinishLayout(width, buttonsTop + ButtonHeight);
    }

    // The card carries the DeltaTor mark in its top-left corner, so the title
    // sits beside it — every startup window says who it belongs to.
    protected override void DrawAppMark(Graphics g)
    {
        using (var path = DrawUtil.RoundedRect(AppMarkRect, AppMarkSize / 2f))
        using (var fill = new SolidBrush(Color.FromArgb(41, DeltaTorTheme.Accent)))
            g.FillPath(fill, path);
        Icons.AppIcon(g, AppMarkRect, DeltaTorTheme.AccentLight);
    }

    protected override void PaintCard(Graphics g)
    {
        var innerW = _dialogW - Pad * 2;
        var titleX = Pad + AppMarkSize + 12;
        var titleW = _dialogW - titleX - Pad;
        var titleH = Measure(TitleText, _titleFont, titleW).Height;
        Draw(g, TitleText, _titleFont,
            new Rectangle(titleX, Pad, titleW, titleH), DeltaTorTheme.Text);

        var bodyTop = Pad + titleH + TitleGap;
        var bodyH = Measure(BodyText, DeltaTorTheme.Body, innerW).Height;
        Draw(g, BodyText, DeltaTorTheme.Body,
            new Rectangle(Pad, bodyTop, innerW, bodyH), DeltaTorTheme.Text);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        _titleFont.Dispose();
    }
}