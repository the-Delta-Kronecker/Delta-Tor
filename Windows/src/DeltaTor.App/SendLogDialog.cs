using DeltaTor.App.Controls;
using DeltaTor.Core;

namespace DeltaTor.App;

/// <summary>
/// Shown when a connect fails or a crash is reported (the counterpart of
/// MainActivity's SendLogDialog): asks the user to send the connection log and
/// offers a single SEND action. A hint, not a gate — LATER and Esc dismiss it,
/// because an error the user cannot postpone is exactly the coercion Play
/// Protect reads as hostile.
///
/// SEND builds the archive and hands it to Telegram: the zip is revealed in
/// Explorer and put on the clipboard, and the bot chat is opened so the file can
/// be attached and sent. Nothing is uploaded by the app itself, so no bot token
/// lives in the binary.
///
/// Built on <see cref="CardForm"/>, which owns the card shape, fill, clip and the
/// removal of the system frame.
/// </summary>
public sealed class SendLogDialog : CardForm
{
    private const int DialogWidth = 460;
    private const int TitleGap = 10;
    private const int BlockGap = 8;

    private readonly ErrorReport _report;
    private readonly string _title;
    private readonly string _body;
    private readonly string _hint;
    private readonly bool _rtl;

    private readonly GradientPill _send;
    private readonly GradientPill _later;

    // The body is drawn a touch heavier than the hint, like Android's
    // bodyMedium-bold paragraph above the muted hint line.
    private readonly Font _bodyFont =
        new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Bold);

    private int _dialogW = DialogWidth;
    private Rectangle _titleRect, _bodyRect, _errorRect, _hintRect;
    private bool _hasError;

    public SendLogDialog(ErrorReport report)
    {
        _report = report;
        var copy = CopyFor(Config.Language);
        _title = copy.Title;
        _body = copy.Body;
        _hint = copy.Hint;
        _rtl = Config.Language == Config.LanguagePersian;

        _send = new GradientPill { Filled = true, Radius = 13, Label = copy.Send };
        _later = new GradientPill
        {
            Filled = false,
            ShowBorder = true,
            Radius = 13,
            Label = copy.Later
        };

        // Children of the form: GradientPill's transparent corners ask the
        // parent to paint, and this form paints the card.
        Controls.Add(_send);
        Controls.Add(_later);

        _send.Clicked += (_, _) => SendAndClose();
        _later.Clicked += (_, _) => Close();
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };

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

        var titleH = Measure(_title, DeltaTorTheme.Caption, titleW, _rtl).Height;
        var y = Pad;
        _titleRect = new Rectangle(titleX, y, titleW, titleH);
        y += titleH + TitleGap;

        var bodyH = Measure(_body, _bodyFont, innerW, _rtl).Height;
        _bodyRect = new Rectangle(Pad, y, innerW, bodyH);
        y += bodyH;

        _hasError = !string.IsNullOrWhiteSpace(_report.Message);
        if (_hasError)
        {
            y += BlockGap;
            var errorH = Measure(_report.Message!, DeltaTorTheme.Body, innerW, _rtl).Height;
            _errorRect = new Rectangle(Pad, y, innerW, errorH);
            y += errorH;
        }

        y += BlockGap;
        var hintH = Measure(_hint, DeltaTorTheme.Small, innerW, _rtl).Height;
        _hintRect = new Rectangle(Pad, y, innerW, hintH);
        y += hintH;

        var buttonsTop = y + 18;
        PlaceFull(_send, buttonsTop, width);
        PlaceFull(_later, buttonsTop + ButtonHeight + ButtonGap, width);
        FinishLayout(width, buttonsTop + ButtonHeight * 2 + ButtonGap);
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
        Draw(g, _title, DeltaTorTheme.Caption, _titleRect, DeltaTorTheme.Red, _rtl);
        Draw(g, _body, _bodyFont, _bodyRect, DeltaTorTheme.Text, _rtl);
        if (_hasError)
            Draw(g, _report.Message ?? "", DeltaTorTheme.Body, _errorRect,
                DeltaTorTheme.Muted, _rtl);
        Draw(g, _hint, DeltaTorTheme.Small, _hintRect, DeltaTorTheme.Muted, _rtl);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        _bodyFont.Dispose();
    }

    private void SendAndClose()
    {
        var zip = LogReporter.BuildZip(_report);
        if (zip is not null) OpenTelegram(zip);
        Close();
    }

    /// <summary>
    /// Hand the archive to Telegram for a manual send: copy the file so it can
    /// be pasted into the chat, reveal it in Explorer so it can be dragged in,
    /// and open the bot chat.
    /// </summary>
    private static void OpenTelegram(string zip)
    {
        try
        {
            var files = new System.Collections.Specialized.StringCollection { zip };
            Clipboard.SetFileDropList(files);
        }
        catch
        {
            // The clipboard can be held by another app; the reveal below is the
            // fallback.
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{zip}\"",
                UseShellExecute = false
            });
        }
        catch
        {
            // Explorer failing must not stop the chat from opening.
        }
        try
        {
            // The app first (tg://), the web page second: t.me in a browser
            // still opens Telegram when the desktop client is installed.
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "tg://resolve?domain=DeltaKronecker_Bot",
                UseShellExecute = true
            });
        }
        catch
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = LogReporter.BotUrl,
                    UseShellExecute = true
                });
            }
            catch
            {
                // Nothing left to try; the file is still copied and revealed.
            }
        }
    }

    private sealed record CopyText(
        string Title, string Body, string Hint, string Send, string Later);

    private static CopyText CopyFor(string? language) => language switch
    {
        Config.LanguageRussian => new CopyText(
            "Отправить журнал подключения",
            "Пожалуйста, отправьте журнал подключения в Delta. Мы изучим его и устраним " +
            "ошибку, из-за которой она возникла.",
            $"Откроется Telegram со сжатым журналом. Отправьте файл в {LogReporter.BotName}.",
            "ОТПРАВИТЬ",
            "ПОЗЖЕ"),
        Config.LanguagePersian => new CopyText(
            "ارسال لاگ اتصال",
            "لطفاً لاگ اتصال خود را برای دلتا ارسال کنید تا بررسی شود و مشکل این خطا حل شود.",
            $"تلگرام با فایل فشردهٔ لاگ باز می‌شود. آن را برای {LogReporter.BotName} بفرستید.",
            "ارسال",
            "بعداً"),
        _ => new CopyText(
            "Send connection log",
            "Please send your connection log to Delta. We will review it and fix the " +
            "problem that caused this error.",
            $"Telegram opens with the compressed log. Send the file to {LogReporter.BotName}.",
            "SEND",
            "LATER")
    };
}