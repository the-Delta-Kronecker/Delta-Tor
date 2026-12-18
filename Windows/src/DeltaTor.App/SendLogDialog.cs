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
    private const int HeaderGap = 14;
    private const int BlockGap = 8;
    private const int ButtonTopGap = 20;

    private readonly ErrorReport _report;
    private readonly string _title;
    private readonly string _body;
    private readonly string _hint;
    private readonly bool _rtl;

    private readonly NoticeButton _send;
    private readonly NoticeButton _later;

    // The body is drawn a touch heavier than the hint, like Android's
    // bodyMedium-bold paragraph above the muted hint line.
    private readonly Font _bodyFont =
        new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Bold);
    // Android's error block is monospace 11sp / lineHeight 15, red, capped at
    // three lines with an ellipsis. 11sp sits between the ladder's 10sp (7.25pt)
    // and 12sp (8pt) rungs, so 7.6pt.
    private readonly Font _errorFont =
        new("Consolas", 7.6f, FontStyle.Regular);

    private int _dialogW = DialogWidth;
    private Rectangle _titleRect, _bodyRect, _errorRect, _hintRect;
    private int _errorLineH;
    private bool _hasError;

    public SendLogDialog(ErrorReport report)
    {
        _report = report;
        var copy = CopyFor(Config.Language);
        _title = copy.Title;
        _body = copy.Body;
        _hint = copy.Hint;
        _rtl = Config.Language == Config.LanguagePersian;

        _send = new NoticeButton { Primary = true, Label = copy.Send, Rtl = _rtl };
        _later = new NoticeButton { Primary = false, Label = copy.Later, Rtl = _rtl };

        // Children of the form: NoticeButton's transparent corners ask the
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

        // Header: the 34px red box with the warn glyph, the title beside it.
        using var titleFont = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.CaptionPt, FontStyle.Bold);
        var titleX = Pad + IconBox + 12;
        var titleW = width - titleX - Pad;
        var titleH = Measure(_title, titleFont, titleW, _rtl).Height;
        var headerH = Math.Max(IconBox, titleH);
        var y = Pad;
        _titleRect = new Rectangle(titleX, y + (headerH - titleH) / 2, titleW, titleH);
        y += headerH + HeaderGap;

        var bodyH = Measure(_body, _bodyFont, innerW, _rtl).Height;
        _bodyRect = new Rectangle(Pad, y, innerW, bodyH);
        y += bodyH;

        _hasError = !string.IsNullOrWhiteSpace(_report.Message);
        if (_hasError)
        {
            y += BlockGap;
            _errorLineH = Measure("Ag", _errorFont, innerW, _rtl).Height;
            var fullH = Measure(_report.Message!, _errorFont, innerW, _rtl).Height;
            var errorH = Math.Min(fullH, _errorLineH * 3);
            _errorRect = new Rectangle(Pad, y, innerW, errorH);
            y += errorH;
        }

        y += BlockGap;
        var hintH = Measure(_hint, DeltaTorTheme.Small, innerW, _rtl).Height;
        _hintRect = new Rectangle(Pad, y, innerW, hintH);
        y += hintH;

        var buttonsTop = y + ButtonTopGap;
        PlaceFull(_send, buttonsTop, width);
        PlaceFull(_later, buttonsTop + ButtonHeight + ButtonGap, width);
        FinishLayout(width, buttonsTop + ButtonHeight * 2 + ButtonGap);
    }

    protected override void PaintCard(Graphics g)
    {
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        var boxRect = new RectangleF(Pad, Pad, IconBox, IconBox);
        using (var path = DrawUtil.RoundedRect(boxRect, 11f))
        using (var fill = new SolidBrush(Color.FromArgb(41, DeltaTorTheme.Red))) // alpha 0.16
            g.FillPath(fill, path);
        const float icon = 16f;
        Icons.Warn(g,
            new RectangleF(boxRect.X + (IconBox - icon) / 2f,
                boxRect.Y + (IconBox - icon) / 2f, icon, icon),
            DeltaTorTheme.Red);

        using (var titleFont = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.CaptionPt, FontStyle.Bold))
        using (var titleBrush = new SolidBrush(DeltaTorTheme.Red))
        {
            var spacing = _rtl ? 0f : 1.5f;
            DrawUtil.DrawSpaced(g, _title, titleFont, titleBrush,
                _titleRect.X, _titleRect.Y, _titleRect.Width, spacing);
        }

        Draw(g, _body, _bodyFont, _bodyRect, DeltaTorTheme.Text, _rtl);
        if (_hasError)
            DrawEllipsized(g, _report.Message ?? "", _errorFont, _errorRect,
                DeltaTorTheme.Red, _rtl);
        Draw(g, _hint, DeltaTorTheme.Small, _hintRect, DeltaTorTheme.Muted, _rtl);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        _bodyFont.Dispose();
        _errorFont.Dispose();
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