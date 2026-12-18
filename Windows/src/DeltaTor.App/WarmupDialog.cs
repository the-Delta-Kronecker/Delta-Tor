using DeltaTor.App.Controls;
using DeltaTor.Core;

namespace DeltaTor.App;

/// <summary>
/// The first-run network check, in its own window.
///
/// Deliberately not drawn on the main screen's ring. The check connects several
/// times in a row on purpose, so showing it where a connect normally lives made
/// it look like one connection that kept failing and restarting - the ring said
/// CONNECTING, then went back to 0%, again and again.
///
/// It opens idle and waits: nothing is started until the user presses START. Then
/// it shows one bar per transport, each filling against
/// <see cref="FirstRunWarmup.StopPercent"/> rather than 100% - a bar that filled to
/// 30% and stopped there would look broken, and 30% is the finish line for these
/// attempts, not a threshold to cross.
///
/// Android draws this as a full-screen centered column (WarmupScreen 735); this
/// keeps the app's dialog card but lays out the same centered column with the
/// same copy, gaps, fonts and colours.
///
/// Everything it says comes from <see cref="WarmupStrings"/> in the language
/// picked at startup, so the check explains itself in the language the user chose.
///
/// It closes itself when the check finishes, leaving the app idle: the user then
/// starts their own first connection. Nobody is connected on their behalf.
/// </summary>
public sealed class WarmupDialog : CardForm
{
    private readonly NoticeButton _start;
    private readonly Font _counterFont =
        new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Bold);

    private const int DialogWidth = 440;
    private const int SidePad = 28;
    private const int BarHeight = 6;
    private const int MaxRows = 4;
    private const int StartButtonHeight = 40;

    /// <summary>The percentage a bar is drawn against: reaching it fills the bar.</summary>
    private static readonly int FullAt = FirstRunWarmup.StopPercent;

    /// <summary>The copy for the language picked at startup.</summary>
    private static WarmupStrings S => WarmupStrings.For(Config.Language ?? "");

    private bool _started;
    private bool _finished;
    private int _round;
    private int _total = FirstRunWarmup.Rounds;
    private int _percent;
    private readonly List<(string Name, int Percent)> _transports = new();

    private Rectangle _titleRect, _leadRect, _whyRect, _durationRect, _counterRect;
    private int _rowsTop;
    private int _rowHeight;

    private bool Rtl => Config.Language == Config.LanguagePersian;

    public WarmupDialog()
    {
        Text = "DeltaTor";

        // A top-level window, like the language picker: it runs before the main
        // window exists, so there is no owner to centre on and it centres on the
        // screen instead.
        StartPosition = FormStartPosition.CenterScreen;

        // Android's Material Button: accent fill, dark content (#001611),
        // 40dp tall, fully rounded, labelMedium bold with 1.4 tracking.
        _start = new NoticeButton
        {
            Primary = true,
            Label = S.Start,
            Rtl = Rtl,
            Radius = StartButtonHeight / 2f,
            LabelPt = DeltaTorTheme.SmallPt,
            LetterSpacing = 1.4f,
            PrimaryLabelColor = DeltaTorTheme.OnSecondary,
            Height = StartButtonHeight
        };
        Controls.Add(_start);
        _start.Clicked += (_, _) => Begin();

        // Idle until the user asks for it. One button only: the check is bounded
        // by its own per-round cap and closes itself when it ends, so a SKIP next
        // to START bought nothing but a half-seeded pool.
        _start.Visible = true;

        // The window must not be dismissed by anything but the app itself.
        // A stray click outside, Alt+F4 or the taskbar's close would take the
        // check away with no way back — the check runs before the main window
        // exists, so closing it leaves the user with nothing on screen.
        FormClosing += (_, e) =>
        {
            if (!e.Cancel && !_finished) e.Cancel = true;
        };

        AppState.Changed += OnStateChanged;
        Rebuild();
    }

    // Android's screen runs edge to edge with 28dp side padding; the card uses
    // the same inset on top and bottom.
    protected override int BottomPad => SidePad;

    /// <summary>Start the check and switch the window into its running shape.</summary>
    private void Begin()
    {
        if (_started) return;
        _started = true;
        _start.Visible = false;
        _ = BridgeRace.RunFirstRunWarmupAsync();
        Relayout();
        Invalidate();
    }

    private void OnStateChanged()
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed) return;
                ReadState();
                Relayout();
                Invalidate();
                // The check is over: the window has nothing left to report, and the
                // app is idle so the user can connect. Close rather than sit there
                // showing a finished bar.
                if (_started && !AppState.State.WarmupRunning)
                {
                    _finished = true;
                    Close();
                }
            });
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { /* the handle went away */ }
    }

    private void ReadState()
    {
        var s = AppState.State;
        _round = s.WarmupRound;
        if (s.WarmupTotal > 0) _total = s.WarmupTotal;
        _percent = 0;
        _transports.Clear();
        foreach (var kv in s.Transports)
        {
            _transports.Add((kv.Key, kv.Value));
            if (kv.Value > _percent) _percent = kv.Value;
        }
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        ReadState();
        Relayout();
        // No owner to centre on: this runs before the main window exists, and
        // StartPosition = CenterScreen has already placed it.
        Activate();
    }

    private void Rebuild()
    {
        Relayout();
    }

    /// <summary>
    /// Lay out the centered column exactly in the Android screen's order:
    /// title, 14, lead, 10, why, 6, duration, then either the 28-gap and START
    /// button when idle, or the 26-gap, attempt counter, 10-gap and transport
    /// rows while running.
    /// </summary>
    private void Relayout()
    {
        var width = DialogWidth;
        var innerW = width - SidePad * 2;
        var rtl = Rtl;
        var y = SidePad;

        var title = _started ? S.RunningTitle : S.Title;
        var titleH = MeasureCentered(title, DeltaTorTheme.Caption, innerW, rtl).Height;
        _titleRect = new Rectangle(SidePad, y, innerW, titleH);
        y += titleH + 14;

        var leadH = MeasureCentered(S.Lead, DeltaTorTheme.Body, innerW, rtl).Height;
        _leadRect = new Rectangle(SidePad, y, innerW, leadH);
        y += leadH + 10;

        var whyH = MeasureCentered(S.Why, DeltaTorTheme.Small, innerW, rtl).Height;
        _whyRect = new Rectangle(SidePad, y, innerW, whyH);
        y += whyH + 6;

        var durationH = MeasureCentered(S.Duration, DeltaTorTheme.Small, innerW, rtl).Height;
        _durationRect = new Rectangle(SidePad, y, innerW, durationH);
        y += durationH;

        if (!_started)
        {
            y += 28;
            using var startFont = new Font(
                DeltaTorTheme.FontFamilyName, DeltaTorTheme.SmallPt, FontStyle.Bold);
            var textW = TextRenderer.MeasureText(S.Start, startFont, Size.Empty,
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
            var startW = Math.Max(58, textW + 48);
            _start.SetBounds(SidePad + (innerW - startW) / 2, y, startW, StartButtonHeight);
            y += StartButtonHeight;
        }
        else
        {
            y += 26;
            var counterH = MeasureCentered(CounterText(), _counterFont, innerW, rtl).Height;
            _counterRect = new Rectangle(SidePad, y, innerW, counterH);
            y += counterH + 10;

            _rowHeight = Measure("Ag", DeltaTorTheme.Small, innerW).Height + 10;
            _rowsTop = y;
            var rows = Math.Min(MaxRows, _transports.Count);
            y += _rowHeight * rows;
        }

        FinishLayout(width, y);
    }

    private string CounterText() => _round > 0
        ? S.Attempt.Replace("{round}", _round.ToString()).Replace("{total}", _total.ToString())
        : S.Starting;

    protected override void PaintCard(Graphics g)
    {
        var rtl = Rtl;

        var title = _started ? S.RunningTitle : S.Title;
        using (var brush = new SolidBrush(DeltaTorTheme.AccentLight))
            DrawUtil.DrawSpacedCentered(g, title, DeltaTorTheme.Caption, brush,
                _titleRect, rtl ? 0f : 1.5f);

        DrawCentered(g, S.Lead, DeltaTorTheme.Body, _leadRect, DeltaTorTheme.Text, rtl);
        DrawCentered(g, S.Why, DeltaTorTheme.Small, _whyRect, DeltaTorTheme.Muted, rtl);
        DrawCentered(g, S.Duration, DeltaTorTheme.Small, _durationRect,
            DeltaTorTheme.AccentSoft, rtl);

        if (!_started) return;

        DrawCentered(g, CounterText(), _counterFont, _counterRect, DeltaTorTheme.Text, rtl);

        var innerW = Width - SidePad * 2;
        var ry = _rowsTop;
        foreach (var (name, pct) in _transports.Take(MaxRows))
        {
            DrawTransportRow(g, name, pct, ry, innerW, rtl);
            ry += _rowHeight;
        }
    }

    /// <summary>
    /// One transport (Compose WarmupTransportRow): 88px name, a 6px bar that
    /// takes the remaining width, a 10px gap and a 48px end-aligned value.
    ///
    /// The bar is drawn against <see cref="FullAt"/>, not 100: these attempts are
    /// cut at that point by design, so a bar scaled to 100 would stop a third of the
    /// way and stay there for every successful run, which reads as a failure.
    /// </summary>
    private void DrawTransportRow(
        Graphics g, string name, int pct, int y, int innerW, bool rtl)
    {
        const int nameW = 88;
        const int valueW = 48;
        const int gap = 10;
        var barX = SidePad + nameW;
        var barW = innerW - nameW - gap - valueW;
        var textY = y + 5;
        var textH = _rowHeight - 10;
        var barY = y + (_rowHeight - BarHeight) / 2;

        Draw(g, name, DeltaTorTheme.Small, new Rectangle(SidePad, textY, nameW, textH),
            DeltaTorTheme.Text, rtl);

        var frac = pct < 0 ? 0f : Math.Clamp(pct / (float)FullAt, 0f, 1f);
        var done = frac >= 1f;
        var track = new RectangleF(barX, barY, barW, BarHeight);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var trackPath = DrawUtil.RoundedRect(track, BarHeight / 2f);
        using (var fill = new SolidBrush(DeltaTorTheme.SurfaceAlt))
            g.FillPath(fill, trackPath);

        if (frac > 0f)
        {
            // The fill is clipped to the rounded track, like Compose's
            // clip(RoundedCornerShape(3.dp)) around the filling box.
            var saved = g.Save();
            g.SetClip(trackPath);
            using var fill = new SolidBrush(done ? DeltaTorTheme.Green : DeltaTorTheme.Accent);
            g.FillRectangle(fill, barX, barY, barW * frac, BarHeight);
            g.Restore(saved);
        }

        var label = pct < 0 ? "failed" : pct + "%";
        var color = pct < 0
            ? DeltaTorTheme.Red
            : done
                ? DeltaTorTheme.GreenLight
                : DeltaTorTheme.Muted;
        DrawEndAligned(g, label, DeltaTorTheme.Small,
            new Rectangle(barX + barW + gap, textY, valueW, textH), color, rtl);
    }

    /// <summary>Compose TextAlign.End: right in LTR, left in RTL.</summary>
    private static void DrawEndAligned(
        Graphics g, string text, Font font, Rectangle box, Color color, bool rtl)
    {
        var flags = TextFormatFlags.WordBreak | TextFormatFlags.NoPadding |
                    TextFormatFlags.GlyphOverhangPadding;
        flags |= rtl
            ? TextFormatFlags.RightToLeft | TextFormatFlags.Left
            : TextFormatFlags.Right;
        TextRenderer.DrawText(g, text, font, box, color, flags);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        AppState.Changed -= OnStateChanged;
        _counterFont.Dispose();
        // The window going away while the check still runs (Alt+F4, the taskbar,
        // anything that closes it without the button) must not leave three cores
        // racing with nothing on screen explaining them. Cancelling stops the
        // check; whatever rounds already ran keep what they banked.
        if (_started && AppState.State.WarmupRunning) BridgeRace.CancelFirstRunWarmup();
        base.OnFormClosed(e);
    }
}