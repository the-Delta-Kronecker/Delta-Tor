using DeltaTor.App.Controls;
using DeltaTor.Core;

namespace DeltaTor.App;

/// <summary>
/// The first-run network check, in its own window.
///
/// Deliberately not drawn on the main screen's ring. The check connects four times
/// in a row on purpose, so showing it where a connect normally lives made it look
/// like one connection that kept failing and restarting — the ring said
/// CONNECTING, then went back to 0%, four times. As its own dialog it can say what
/// is actually happening, show the round it is on, and get out of the way when it
/// is done.
///
/// It closes itself when the check finishes, leaving the app idle: the user then
/// starts their own first connection. Nobody is connected on their behalf.
/// </summary>
public sealed class WarmupDialog : CardForm
{
    private readonly GradientPill _skip;

    private const int DialogWidth = 440;
    private const int BarHeight = 8;

    private int _round;
    private int _total = FirstRunWarmup.Rounds;
    private int _percent;
    private readonly List<(string Name, int Percent)> _transports = new();

    private const int LineGap = 6;
    private const int RowHeight = 22;

    private int _textTop;
    private int _rowsTop;
    private int _barTop;
    private int _buttonsTop;

    public WarmupDialog()
    {
        Text = "DeltaTor";
        _skip = new GradientPill
        {
            Filled = false,
            Radius = 13,
            Label = "SKIP",
            ShowBorder = true
        };
        Controls.Add(_skip);
        // Skipping stops the check, not just this window: closing the view while the
        // runners kept racing would leave four Tor cores up with nothing on screen
        // explaining them, and the app would look busy for no visible reason.
        _skip.Clicked += (_, _) =>
        {
            BridgeRace.CancelFirstRunWarmup();
            Close();
        };

        AppState.Changed += OnStateChanged;
        Rebuild();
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
                // The check is over: the dialog has nothing left to report, and the
                // app is idle so the user can connect. Close rather than sit there
                // showing a finished progress bar.
                if (!AppState.State.WarmupRunning) Close();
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
        if (Owner is { } owner)
        {
            Location = new Point(
                owner.Location.X + (owner.Width - Width) / 2,
                owner.Location.Y + (owner.Height - Height) / 2);
        }
        Activate();
    }

    private void Rebuild()
    {
        var w = DialogWidth;
        _textTop = Pad + 34;
        _rowsTop = _textTop + 84;
        _barTop = _rowsTop + RowHeight * 4 + 14;
        _buttonsTop = _barTop + BarHeight + 24;
        PlaceFull(_skip, _buttonsTop, w);
        FinishLayout(w, _buttonsTop + ButtonHeight);
    }

    protected override void PaintCard(Graphics g)
    {
        var w = Width;
        var innerW = w - Pad * 2;

        // Icon box, same shape as the notice dialogs so the family reads as one.
        var box = new RectangleF(Pad, Pad, IconBox, IconBox);
        using (var path = DrawUtil.RoundedRect(box, 11f))
        using (var fill = new SolidBrush(Color.FromArgb(41, DeltaTorTheme.Accent)))
            g.FillPath(fill, path);
        Icons.Globe(g, new RectangleF(
            box.X + (IconBox - 16) / 2f, box.Y + (IconBox - 16) / 2f, 16f, 16f),
            DeltaTorTheme.AccentLight);

        using (var titleFont = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.CaptionPt, FontStyle.Bold))
        using (var brush = new SolidBrush(DeltaTorTheme.AccentLight))
        {
            DrawUtil.DrawSpaced(g, "CHECKING YOUR NETWORK", titleFont, brush,
                box.Right + 12f, box.Y + 9f, innerW - IconBox - 12f, 1.5f);
        }

        // What this is and why it costs four connects. Two short paragraphs rather
        // than one: the first says what happens, the second says what it is for.
        using (var body = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Regular))
        using (var brush = new SolidBrush(DeltaTorTheme.Text))
        using (var muted = new SolidBrush(DeltaTorTheme.Muted))
        {
            var lift = (float)_textTop;
            var lead = "DeltaTor is testing which connections work on your network, " +
                       "so later connects are faster.";
            var leadSize = Measure(lead, body, innerW);
            Draw(g, lead, body,
                new Rectangle(Pad, (int)lift, innerW, (int)MathF.Ceiling(leadSize.Height)),
                DeltaTorTheme.Text);
            lift += leadSize.Height + LineGap;

            var note = $"This runs {_total} short attempts and stops after a few seconds each. " +
                       "It will not connect you \u2014 you start the first connection yourself " +
                       "when this closes.";
            var noteSize = Measure(note, body, innerW);
            Draw(g, note, body,
                new Rectangle(Pad, (int)lift, innerW, (int)MathF.Ceiling(noteSize.Height)),
                DeltaTorTheme.Muted);
        }

        // The round counter, then one row per transport with its own percentage.
        using (var rowFont = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Bold))
        using (var small = new Font(
            DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Regular))
        {
            var y = _rowsTop - RowHeight;
            var label = _round > 0
                ? $"Attempt {_round} of {_total}"
                : "Starting\u2026";
            Draw(g, label, rowFont, new Rectangle(Pad, y, innerW, RowHeight), DeltaTorTheme.Text);

            var ry = _rowsTop + 6;
            foreach (var (name, pct) in _transports.Take(4))
            {
                var text = name;
                var value = pct < 0 ? "failed" : pct + "%";
                var colour = pct < 0 ? DeltaTorTheme.Red
                    : pct > 0 ? DeltaTorTheme.Text : DeltaTorTheme.Muted;
                Draw(g, text, small, new Rectangle(Pad, ry, innerW / 2, RowHeight), DeltaTorTheme.Muted);
                Draw(g, value, small, new Rectangle(Pad + innerW / 2, ry, innerW / 2, RowHeight), colour);
                ry += RowHeight;
            }
        }

        // A plain bar, not the ring: this is a background task, and a ring here
        // would invite the same "why is it connecting" reading the dialog exists to
        // avoid.
        var track = new RectangleF(Pad, _barTop, innerW, BarHeight);
        using (var path = DrawUtil.RoundedRect(track, BarHeight / 2f))
        using (var fill = new SolidBrush(DeltaTorTheme.SurfaceAlt))
            g.FillPath(fill, path);

        var shown = Math.Clamp(_percent, 0, 100);
        if (shown > 0)
        {
            var done = new RectangleF(Pad, _barTop, Math.Max(BarHeight, innerW * shown / 100f), BarHeight);
            using var path = DrawUtil.RoundedRect(done, BarHeight / 2f);
            using var fill = new SolidBrush(DeltaTorTheme.Accent);
            g.FillPath(fill, path);
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        AppState.Changed -= OnStateChanged;
        base.OnFormClosed(e);
    }
}