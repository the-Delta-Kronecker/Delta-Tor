using DeltaTor.App.Controls;
using DeltaTor.Core;

namespace DeltaTor.App;

/// <summary>
/// The modal notice (MainActivity NoticeDialog, line 516): a rounded card with
/// the amber warn icon and optional amber title, one drawn row per block so an
/// RTL block lays out right-to-left, a body capped at 420px (scrollable beyond
/// that) and the fixed full-width OK pill below it.
///
/// Built on <see cref="CardForm"/>, which owns the window shape, the fill, the
/// clip and the retirement of the system frame — so the card has no stray light
/// edge at its corners. The body is owner-drawn rather than a Label: a
/// transparent Label inside an AutoScroll panel is a known WinForms combination
/// that silently fails to paint its text.
/// </summary>
public sealed class NoticeDialog : CardForm
{
    private readonly Notice _notice;
    private readonly GradientPill _ok;
    // Not disposed: the rows share it for the dialog's lifetime.
    private readonly Font _leadFont;

    // One drawn row per lead/text line-group; spacer rows carry an empty
    // string and exist only for their height (block gap, lead gap).
    private readonly List<Row> _rows = new();
    private float _contentHeight;
    private float _scroll;

    private const int DialogWidth = 460;
    private const int BlockGap = 14;
    private const int LeadGap = 5;
    private const int MaxBlocksHeight = 420;

    private int _dialogW = DialogWidth;
    private int _blocksTop; // viewport top inside the card
    private int _blocksH;   // viewport height (content may overflow it)
    private int _headerH;

    private sealed record Row(string Text, Font Font, bool Rtl, float Height);

    public NoticeDialog(Notice notice)
    {
        _notice = notice;
        _leadFont = new Font(DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Bold);

        _ok = new GradientPill
        {
            Filled = true,
            Radius = 13,
            Label = "OK",
            // No light hairline: on the dark card it reads as a stray white
            // outline around the button rather than part of it.
            ShowBorder = false
        };
        // A child of the form, not of a nested panel: GradientPill's
        // transparent corners ask the parent to paint, and this form paints
        // the card.
        Controls.Add(_ok);
        _ok.Clicked += (_, _) => Close();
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
        // does not match the client area — center explicitly on the owner.
        Location = new Point(
            owner.Location.X + (owner.Width - Width) / 2,
            owner.Location.Y + (owner.Height - Height) / 2);
    }

    private void Rebuild(int width)
    {
        _dialogW = width;
        MeasureBlocks(width - Pad * 2);

        // Header height comes from the title as painted (bold, beside the box).
        _headerH = AppMarkSize;
        if (!string.IsNullOrWhiteSpace(_notice.Title))
        {
            using var titleFont = new Font(
                DeltaTorTheme.FontFamilyName, DeltaTorTheme.CaptionPt, FontStyle.Bold);
            var titleW = width - Pad * 2 - AppMarkSize - 12;
            _headerH = Math.Max(AppMarkSize, Measure(_notice.Title, titleFont, titleW).Height);
        }

        _blocksTop = Pad + _headerH + 14;
        var buttonsTop = _blocksTop + _blocksH + 20;
        PlaceFull(_ok, buttonsTop, width);
        FinishLayout(width, buttonsTop + ButtonHeight);
    }

    /// <summary>Re-measure the rows at the current content width. Uses
    /// TextRenderer (GDI) so the measured height matches what is rendered —
    /// Graphics.MeasureString and GDI can disagree by a pixel or two and clip
    /// the last line.</summary>
    private void MeasureBlocks(int w)
    {
        _rows.Clear();
        for (var i = 0; i < _notice.Blocks.Count; i++)
        {
            var block = _notice.Blocks[i];
            if (i > 0) _rows.Add(new Row("", DeltaTorTheme.Body, false, BlockGap));

            if (!string.IsNullOrWhiteSpace(block.Lead))
            {
                var leadSize = Measure(block.Lead, _leadFont, w, block.Rtl);
                _rows.Add(new Row(block.Lead, _leadFont, block.Rtl, leadSize.Height));
                _rows.Add(new Row("", DeltaTorTheme.Body, false, LeadGap));
            }

            var textSize = Measure(block.Text, DeltaTorTheme.Body, w, block.Rtl);
            _rows.Add(new Row(block.Text, DeltaTorTheme.Body, block.Rtl, textSize.Height));
        }

        _contentHeight = 0f;
        foreach (var row in _rows) _contentHeight += row.Height;
        _blocksH = (int)Math.Min(_contentHeight, MaxBlocksHeight);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        var max = Math.Max(0f, _contentHeight - _blocksH);
        if (max <= 0f) return;
        _scroll = Math.Clamp(_scroll - e.Delta / 120f * 40f, 0f, max);
        Invalidate();
    }

    // Notice carries the DeltaTor mark in its top-left corner, like every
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
        // The app mark in the top-left corner, the amber title beside it, then
        // the scrolling body.
        var box = new RectangleF(AppMarkRect.X, AppMarkRect.Y, AppMarkRect.Width, AppMarkRect.Height);

        var rtl = Config.Language == Config.LanguagePersian;
        if (!string.IsNullOrWhiteSpace(_notice.Title))
        {
            using var font = new Font(
                DeltaTorTheme.FontFamilyName, DeltaTorTheme.CaptionPt, FontStyle.Bold);
            using var brush = new SolidBrush(DeltaTorTheme.AmberLight);
            var titleW = _dialogW - Pad * 2 - AppMarkSize - 12;
            // Label-small with letter spacing, as Android draws it; the spaced
            // draw keeps the tracking the style asks for.
            var titleH = Measure(_notice.Title, font, titleW, rtl).Height;
            DrawUtil.DrawSpaced(g, _notice.Title, font, brush,
                box.Right + 12f, box.Y + (AppMarkSize - titleH) / 2f, titleW, 1.5f);
        }

        // Body rows: clipped to the viewport, translated by the scroll offset so
        // only the visible slice is drawn.
        var w = _dialogW - Pad * 2;
        var viewport = new Rectangle(0, _blocksTop, Width, _blocksH);
        var saved = g.Save();
        g.SetClip(viewport);
        g.TranslateTransform(0f, -_scroll);
        var y = (float)_blocksTop;
        foreach (var row in _rows)
        {
            if (row.Text.Length > 0)
                Draw(g, row.Text, row.Font,
                    new Rectangle(Pad, (int)y, w, (int)Math.Ceiling(row.Height)),
                    DeltaTorTheme.Text, row.Rtl);
            y += row.Height;
        }
        g.Restore(saved);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
        // Dismissing is acknowledging, whatever the path (OK, Esc): the id
        // check means a dismissal that arrives after a newer notice replaced
        // this one cannot take the newer one down.
        AppState.ClearNotice(_notice.Id);
    }
}