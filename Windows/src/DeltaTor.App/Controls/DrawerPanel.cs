using System.Drawing.Drawing2D;
using DeltaTor.Core;

namespace DeltaTor.App.Controls;

/// <summary>
/// The control drawer: a fixed close box with a gradient rule, a scrolling
/// flow of section nodes, and the GITHUB pill docked at the bottom.
///
/// The flow is built into a flat node list whenever something structural
/// changes (a toggle, a selection, live data arriving, a resize) and painted
/// by intersecting each node's rectangle with the viewport. A scroll frame
/// draws only the nodes that are on screen and re-measures nothing; hits are
/// stored in content coordinates and converted once per click, so a scrolled
/// hit cannot drift. Child controls (text boxes, switches, spinner) are
/// hidden at the start of every frame and re-placed only by the node that
/// owns them, so nothing can float over the header, the footer pill or the
/// dropdown. This file is a from-scratch rewrite of the original per-paint
/// painter: the same features, none of its font churn, frame-lagged content
/// height or viewport bugs.
/// </summary>
public sealed partial class DrawerPanel : Panel
{
    private const string RepoUrl = "https://codeberg.org/Delta-Kronecker/Delta-Tor";

    private static readonly string VersionText = "Version " + ReleaseChecker.CurrentVersion();

    /// <summary>Delta's public Telegram channel: release and bridge announcements.</summary>
    private const string TelegramChannelUrl = "https://t.me/DeltaKroneckerGithub";

    /// <summary>Delta's support bot, for a direct message to Delta.</summary>
    private const string TelegramBotUrl = "https://t.me/DeltaKronecker_Bot";

    // Card geometry shared by the ADVANCED builders.
    private const float CardMargin = 20f;
    private const float CardPadX = 16f;
    private const float CardPadY = 8f;
    private const float CardGap = 20f;

    // ---- type ---------------------------------------------------------------
    // One face per role, created once and disposed with the control. Every
    // size is the documented ladder mapping of the Android sp value the
    // drawer composes with: titleSmall 15sp, bodyMedium 14sp, bodySmall
    // 12sp and labelSmall 10sp; 12.25pt for the 19sp CONTROLS heading.
    private readonly Font _fSection = new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.H2Pt, FontStyle.Bold);
    private readonly Font _fSummary = new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt);
    private readonly Font _fCardTitle = new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.CaptionPt, FontStyle.Bold);
    private readonly Font _fLabel = new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.CaptionPt, FontStyle.Bold);
    // labelSmall is bold in the Android theme, so the "plain" label is bold
    // too; only its alpha differs from the action labels.
    private readonly Font _fLabelReg = new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.CaptionPt, FontStyle.Bold);
    private readonly Font _fBody = new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.SmallPt);
    private readonly Font _fBodyBold = new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Bold);
    private readonly Font _fRow = new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Bold);
    private readonly Font _fName = new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt);
    private readonly Font _fNameBold = new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Bold);
    // StatCell's count is 16sp bold (12pt, direct 16px→12pt: the ladder has no
    // 16sp bucket); its memory line is 9sp bold (6.75pt).
    private readonly Font _fStat = new(DeltaTorTheme.FontFamilyName, 12f, FontStyle.Bold);
    private readonly Font _fStatMem = new(DeltaTorTheme.FontFamilyName, 6.75f, FontStyle.Bold);
    private readonly Font _fTiny = new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.CaptionPt, FontStyle.Bold);
    private readonly Font _fMono = new("Consolas", DeltaTorTheme.CaptionPt);
    // 15sp bold monospace (the PROXY ONLY endpoint line) on the 15sp→9.5pt ladder.
    private readonly Font _fMonoBig = new("Consolas", DeltaTorTheme.H2Pt, FontStyle.Bold);
    // 9sp arrow glyph in the transport dropdown.
    private readonly Font _fArrow = new(DeltaTorTheme.FontFamilyName, 6.75f);
    private readonly Font _fHeaderTitle = new(DeltaTorTheme.FontFamilyName, 12.25f, FontStyle.Bold);
    private Font? _fEmoji;

    private readonly float _headerTitleLineH;
    private readonly float _headerSubLineH;
    private readonly float _sectionLineH;
    private readonly float _summaryLineH;
    private readonly float _cardTitleLineH;
    private readonly float _labelLineH;
    private readonly float _bodyLineH;
    private readonly float _rowLineH;
    private readonly float _nameLineH;
    private readonly float _statLineH;
    private readonly float _statMemLineH;
    private readonly float _tinyLineH;
    private readonly float _monoLineH;
    private readonly float _monoBigLineH;
    private readonly float _emojiLineH;

    // ---- flow model ---------------------------------------------------------
    /// <summary>One laid-out row of the scrollable flow.</summary>
    private sealed class Node
    {
        public float Y; // top, content coordinates
        public float H;
        public Action<Graphics, float>? Draw; // g, node top in screen coordinates
        public Action? Click;
    }

    /// <summary>Builder the section code appends nodes to; Y advances as it goes.</summary>
    private sealed class Flow
    {
        public readonly List<Node> Nodes = new();
        public float Y { get; private set; }
        public float W { get; }

        public Flow(float w) => W = w;

        public void Add(float h, Action<Graphics, float>? draw, Action? click = null)
        {
            Nodes.Add(new Node { Y = Y, H = h, Draw = draw, Click = click });
            Y += h;
        }
    }

    private sealed class Drop
    {
        public required List<(string Value, string Label)> Options { get; init; }
        public required RectangleF Trigger { get; init; } // content coordinates
        public required string Value { get; init; }
        public required Action<string> OnSelect { get; init; }
        public readonly List<(RectangleF Rect, string Value)> Rows = new(); // screen
    }

    private readonly List<Node> _nodes = new();
    private readonly List<(RectangleF Rect, Action Act)> _fixedHits = new();  // screen
    private readonly List<(RectangleF Rect, Action Act)> _scrollHits = new(); // content
    // Children placed during this paint (see OnPaint): anything missing here
    // is hidden after the node pass, so a still-placed child is never
    // toggled and keeps its focus across repaints.
    private readonly HashSet<Control> _placed = new();
    private Drop? _drop;

    private bool _dirty = true;
    private float _contentH;
    private float _scroll;
    private float _viewTop;
    private float _viewBottom;

    // ---- chrome and animation ----------------------------------------------
    private readonly GradientPill _github = new() { Label = "GITHUB", Filled = true };
    // Delta's two contact points, above GITHUB: the public channel and the bot
    // for a direct message. Outlined so GITHUB stays the single filled action.
    private readonly GradientPill _tgChannel = new()
    {
        Label = "CHANNEL", Filled = false, TelegramIcon = true,
        Height = 46, Radius = 13f, LabelPt = DeltaTorTheme.SmallPt,
        FlatFill = true
    };
    private readonly GradientPill _tgMessage = new()
    {
        Label = "MESSAGE", Filled = false, TelegramIcon = true,
        Height = 46, Radius = 13f, LabelPt = DeltaTorTheme.SmallPt,
        FlatFill = true
    };
    private readonly System.Windows.Forms.Timer _sync = new() { Interval = 1000 };
    private bool _open;
    private Action? _afterClose;

    public DrawerPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.Selectable, true);
        DoubleBuffered = true;
        BackColor = Color.FromArgb(0xFF, 0x14, 0x17, 0x1F); // ModalDrawerSheet
        Visible = false;

        Controls.Add(_github);
        _github.Clicked += (_, _) => ReleaseChecker.OpenInBrowser(RepoUrl);

        Controls.Add(_tgChannel);
        _tgChannel.Clicked += (_, _) => ReleaseChecker.OpenInBrowser(TelegramChannelUrl);
        Controls.Add(_tgMessage);
        _tgMessage.Clicked += (_, _) => ReleaseChecker.OpenInBrowser(TelegramBotUrl);

        using (var bmp = new Bitmap(1, 1))
        using (var mg = Graphics.FromImage(bmp))
        {
            _headerTitleLineH = mg.MeasureString("A", _fHeaderTitle).Height;
            _headerSubLineH = mg.MeasureString("A", DeltaTorTheme.Small).Height;
            _sectionLineH = mg.MeasureString("A", _fSection).Height;
            _summaryLineH = mg.MeasureString("A", _fSummary).Height;
            _cardTitleLineH = mg.MeasureString("A", _fCardTitle).Height;
            _labelLineH = mg.MeasureString("A", _fLabel).Height;
            _bodyLineH = mg.MeasureString("A", _fBody).Height;
            _rowLineH = mg.MeasureString("A", _fRow).Height;
            _nameLineH = mg.MeasureString("A", _fName).Height;
            _statLineH = mg.MeasureString("A", _fStat).Height;
            _statMemLineH = mg.MeasureString("A", _fStatMem).Height;
            _tinyLineH = mg.MeasureString("A", _fTiny).Height;
            _monoLineH = mg.MeasureString("A", _fMono).Height;
            _monoBigLineH = mg.MeasureString("A", _fMonoBig).Height;
            _fEmoji = EmojiFont();
            _emojiLineH = mg.MeasureString("A", _fEmoji).Height;
        }

        // The capacity table and the country list arrive in the background
        // and raise no event of their own, so an open drawer rebuilds from
        // live data once a second instead of sitting stale.
        _sync.Tick += (_, _) =>
        {
            if (!Visible) return;
            MarkDirty();
            Invalidate();
        };
    }

    public bool IsOpen => _open;

    /// <summary>Raised once a close slide finishes and the sheet hides.</summary>
    public event Action? Closed;

    /// <summary>Raised when the chain card in the drawer is tapped. The card
    /// closes the drawer first (see <see cref="CloseThen"/>), so whatever the
    /// handler raises - a notice or the server sheet - is not stacked over a
    /// drawer that would still cover the screen.</summary>
    public event Action? ChainTap;

    /// <summary>Slide the drawer out, then run <paramref name="after"/> when
    /// the sheet is gone. Runs immediately if the drawer is already closed.</summary>
    public void CloseThen(Action after)
    {
        if (!_open)
        {
            after();
            return;
        }
        _afterClose = after;
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _sync.Dispose();
            _fSection.Dispose();
            _fSummary.Dispose();
            _fCardTitle.Dispose();
            _fLabel.Dispose();
            _fLabelReg.Dispose();
            _fBody.Dispose();
            _fBodyBold.Dispose();
            _fRow.Dispose();
            _fName.Dispose();
            _fNameBold.Dispose();
            _fStat.Dispose();
            _fStatMem.Dispose();
            _fTiny.Dispose();
            _fMono.Dispose();
            _fMonoBig.Dispose();
            _fArrow.Dispose();
            _fHeaderTitle.Dispose();
            _fEmoji?.Dispose();
        }
        base.Dispose(disposing);
    }

    // ---- lifecycle ----------------------------------------------------------

    /// <summary>The layout is stale: the next paint rebuilds it from live state.</summary>
    private void MarkDirty() => _dirty = true;

    /// <summary>Called by MainForm whenever the shared state ticks, so the
    /// selection summary, endpoints and store rows stay live.</summary>
    public void NotifyStateChanged()
    {
        if (IsDisposed || !Visible) return;
        MarkDirty();
        Invalidate();
    }

    /// <summary>Show the drawer immediately (ModalNavigationDrawer's open).
    ///
    /// The slide this used to run moved a full-window child every 15 ms, and
    /// every step exposed a strip of the main form underneath, so Windows
    /// repainted the whole main screen (ring, cards, pills) on each frame in
    /// addition to the drawer. Opening straight to its final position removes
    /// that per-frame double paint and the lag it caused.</summary>
    public void Open()
    {
        _sync.Start();
        if (_open)
        {
            Focus();
            return;
        }
        if (Parent != null)
            SetBounds(0, 0, Parent.ClientSize.Width, Parent.ClientSize.Height);
        _open = true;
        Left = 0;
        Visible = true;
        Focus();
        MarkDirty();
        Invalidate();
    }

    /// <summary>Hide the drawer (close, Esc, or the close box).</summary>
    public void Close()
    {
        if (!_open) return;
        _open = false;
        _drop = null;
        Visible = false;
        _sync.Stop();
        Closed?.Invoke();
        // A chain tap queued by the drawer runs only after the sheet is gone:
        // the notice or sheet it raises must not open inside the click that
        // closed the drawer.
        var after = _afterClose;
        _afterClose = null;
        if (after == null) return;
        if (IsHandleCreated)
        {
            try { BeginInvoke(after); }
            catch (InvalidOperationException) { after(); }
        }
        else
        {
            after();
        }
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        MarkDirty();
        if (Visible) Invalidate();
    }

    // ---- input --------------------------------------------------------------

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus(); // keys (Esc, arrows) go to the drawer, not the form behind it
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_drop != null)
        {
            _drop = null;
            Invalidate();
        }
        ScrollBy(-e.Delta / 120f * 60f);
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left) return;

        // The dropdown overlay is modal: pick a row, or dismiss.
        if (_drop != null)
        {
            foreach (var (rect, value) in _drop.Rows)
            {
                if (!rect.Contains(e.Location)) continue;
                var select = _drop.OnSelect;
                var picked = value;
                _drop = null;
                select(picked);
                Invalidate();
                return;
            }
            _drop = null;
            Invalidate();
            return;
        }

        foreach (var (rect, act) in _fixedHits)
        {
            if (!rect.Contains(e.Location)) continue;
            act();
            return;
        }

        // Scroll-region hits are content coordinates; convert once here.
        var cy = e.Y - _viewTop + _scroll;
        foreach (var (rect, act) in _scrollHits)
        {
            if (!rect.Contains(e.X, cy)) continue;
            act();
            return;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.KeyCode)
        {
            case Keys.Escape:
                if (_drop != null)
                {
                    _drop = null;
                    Invalidate();
                }
                else
                {
                    Close();
                }
                e.Handled = true;
                break;
            case Keys.Down:
                ScrollBy(60f);
                e.Handled = true;
                break;
            case Keys.Up:
                ScrollBy(-60f);
                e.Handled = true;
                break;
            case Keys.PageDown:
                ScrollBy((_viewBottom - _viewTop) * 0.9f);
                e.Handled = true;
                break;
            case Keys.PageUp:
                ScrollBy(-(_viewBottom - _viewTop) * 0.9f);
                e.Handled = true;
                break;
            case Keys.Home:
                ScrollTo(0f);
                e.Handled = true;
                break;
            case Keys.End:
                ScrollTo(MaxScroll);
                e.Handled = true;
                break;
        }
        if (e.Handled) e.SuppressKeyPress = true;
    }

    private float MaxScroll => Math.Max(0f, _contentH - (_viewBottom - _viewTop));

    private void ScrollBy(float delta) => ScrollTo(_scroll + delta);

    private void ScrollTo(float target)
    {
        var next = Math.Clamp(target, 0f, MaxScroll);
        if (next == _scroll) return;
        _scroll = next;
        Invalidate();
    }

    // ---- painting -----------------------------------------------------------

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        _fixedHits.Clear();
        _scrollHits.Clear();

        // Header first: it defines the viewport the layout clamps against.
        PaintHeader(g);
        if (_dirty) Rebuild();

        // Children are placed only by the node that owns them. A child placed
        // last frame stays visible while its node places it again this frame:
        // the old hide-everything-then-show loop ran on every repaint — the
        // 1s sync timer while the drawer is open — which killed focus in the
        // custom-bridges TextBox within a second of clicking it, so typing
        // and Ctrl+V never reached the box. Anything NOT placed this frame is
        // hidden after the node pass instead (dropdown open, section
        // collapsed, row scrolled away), so a TextBox can still never sit on
        // top of the dropdown.
        _placed.Clear();

        var w = Width;
        var clip = g.Save();
        g.SetClip(new RectangleF(0f, _viewTop, w, _viewBottom - _viewTop));
        foreach (var node in _nodes)
        {
            var sy = node.Y - _scroll + _viewTop;
            if (sy + node.H < _viewTop || sy > _viewBottom) continue;
            if (node.Click != null)
                _scrollHits.Add((new RectangleF(0f, node.Y, w, node.H), node.Click));
            node.Draw?.Invoke(g, sy);
        }
        g.Restore(clip);

        foreach (Control c in Controls)
            if (!ReferenceEquals(c, _github) && !ReferenceEquals(c, _tgChannel) &&
                !ReferenceEquals(c, _tgMessage) && !_placed.Contains(c))
                c.Visible = false;

        PaintScrollbar(g);
        PaintDropdown(g);
        // Opaque band under the footer pills, same reason as the header band.
        using (var b = new SolidBrush(BackColor))
            g.FillRectangle(b, 0f, _viewBottom, w, Height - _viewBottom);

        // Footer, top-down like the Android drawer: GITHUB pill first, then
        // the Telegram pair under it.
        const int rowH = 40;
        const int pairH = 46;
        const int versionH = 16;
        const int gap = 10;
        const int gapAbove = 8;
        const int gapVersion = 8;
        const int pad = 20;
        const int bottom = 12;
        var githubY = Height - bottom - versionH - gapVersion - pairH - gapAbove - rowH;
        _github.SetBounds(pad, githubY, w - pad * 2, rowH);

        var pairY = githubY + rowH + gapAbove;
        var pairW = (w - pad * 2 - gap) / 2;
        _tgChannel.SetBounds(pad, pairY, pairW, pairH);
        _tgMessage.SetBounds(pad + pairW + gap, pairY, pairW, pairH);

        var versionY = pairY + pairH + gapVersion;
        using (var b = new SolidBrush(Color.FromArgb(204, DeltaTorTheme.Muted)))
            DrawUtil.DrawSpacedCentered(g, VersionText, _fLabelReg, b,
                new RectangleF(pad, versionY, w - pad * 2, versionH), 0.8f);
    }

    /// <summary>Height the footer occupies, measured from the bottom:
    /// 4 gap + GITHUB 40 + 8 + Telegram 46 + 8 + Version 16 + 12 bottom.</summary>
    private const int FooterH = 4 + 40 + 8 + 46 + 8 + 16 + 12;

    /// <summary>Build the node list from live state; called only when dirty,
    /// never on a scroll frame.</summary>
    private void Rebuild()
    {
        _dirty = false;
        var flow = new Flow(Width);
        BuildChain(flow);
        BuildLocation(flow);
        flow.Add(1f, (g, sy) => PaintGradientLine(g, sy, Width));
        BuildAdvanced(flow);
        // LazyColumn(contentPadding = PaddingValues(bottom = 20.dp)).
        flow.Add(20f, null);

        _nodes.Clear();
        _nodes.AddRange(flow.Nodes);
        _contentH = flow.Y;

        // The clamp runs against the real height right here: no rubber band
        // from last frame's measurement.
        _scroll = Math.Clamp(_scroll, 0f, MaxScroll);
    }

    /// <summary>Fixed header (ControlDrawer's Row + DividerLine): CONTROLS,
    /// the one-line subtitle and the 36dp close box. Sets the viewport bounds
    /// everything else uses.</summary>
    private void PaintHeader(Graphics g)
    {
        var w = Width;
        const float padStart = 20f;
        const float padEnd = 16f;
        const float padTop = 18f;
        const float padBottom = 16f;
        const float box = 36f;

        var colH = _headerTitleLineH + 3f + _headerSubLineH;
        var rowH = Math.Max(box, colH);
        var bottom = padTop + rowH + padBottom;

        // Opaque background only (same color as the drawer): content is
        // clipped below _viewTop anyway; this just protects partial repaints.
        using (var b = new SolidBrush(BackColor))
            g.FillRectangle(b, 0f, 0f, w, bottom + 1f);

        using (var b = new SolidBrush(DeltaTorTheme.Text))
            DrawUtil.DrawSpaced(g, "CONTROLS", _fHeaderTitle, b,
                padStart, padTop, w - padStart - padEnd - box - 12f, 2.4f);

        using (var b = new SolidBrush(DeltaTorTheme.Muted))
            DrawUtil.DrawSpaced(g, "Everything here applies on the next connect",
                DeltaTorTheme.Small, b, padStart, padTop + _headerTitleLineH + 3f,
                w - padStart - padEnd - box - 12f, 0.2f);

        // 36dp close box: Surface tile, BorderLight hairline, radius 12.
        var close = new RectangleF(
            w - padEnd - box, padTop + (rowH - box) / 2f, box, box);
        var tile = new RectangleF(close.X + 0.5f, close.Y + 0.5f, box - 1f, box - 1f);
        using (var path = DrawUtil.RoundedRect(tile, 12f))
        {
            using (var fill = new SolidBrush(DeltaTorTheme.Surface))
                g.FillPath(fill, path);
            using var pen = new Pen(DeltaTorTheme.BorderLight);
            g.DrawPath(pen, path);
        }
        Icons.Close(g, new RectangleF(
            close.X + (box - 13f) / 2f, close.Y + (box - 13f) / 2f, 13f, 13f),
            DeltaTorTheme.Text);
        _fixedHits.Add((close, Close));

        PaintGradientLine(g, bottom, w);
        _viewTop = bottom + 1f;
        _viewBottom = Height - FooterH;
    }

    /// <summary>Thin rounded thumb on the right edge while content overflows.</summary>
    private void PaintScrollbar(Graphics g)
    {
        var max = MaxScroll;
        if (max <= 1f) return;
        var viewH = _viewBottom - _viewTop;
        if (viewH <= 0f || _contentH <= 0f) return;
        var thumbH = Math.Max(28f, viewH * viewH / _contentH);
        var t = Math.Clamp(_scroll / max, 0f, 1f);
        var y = _viewTop + 3f + t * (viewH - 6f - thumbH);
        var rect = new RectangleF(Width - 7f, y, 3f, thumbH);
        using var path = DrawUtil.RoundedRect(rect, 1.5f);
        using var fill = new SolidBrush(Color.FromArgb(120, DeltaTorTheme.BorderLight));
        g.FillPath(fill, path);
    }

    private static void PaintGradientLine(Graphics g, float y, float w) =>
        PaintGradientRule(g, 0f, y, w);

    /// <summary>DividerLine (MainActivity 4144) over an arbitrary span: inside a
    /// card it covers the content width, not the whole drawer.</summary>
    private static void PaintGradientRule(Graphics g, float x, float y, float w)
    {
        using var brush = new LinearGradientBrush(
            new RectangleF(x, y, 10f, 1f), Color.Transparent, Color.Transparent, 0f);
        brush.InterpolationColors = new ColorBlend(3)
        {
            Positions = new[] { 0f, 0.5f, 1f },
            Colors = new[] { Color.Transparent, DeltaTorTheme.Border, Color.Transparent }
        };
        g.FillRectangle(brush, x, y, w, 1f);
    }

    // ---- shared layout helpers ---------------------------------------------

    /// <summary>Word-wrapped size of a block; layout-time, no Graphics needed.</summary>
    private static Size Wrap(string text, Font font, float w) =>
        TextRenderer.MeasureText(text, font,
            new Size(Math.Max(1, (int)w), int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPadding);

    /// <summary>Draw a block previously sized by Wrap, at screen coordinates.</summary>
    private static void DrawWrap(Graphics g, string text, Font font, Color color,
        float x, float y, Size size) =>
        TextRenderer.DrawText(g, text, font,
            new Rectangle((int)x, (int)y, size.Width + 2, size.Height), color,
            TextFormatFlags.WordBreak | TextFormatFlags.NoPadding |
            TextFormatFlags.PreserveGraphicsClipping);

    /// <summary>Position a child control for the node that owns it. Children
    /// draw above the painted sheet, so one used to be shown only when it lay
    /// fully inside the viewport — which made a switch blink out of existence
    /// while its row scrolled through an edge. Now a meaningful slice is
    /// enough: the control keeps its full size and is cropped by its region,
    /// so it can never spill over the header, the footer pill or the dropdown.</summary>
    private void PlaceChild(Control c, RectangleF screenRect)
    {
        var view = new RectangleF(0f, _viewTop, Width, _viewBottom - _viewTop);
        var vis = RectangleF.Intersect(screenRect, view);
        if (_drop != null || vis.Height < 8f)
        {
            c.Visible = false;
            return;
        }
        c.SetBounds((int)screenRect.X, (int)screenRect.Y,
            (int)screenRect.Width, (int)screenRect.Height);
        if (vis.Height < screenRect.Height - 0.5f)
        {
            c.Region?.Dispose();
            c.Region = new Region(new Rectangle(0,
                Math.Max(0, (int)(vis.Top - screenRect.Top)),
                c.Width, Math.Max(1, (int)vis.Height)));
        }
        else if (c.Region != null)
        {
            c.Region.Dispose();
            c.Region = null;
        }
        c.Visible = true;
        _placed.Add(c);
    }

    /// <summary>DrawerSection (MainActivity 1038): letter-spaced title,
    /// summary under it, SHOW/HIDE and a rotating chevron; the whole row
    /// toggles the section.</summary>
    private void AddSectionHeader(
        Flow flow, string title, string summary, bool expanded, Action onClick)
    {
        var w = flow.W;
        // DrawerSection: padding start/end 20, top 18, bottom 12; title + 4 +
        // summary; Spacer 12, SHOW/HIDE, Spacer 8, 12dp chevron.
        var h = 18f + _sectionLineH + 4f + _summaryLineH + 12f;
        var action = expanded ? "HIDE" : "SHOW";
        var aw = DrawUtil.SpacedWidth(action, _fLabel, 1.2f);
        var textMaxW = w - 20f - 20f - 12f - aw - 8f - 12f;
        flow.Add(h, (g, sy) =>
        {
            using (var b = new SolidBrush(DeltaTorTheme.Text))
                DrawUtil.DrawSpaced(g, title, _fSection, b, 20f, sy + 18f,
                    textMaxW, 2f);

            // The summary may lead with a flag emoji; draw that as an image
            // (the emoji font is not guaranteed on Windows) and shift the
            // text over, keeping the emoji as fallback if no file ships.
            var sumX = 20f;
            var sumText = summary;
            var sumY = sy + 18f + _sectionLineH + 4f;
            var probe = summary;
            if (UiHelpers.TrySplitFlag(ref probe, out var flagCode))
            {
                var drew = flagCode == "--";
                if (drew)
                    Icons.Globe(g, new RectangleF(sumX + 1f,
                        sumY + (_summaryLineH - 13f) / 2f, 13f, 13f),
                        DeltaTorTheme.Muted);
                else
                    drew = UiHelpers.DrawFlag(g, flagCode, sumX,
                        sumY + (_summaryLineH - 12f) / 2f, 16f);
                if (drew) sumText = probe;
            }
            using (var b = new SolidBrush(DeltaTorTheme.Muted))
                DrawUtil.DrawSpaced(g, sumText, _fSummary, b, sumX,
                    sumY, textMaxW, 0.2f);

            // Compose centers the action and chevron on the Row's content
            // (top 18 through bottom 12), not on the padded total height.
            var midY = sy + 18f + (_sectionLineH + 4f + _summaryLineH) / 2f;
            var chev = new RectangleF(w - 20f - 12f, midY - 6f, 12f, 12f);
            using (var b = new SolidBrush(
                expanded ? DeltaTorTheme.AccentLight : DeltaTorTheme.Muted))
                DrawUtil.DrawSpaced(g, action, _fLabel, b,
                    chev.X - 8f - aw, midY - _labelLineH / 2f, aw + 2f, 1.2f);
            Icons.Chevron(g, chev, DeltaTorTheme.AccentLight, expanded ? 180f : 0f);
        }, onClick);
    }

    // ---- dropdown overlay ---------------------------------------------------

    private void PaintDropdown(Graphics g)
    {
        if (_drop == null) return;
        var d = _drop;
        const float rowH = 30f;
        var panelH = rowH * d.Options.Count + 8f;
        var triggerBottom = d.Trigger.Bottom - _scroll + _viewTop;
        var panelY = Math.Max(_viewTop + 4f,
            Math.Min(triggerBottom + 2f, _viewBottom - panelH - 4f));
        var panel = new RectangleF(d.Trigger.X, panelY, d.Trigger.Width, panelH);
        d.Rows.Clear();

        using (var path = DrawUtil.RoundedRect(panel, 8f))
        {
            using var fill = new SolidBrush(DeltaTorTheme.SurfaceAlt);
            g.FillPath(fill, path);
            using var pen = new Pen(DeltaTorTheme.BorderLight);
            g.DrawPath(pen, path);
        }

        var ry = panel.Y + 4f;
        foreach (var (value, label) in d.Options)
        {
            var rect = new RectangleF(panel.X + 4f, ry, panel.Width - 8f, rowH);
            var selected = value == d.Value;
            if (selected)
            {
                using var path = DrawUtil.RoundedRect(rect, 6f);
                using var fill = new SolidBrush(Color.FromArgb(31, DeltaTorTheme.Accent));
                g.FillPath(fill, path);
            }
            using (var b = new SolidBrush(
                selected ? DeltaTorTheme.AccentLight : DeltaTorTheme.Text))
                DrawUtil.DrawSpaced(g, label, selected ? _fBodyBold : _fBody, b,
                    rect.X + 10f, rect.Y + (rowH - _bodyLineH) / 2f,
                    rect.Width - 20f, 0.2f);
            d.Rows.Add((rect, value));
            ry += rowH;
        }
    }

    private void OpenDrop(
        RectangleF trigger, List<(string Value, string Label)> options,
        string value, Action<string> onSelect)
    {
        _drop = new Drop
        {
            Options = options,
            Trigger = trigger,
            Value = value,
            OnSelect = onSelect
        };
        Invalidate();
    }
}
