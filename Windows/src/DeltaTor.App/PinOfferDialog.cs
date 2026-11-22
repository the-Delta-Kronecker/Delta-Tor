using DeltaTor.App.Controls;
using DeltaTor.Core;

namespace DeltaTor.App;

/// <summary>
/// The one-time offer to pin DeltaTor to the taskbar, shown once the window is
/// up. Windows itself puts the actual consent dialog on screen when the user
/// accepts (<see cref="TaskbarPin.RequestAsync"/>), so this is only the ask.
///
/// Owner-drawn in the house style, like <see cref="NoticeDialog"/>: no Labels
/// inside the card, because a transparent Label in an owner-painted container is
/// a known WinForms combination that silently fails to paint.
/// </summary>
public sealed class PinOfferDialog : Form
{
    private const int DialogWidth = 460;
    private const int Pad = 20;
    private const int TitleGap = 12;
    private const int ButtonHeight = 44;
    private const int ButtonGap = 10;
    private const int IconBox = 34;

    private readonly string _title;
    private readonly string _body;
    private readonly string _accept;
    private readonly string _decline;

    private readonly CardPanel _card;
    private readonly GradientPill _yes;
    private readonly GradientPill _no;
    // Shared by the measurement and the paint so the two cannot disagree;
    // disposed with the form.
    private readonly Font _titleFont;
    private int _titleH;
    private int _dialogW = DialogWidth;

    public PinOfferDialog()
    {
        var persian = Config.Language == Config.LanguagePersian;
        var russian = Config.Language == Config.LanguageRussian;

        if (persian)
        {
            _title = "دلتاتور را به نوار وظیفه پین کنیم؟";
            _body = "با پین کردن دلتاتور به نوار وظیفه، در هر زمان با یک کلیک به آن دسترسی " +
                    "دارید و وضعیت اتصال را از همان‌جا می‌بینید. ویندوز خودش تأییدیه را از " +
                    "شما می‌پرسد.";
            _accept = "پین کن";
            _decline = "بعداً";
        }
        else if (russian)
        {
            _title = "Закрепить DeltaTor на панели задач?";
            _body = "Закреплённый DeltaTor всегда под рукой: одно нажатие — и приложение " +
                    "открыто, а состояние подключения видно прямо на панели задач. " +
                    "Windows сама покажет запрос на подтверждение.";
            _accept = "Закрепить";
            _decline = "Позже";
        }
        else
        {
            _title = "Pin DeltaTor to the taskbar?";
            _body = "A pinned DeltaTor is always one click away, and its connection state " +
                    "is visible right on the taskbar. Windows will ask you to confirm.";
            _accept = "Pin it";
            _decline = "Not now";
        }

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;
        KeyPreview = true;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = DeltaTorTheme.Bg;

        // The title is painted bold, so it must be measured bold: measuring with
        // DeltaTorTheme.Body and painting bold gave a shorter box than the text,
        // which overlapped the body on a title that wraps.
        _titleFont = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Bold);

        _card = new CardPanel(this);
        _yes = new GradientPill { Filled = true, Radius = 13, Label = _accept };
        _no = new GradientPill { Filled = false, ShowBorder = true, Radius = 13, Label = _decline };

        Controls.Add(_card);
        // Children of the card, so the pills' transparent corners ask the card to
        // paint its gradient behind them (see GradientPill).
        _card.Controls.Add(_yes);
        _card.Controls.Add(_no);
        _yes.BringToFront();
        _no.BringToFront();

        _yes.Clicked += (_, _) => { DialogResult = DialogResult.OK; Close(); };
        _no.Clicked += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Escape) return;
            DialogResult = DialogResult.Cancel;
            Close();
        };

        Width = _dialogW;
        LayoutDialog();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // The default system frame reads as a white edge around the dark card.
        DarkTitleBar.Apply(Handle);
    }

    private Size MeasureBody(int w) => TextRenderer.MeasureText(
        _body, DeltaTorTheme.Body, new Size(w, int.MaxValue),
        TextFormatFlags.WordBreak | TextFormatFlags.NoPadding |
        TextFormatFlags.GlyphOverhangPadding | TextFormatFlags.Left);

    /// <summary>Title height at the current content width. It may wrap (the
    /// Persian and Russian titles are long), so it is measured with the same
    /// flags and width the paint uses, not as a single line.</summary>
    private int MeasureTitle(int w) => TextRenderer.MeasureText(
        _title, _titleFont, new Size(w, int.MaxValue),
        TextFormatFlags.WordBreak | TextFormatFlags.NoPadding |
        TextFormatFlags.GlyphOverhangPadding |
        (IsRtl ? TextFormatFlags.RightToLeft : TextFormatFlags.Left)).Height;

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (Owner is not { } owner) return;
        var w = Math.Clamp(owner.ClientSize.Width - Pad * 2 - 8, 320, DialogWidth);
        if (w == _dialogW) return;
        _dialogW = w;
        Width = w;
        LayoutDialog();
    }

    private void LayoutDialog()
    {
        // The title sits beside the 34px icon box, and the body below both.
        var titleW = _dialogW - Pad * 2 - IconBox - 12;
        _titleH = MeasureTitle(titleW);
        var headerH = Math.Max(IconBox, _titleH);

        var bodyH = MeasureBody(_dialogW - Pad * 2).Height;
        var bodyTop = Pad + headerH + TitleGap;
        var buttonsTop = bodyTop + bodyH + 20;

        var innerW = _dialogW - Pad * 2;
        var halfW = (innerW - ButtonGap) / 2;
        _no.SetBounds(Pad, buttonsTop, halfW, ButtonHeight);
        _yes.SetBounds(Pad + halfW + ButtonGap, buttonsTop, halfW, ButtonHeight);

        var height = buttonsTop + ButtonHeight + Pad;
        _card.SetBounds(0, 0, _dialogW, height);
        Height = height;
        using var path = DrawUtil.RoundedRect(
            new RectangleF(0f, 0f, _dialogW, height), 22f);
        Region = new Region(path);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        _titleFont.Dispose();
    }

    private sealed class CardPanel : Panel
    {
        private readonly PinOfferDialog _owner;

        public CardPanel(PinOfferDialog owner)
        {
            _owner = owner;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = DeltaTorTheme.Bg;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;

            var rect = new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f);
            using (var path = DrawUtil.RoundedRect(rect, 22f))
            {
                var top = Color.FromArgb(0xFF, 0x20, 0x24, 0x2F);
                using (var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                    rect, top, DeltaTorTheme.Surface, 90f))
                    g.FillPath(brush, path);
                using var pen = new Pen(DeltaTorTheme.BorderLight);
                g.DrawPath(pen, path);
            }

            // Accent icon box, matching NoticeDialog's header (pin glyph).
            var box = new RectangleF(Pad, Pad, IconBox, IconBox);
            using (var path = DrawUtil.RoundedRect(box, 11f))
            {
                using var fill = new SolidBrush(Color.FromArgb(41, DeltaTorTheme.Accent));
                g.FillPath(fill, path);
            }
            var pin = new RectangleF(
                box.X + (IconBox - 16) / 2f, box.Y + (IconBox - 16) / 2f, 16f, 16f);
            Icons.Pin(g, pin, DeltaTorTheme.AccentLight);

            var textW = _owner._dialogW - Pad * 2;
            // Title row (bold), indented past the icon box; the box and the
            // title share the header band whose height LayoutDialog computed.
            var titleW = textW - IconBox - 12;
            TextRenderer.DrawText(g, _owner._title, _owner._titleFont,
                new Rectangle((int)box.Right + 12, Pad, titleW, _owner._titleH),
                DeltaTorTheme.Text,
                TextFormatFlags.WordBreak | TextFormatFlags.NoPadding |
                TextFormatFlags.GlyphOverhangPadding |
                (_owner.IsRtl ? TextFormatFlags.RightToLeft | TextFormatFlags.Right
                              : TextFormatFlags.Left));

            var headerH = Math.Max(IconBox, _owner._titleH);
            var bodyTop = Pad + headerH + TitleGap;
            TextRenderer.DrawText(g, _owner._body, DeltaTorTheme.Body,
                new Rectangle(Pad, bodyTop, textW, Height - bodyTop),
                DeltaTorTheme.Text,
                TextFormatFlags.WordBreak | TextFormatFlags.NoPadding |
                TextFormatFlags.GlyphOverhangPadding |
                (_owner.IsRtl ? TextFormatFlags.RightToLeft | TextFormatFlags.Right
                              : TextFormatFlags.Left));
        }
    }

    private bool IsRtl => Config.Language == Config.LanguagePersian;
}