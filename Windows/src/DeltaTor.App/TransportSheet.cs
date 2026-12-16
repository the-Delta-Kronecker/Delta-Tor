using System.Drawing.Drawing2D;
using DeltaTor.App.Controls;
using DeltaTor.Core;

namespace DeltaTor.App;

/// <summary>
/// Transport mode sheet (Android TransportSheet, MainActivity 2509): modal bottom
/// sheet anchored flush to the bottom of the main window. Shows the 11 transport
/// modes with their colour dots and descriptions. Clicking a row picks the mode.
/// Owner-drawn end to end.
/// </summary>
public sealed class TransportSheet : Form
{
    private const int Pad = 20;
    private const int HandleY = 8;
    private const int HandleW = 36;
    private const int HandleH = 4;
    private const int HeaderY = 22;
    private const int ListHeight = 380;
    private const int BottomPad = 24;
    private const int MaxWidth = 480;
    private const int MinWidth = 360;

    /// <summary>Current transport mode (for selection highlight).</summary>
    public string CurrentMode { get; set; } = "";

    /// <summary>Set when a row is picked; the caller reads this.</summary>
    public string PickedMode { get; private set; } = "";

    private readonly Font _titleFont =
        new(DeltaTorTheme.FontFamilyName, 10f, FontStyle.Bold);
    private readonly Font _subFont =
        new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.SmallPt, FontStyle.Regular);
    private readonly Font _nameFont =
        new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Regular);
    private readonly Font _descFont =
        new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Regular);
    private readonly Font _capFont =
        new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.CaptionPt, FontStyle.Bold);

    private readonly int _titleH;
    private readonly int _subH;
    private readonly int _nameH;
    private readonly int _descH;
    private readonly int _headerH;
    private int _w = 440;
    private int _listTop;

    private float _scroll;
    private float _contentH;

    // Layout, rebuilt on every tick: the sheet is opened for a moment and the
    // probe results land while it is up.
    private readonly List<Node> _nodes = new();
    private RectangleF _closeRect;

    private sealed record Node(float Y, float H, string Value, string Label, string Description, Color DotColor, bool Selected);

    public TransportSheet()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        KeyPreview = true;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.FromArgb(0xFF, 0x14, 0x17, 0x1F); // ModalBottomSheet containerColor
        DoubleBuffered = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

        _titleH = TextRenderer.MeasureText("A", _titleFont).Height;
        _subH = TextRenderer.MeasureText("A", _subFont).Height;
        _nameH = TextRenderer.MeasureText("A", _nameFont).Height;
        _descH = TextRenderer.MeasureText("A", _descFont).Height;
        _headerH = _titleH + 4 + _subH;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Drop the system frame and its own corner rounding, so this sheet's
        // rounded path is the only outline (see CardChrome).
        CardChrome.Apply(Handle);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var owner = Owner;
        _w = owner is null
            ? 440
            : Math.Clamp(owner.ClientSize.Width - 24, MinWidth, MaxWidth);
        Width = _w;
        _listTop = HeaderY + _headerH + 10;
        Height = _listTop + ListHeight + BottomPad;

        if (owner is not null)
        {
            var client = owner.RectangleToScreen(owner.ClientRectangle);
            Location = new Point(
                client.Left + (client.Width - Width) / 2,
                client.Bottom - Height);
        }

        // Only Windows 10 needs a clip region; on Windows 11 DWM rounds the
        // window itself (see CardChrome) and a region would just add an aliased
        // edge on top of the smooth one.
        if (CardChrome.UseRegionClip)
        {
            using var path = DrawUtil.RoundedRect(
                new RectangleF(0f, 0f, Width, Height), 8f);
            Region = new Region(path);
        }

        Rebuild();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _titleFont.Dispose();
            _subFont.Dispose();
            _nameFont.Dispose();
            _descFont.Dispose();
            _capFont.Dispose();
        }
        base.Dispose(disposing);
    }

    // ---- layout -------------------------------------------------------------

    private float ListBottom => _listTop + ListHeight;

    private void Rebuild()
    {
        _nodes.Clear();

        var modes = DrawerPanel.GetTransportModes(); // Use the same list as the drawer
        var y = 0f;
        foreach (var (value, label) in modes)
        {
            var (desc, dotColor) = GetModeInfo(value);
            var selected = value == CurrentMode;
            _nodes.Add(new Node(y, RowHeight(), value, label, desc, dotColor, selected));
            y += RowHeight();
        }
        _contentH = y;
        _scroll = Math.Clamp(_scroll, 0f, Math.Max(0f, _contentH - ListHeight));
    }

    private static float RowHeight() =>
        12f + _nameH + 4f + _descH + 12f;

    private static (string Description, Color DotColor) GetModeInfo(string mode)
    {
        return mode switch
        {
            ParallelTorManager.TransportAuto =>
            (
                "Starts the transports ticked under AUTO RACERS one at a time, ten seconds apart, and keeps the first that reaches 100%.",
                DeltaTorTheme.Accent
            ),
            ParallelTorManager.TransportFresh =>
            (
                "Every 72-hour collector list in one go: vanilla, obfs4 and webtunnel, IPv4 and IPv6, merged into a single list.",
                DeltaTorTheme.Green
            ),
            ParallelTorManager.TransportCombined =>
            (
                "Every bridge except Fresh: the vanilla, obfs4 and webtunnel lists merged into a single list.",
                DeltaTorTheme.Amber
            ),
            ParallelTorManager.TransportVanilla =>
            (
                "Plain bridges, no pluggable transport.",
                DeltaTorTheme.Accent
            ),
            ParallelTorManager.TransportObfs4 =>
            (
                "obfs4 only, via lyrebird.",
                DeltaTorTheme.Green
            ),
            ParallelTorManager.TransportWebtunnel =>
            (
                "webtunnel only, via lyrebird. Needs IPv6.",
                DeltaTorTheme.Amber
            ),
            ParallelTorManager.TransportSnowflake =>
            (
                "Snowflake only, via lyrebird. Uses the bundled two bridges.",
                DeltaTorTheme.AccentSoft
            ),
            ParallelTorManager.TransportMeekLite =>
            (
                "Meek Lite only, via lyrebird. Domain-fronted HTTP through a CDN.",
                DeltaTorTheme.Amber
            ),
            ParallelTorManager.TransportDnstt =>
            (
                "dnstt only: a DNS tunnel client runs in-process and Tor connects through it. Slower, but hard to block.",
                DeltaTorTheme.Green
            ),
            ParallelTorManager.TransportDirect =>
            (
                "No bridges at all — connects straight to a guard.",
                DeltaTorTheme.Muted
            ),
            _ =>
            (
                "Uses only the bridge lines you paste below.",
                DeltaTorTheme.Red
            )
        };
    }

    // ---- input --------------------------------------------------------------

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        var max = Math.Max(0f, _contentH - ListHeight);
        if (max <= 0f) return;
        _scroll = Math.Clamp(_scroll - e.Delta / 120f * 60f, 0f, max);
        Invalidate();
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button != MouseButtons.Left) return;

        if (_closeRect.Contains(e.Location))
        {
            DialogResult = DialogResult.Cancel;
            Close();
            return;
        }

        // Scroll-region hits are content coordinates; convert once here.
        if (e.Y < _listTop || e.Y >= ListBottom) return;
        var cy = e.Y - _listTop + _scroll;
        foreach (var node in _nodes)
        {
            if (cy < node.Y || cy >= node.Y + node.H) continue;
            PickedMode = node.Value;
            DialogResult = DialogResult.OK;
            Close();
            return;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode != Keys.Escape) return;
        DialogResult = DialogResult.Cancel;
        Close();
    }

    // ---- painting -----------------------------------------------------------

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        // The corners are Windows' job on Windows 11 (CardChrome asks DWM to
        // round the window and draw the border), so the card is a plain
        // rectangle there. Clipping to a region instead would cut the curve into
        // 1-bit stair steps — a mask has no anti-aliasing — which is the jagged
        // edge this replaced. Only Windows 10, which cannot round a window, falls
        // back to painting and clipping the rounded shape itself.
        if (CardChrome.UseRegionClip)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var full = new RectangleF(0f, 0f, Width, Height);
            using (var path = DrawUtil.RoundedRect(full, 8f))
            using (var fill = new SolidBrush(BackColor))
                g.FillPath(fill, path);
            using (var stroke = DrawUtil.RoundedRect(
                new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f), 8f))
            using (var pen = new Pen(DeltaTorTheme.BorderLight))
                g.DrawPath(pen, stroke);
        }
        else
        {
            using var fill = new SolidBrush(BackColor);
            g.FillRectangle(fill, 0, 0, Width, Height);
        }

        // Drag handle (ModalBottomSheet's handle): a short rounded bar.
        using (var path = DrawUtil.RoundedRect(
            new RectangleF((Width - HandleW) / 2f, HandleY, HandleW, HandleH), HandleH / 2f))
        {
            using var fill = new SolidBrush(Color.FromArgb(0x44, DeltaTorTheme.BorderLight));
            g.FillPath(fill, path);
        }

        DrawHeader(g);
        DrawBody(g);
    }

    private void DrawHeader(Graphics g)
    {
        // Close affordance (the Windows stand-in for a swipe-down): a small ✕
        // at the top-right, on the handle row.
        _closeRect = new RectangleF(Width - Pad - 16f, 2f, 16f, 16f);
        Icons.Close(g, _closeRect, DeltaTorTheme.Muted);

        using (var brush = new SolidBrush(DeltaTorTheme.Text))
            DrawUtil.DrawSpaced(g, "TRANSPORT", _titleFont, brush,
                Pad, HeaderY, Width - Pad * 2f - 60f, 1.6f);

        var subtitle = "Pick the transport for the next connect";
        using (var brush = new SolidBrush(DeltaTorTheme.Muted))
            DrawUtil.DrawSpaced(g, subtitle, _subFont, brush,
                Pad, HeaderY + _titleH + 4f, Width - Pad * 2f, 0f);
    }

    private void DrawBody(Graphics g)
    {
        var saved = g.Save();
        g.SetClip(new Rectangle(0, _listTop, Width, ListHeight));

        if (_nodes.Count == 0)
        {
            g.Restore(saved);
            return;
        }

        g.TranslateTransform(0f, _listTop - _scroll);
        foreach (var node in _nodes)
        {
            DrawRow(g, node);
        }
        g.Restore(saved);
    }

    private void DrawRow(Graphics g, Node node)
    {
        var rowY = node.Y;
        var x = (float)Pad;
        var rowW = Width - Pad * 2f;

        // Selected row: the accent wash and hairline Android draws behind the
        // active mode, so the sheet says what is in force right now.
        if (node.Selected)
        {
            using (var wash = new SolidBrush(Color.FromArgb(0x2E, DeltaTorTheme.Accent)))
                g.FillRectangle(wash, x, rowY, rowW, node.H);
            using (var edge = new Pen(DeltaTorTheme.Accent))
                g.DrawRectangle(edge, x, rowY, rowW - 1f, node.H - 1f);
        }

        // Coloured dot (7dp in Android)
        var dotX = x + 12f;
        var dotY = rowY + (node.H - 7f) / 2f;
        using (var dotPath = DrawUtil.RoundedRect(new RectangleF(dotX, dotY, 7f, 7f), 3.5f))
        using (var dotBrush = new SolidBrush(node.DotColor))
            g.FillPath(dotBrush, dotPath);

        // Label
        var nameX = dotX + 7f + 10f;
        using (var brush = new SolidBrush(node.Selected ? DeltaTorTheme.AccentLight : DeltaTorTheme.Text))
            DrawUtil.DrawSpaced(g, node.Label, _nameFont, brush,
                nameX, rowY + 12f, rowW - nameX - 40f, 1.2f);

        // Description
        using (var brush = new SolidBrush(DeltaTorTheme.Muted))
            DrawUtil.DrawSpaced(g, node.Description, _descFont, brush,
                nameX, rowY + 12f + _nameH + 4f, rowW - nameX - 12f, 1.1f);

        // Checkmark on the active mode (the ✓ Android puts at the row's end).
        if (node.Selected)
        {
            using (var brush = new SolidBrush(DeltaTorTheme.AccentLight))
                DrawUtil.DrawSpaced(g, "\u2713", _nameFont, brush,
                    Width - Pad - 20f, rowY + 12f, 20f, 0f);
        }

        // Hairline separator (except last)
        if (node != _nodes[^1])
        {
            using var b = new SolidBrush(DeltaTorTheme.Border);
            g.FillRectangle(b, x, rowY + node.H - 0.5f, rowW, 0.5f);
        }
    }
}