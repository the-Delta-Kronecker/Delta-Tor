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
/// Everything it says comes from <see cref="WarmupStrings"/> in the language
/// picked at startup, so the check explains itself in the language the user chose.
///
/// It closes itself when the check finishes, leaving the app idle: the user then
/// starts their own first connection. Nobody is connected on their behalf.
/// </summary>
public sealed class WarmupDialog : CardForm
{
    private readonly GradientPill _start;

    private const int DialogWidth = 440;
    private const int BarHeight = 6;
    private const int RowHeight = 30;
    private const int MaxRows = 4;

    /// <summary>The percentage a bar is drawn against: reaching it fills the bar.</summary>
    private static readonly int FullAt = FirstRunWarmup.StopPercent;

    /// <summary>The copy for the language picked at startup.</summary>
    private static WarmupStrings S => WarmupStrings.For(Config.Language);

    private bool _started;
    private bool _finished;
    private int _round;
    private int _total = FirstRunWarmup.Rounds;
    private int _percent;
    private readonly List<(string Name, int Percent)> _transports = new();

    private int _textTop;
    private int _durationTop;
    private int _counterTop;
    private int _rowsTop;
    private int _buttonsTop;

    /// <summary>Line height allowed for the attempt counter above the bars.</summary>
    private const int CounterLineH = 22;

    public WarmupDialog()
    {
        Text = "DeltaTor";

        // A top-level window, like the language picker: it runs before the main
        // window exists, so there is no owner to centre on and it centres on the
        // screen instead.
        StartPosition = FormStartPosition.CenterScreen;

        _start = new GradientPill
        {
            Filled = true,
            Radius = 13,
            Label = S.Start,
            ShowBorder = false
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

    /// <summary>Start the check and switch the window into its running shape.</summary>
    private void Begin()
    {
        if (_started) return;
        _started = true;
        _start.Visible = false;
        _ = BridgeRace.RunFirstRunWarmupAsync();
        Layout();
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
        Layout();
        // No owner to centre on: this runs before the main window exists, and
        // StartPosition = CenterScreen has already placed it.
        Activate();
    }

    private void Rebuild()
    {
        Layout();
    }

    /// <summary>
    /// Where each block ends, so the rows and the buttons can follow in order.
    ///
    /// Every element the paint pass draws is measured here, in the same order and
    /// with the same fonts: the body lines, then the duration line under them, then
    /// the attempt counter, then the bars. Measuring only the body -- as this used
    /// to -- left the duration line and the counter starting at the same y as the
    /// last body line, which is the overlap that made the text look scrambled.
    /// </summary>
    private void MeasureText(int width)
    {
        using var body = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Regular);
        using var small = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.SmallPt, FontStyle.Regular);
        var innerW = width - Pad * 2;

        _textTop = Pad + 40;
        var h = 0f;
        foreach (var line in BodyLines())
            h += Measure(line, body, innerW).Height + 4f;

        // Duration line sits a few pixels under the body.
        _durationTop = _textTop + (int)h + 6;
        var durationH = Measure(S.Duration, small, innerW).Height;

        // The counter is its own line below that; kept clear of both.
        _counterTop = _durationTop + (int)durationH + 16;
        _rowsTop = _counterTop + CounterLineH + 4;

        var rows = _started ? MaxRows : 0;
        _buttonsTop = _rowsTop + RowHeight * rows + 24;
    }

    private void Layout()
    {
        MeasureText(DialogWidth);
        PlaceFull(_start, _buttonsTop, DialogWidth);
        FinishLayout(DialogWidth, _buttonsTop + ButtonHeight);
    }

    /// <summary>
    /// What the window says, once. Short lines rather than one paragraph: this is
    /// the first thing a new user reads, and a wall of text reads as a warning.
    ///
    /// Worded from the language picked at startup (<see cref="Config.Language"/>),
    /// like the notices, so the check is explained in the language the user chose
    /// rather than in English by default.
    /// </summary>
    private string[] BodyLines() => _started
        ? new[] { S.RunningLead, S.RunningWhy }
        : new[] { S.Lead, S.Why };

    // Warmup shows the DeltaTor mark in its own top-left corner, like every
    // other startup card — the mark is the app's identity on all of them.
    protected override void DrawAppMark(Graphics g)
    {
        using (var path = DrawUtil.RoundedRect(AppMarkRect, AppMarkSize / 2f))
        using (var fill = new SolidBrush(Color.FromArgb(41, DeltaTorTheme.Accent)))
            g.FillPath(fill, path);
        Icons.AppIcon(g, AppMarkRect, DeltaTorTheme.AccentLight);
    }

    protected override void PaintCard(Graphics g)
    {
        var innerW = Width - Pad * 2;

        // The app mark's own box in the top-left corner, carrying the title.
        var box = new RectangleF(AppMarkRect.X, AppMarkRect.Y, AppMarkRect.Width, AppMarkRect.Height);

        var rtl = Config.Language == Config.LanguagePersian;
        using (var titleFont = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.CaptionPt, FontStyle.Bold))
        using (var brush = new SolidBrush(DeltaTorTheme.AccentLight))
        {
            DrawUtil.DrawSpaced(g, _started ? S.RunningTitle : S.Title,
                titleFont, brush, box.Right + 12f, box.Y + 9f, innerW - AppMarkSize - 12f, 1.5f);
        }

        using (var body = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Regular))
        using (var small = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.SmallPt, FontStyle.Regular))
        {
            var lift = (float)_textTop;
            foreach (var line in BodyLines())
            {
                var size = Measure(line, body, innerW);
                Draw(g, line, body,
                    new Rectangle(Pad, (int)lift, innerW, (int)MathF.Ceiling(size.Height)),
                    DeltaTorTheme.Muted);
                lift += size.Height + 4f;
            }

            // The promise the dialog leads with: the check itself is the reason
            // the first real connect is fast, and it costs about a minute.
            var durationSize = Measure(S.Duration, small, innerW);
            Draw(g, S.Duration, small,
                new Rectangle(Pad, _durationTop, innerW, (int)MathF.Ceiling(durationSize.Height)),
                DeltaTorTheme.AccentSoft);
        }

        if (!_started) return;

        // Attempt counter, then one bar per transport.
        using (var rowFont = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Bold))
        using (var small = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.SmallPt, FontStyle.Regular))
        {
            var label = _round > 0
                ? S.Attempt.Replace("{round}", _round.ToString()).Replace("{total}", _total.ToString())
                : S.Starting;
            Draw(g, label, rowFont,
                new Rectangle(Pad, _counterTop, innerW, CounterLineH), DeltaTorTheme.Text, rtl);

            var ry = _rowsTop;
            var rows = _transports.Count > 0
                ? _transports.Take(MaxRows).ToList()
                : new List<(string, int)>();
            foreach (var (name, pct) in rows)
            {
                DrawTransportRow(g, name, pct, ry, innerW, small);
                ry += RowHeight;
            }
        }
    }

    /// <summary>
    /// One transport: its name, a bar, and the raw percentage beside it.
    ///
    /// The bar is drawn against <see cref="FullAt"/>, not 100: these attempts are
    /// cut at that point by design, so a bar scaled to 100 would stop a third of the
    /// way and stay there for every successful run, which reads as a failure.
    /// </summary>
    private void DrawTransportRow(
        Graphics g, string name, int pct, int y, int innerW, Font font)
    {
        const int valueW = 54;
        var barX = Pad + 96;
        var barW = innerW - 96 - valueW;
        var barY = y + (RowHeight - BarHeight) / 2 - 2;

        Draw(g, name, font, new Rectangle(Pad, y + 2, 92, RowHeight), DeltaTorTheme.Text);

        var track = new RectangleF(barX, barY, barW, BarHeight);
        using (var path = DrawUtil.RoundedRect(track, BarHeight / 2f))
        using (var fill = new SolidBrush(DeltaTorTheme.SurfaceAlt))
            g.FillPath(fill, path);

        if (pct >= 0)
        {
            // 0..FullAt maps to 0..barW, so reaching the stop point fills the bar.
            var frac = Math.Clamp(pct / (float)FullAt, 0f, 1f);
            if (frac > 0f)
            {
                var done = new RectangleF(barX, barY, Math.Max(BarHeight, barW * frac), BarHeight);
                using var path = DrawUtil.RoundedRect(done, BarHeight / 2f);
                using var fill = new SolidBrush(
                    frac >= 1f ? DeltaTorTheme.Green : DeltaTorTheme.Accent);
                g.FillPath(fill, path);
            }
            var label = pct + "%";
            Draw(g, label, font, new Rectangle(barX + barW + 8, y + 2, valueW - 8, RowHeight),
                frac >= 1f ? DeltaTorTheme.GreenLight : DeltaTorTheme.Muted);
        }
        else
        {
            Draw(g, "failed", font, new Rectangle(barX, y + 2, barW + valueW - 8, RowHeight),
                DeltaTorTheme.Red);
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        AppState.Changed -= OnStateChanged;
        // The window going away while the check still runs (Alt+F4, the taskbar,
        // anything that closes it without the button) must not leave three cores
        // racing with nothing on screen explaining them. Cancelling stops the
        // check; whatever rounds already ran keep what they banked.
        if (_started && AppState.State.WarmupRunning) BridgeRace.CancelFirstRunWarmup();
        base.OnFormClosed(e);
    }
}