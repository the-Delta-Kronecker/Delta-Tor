using System.Drawing.Drawing2D;
using DeltaTor.App.Controls;

namespace DeltaTor.App;

/// <summary>
/// Transport mode sheet (Android TransportSheet, MainActivity 2509): a modal
/// bottom sheet with a small gap under the main window. The 11 transport
/// modes, centered labels, a check on the active one. Clicking a row picks
/// the mode. Owner-drawn end to end.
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
    // Small gap between the sheet and the window's bottom edge (Android parity).
    private const int BottomGap = 12;

    /// <summary>Current transport mode (for selection highlight).</summary>
    public string CurrentMode { get; set; } = "";

    /// <summary>Set when a row is picked; the caller reads this.</summary>
    public string PickedMode { get; private set; } = "";

    // labelLarge (14sp) with 1.6 tracking; this title used to be a 10f label,
    // a size the Android sheet never uses.
    private readonly Font _titleFont =
        new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Bold);
    // labelSmall (10sp bold), the Muted subtitle under the title.
    private readonly Font _subFont =
        new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.CaptionPt, FontStyle.Bold);
    private readonly Font _nameFont =
        new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Regular);
    private readonly Font _nameBoldFont =
        new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.BodyPt, FontStyle.Bold);
    private readonly Font _capFont =
        new(DeltaTorTheme.FontFamilyName, DeltaTorTheme.CaptionPt, FontStyle.Bold);

    private readonly int _titleH;
    private readonly int _subH;
    private readonly int _nameH;
    private readonly int _headerH;
    private int _w = 440;
    private int _listTop;

    private float _scroll;
    private float _contentH;

    // Layout, rebuilt on every tick: the sheet is opened for a moment and the
    // probe results land while it is up.
    private readonly List<Node> _nodes = new();
    private RectangleF _closeRect;

    private sealed record Node(float Y, float H, string Value, string Label, bool Selected);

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
                client.Bottom - Height - BottomGap);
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
            _nameBoldFont.Dispose();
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
        for (var i = 0; i < modes.Length; i++)
        {
            var (value, label) = modes[i];
            _nodes.Add(new Node(y, RowHeightPx, value, label, value == CurrentMode));
            // Each non-last row is followed by its own 1dp DividerLine
            // (a sibling of the Row in Android, not inside it).
            y += RowHeightPx + (i < modes.Length - 1 ? 1f : 0f);
        }
        _contentH = y;
        _scroll = Math.Clamp(_scroll, 0f, Math.Max(0f, _contentH - ListHeight));
    }

    // Android: 14dp vertical padding above and below a bodyMedium line
    // (lineHeight 20sp), so a row is 48dp tall.
    private const float RowHeightPx = 48f;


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
        // Close affordance (the Windows stand-in for a swipe-down): the same
        // 36dp Surface tile with a BorderLight hairline and 12dp radius the
        // drawer uses, centred in the header row at the right.
        const float box = 36f;
        _closeRect = new RectangleF(
            Width - Pad - box, HeaderY + (_headerH - box) / 2f, box, box);
        var tile = new RectangleF(
            _closeRect.X + 0.5f, _closeRect.Y + 0.5f, box - 1f, box - 1f);
        using (var path = DrawUtil.RoundedRect(tile, 12f))
        {
            using var fill = new SolidBrush(DeltaTorTheme.Surface);
            g.FillPath(fill, path);
            using var pen = new Pen(DeltaTorTheme.BorderLight);
            g.DrawPath(pen, path);
        }
        Icons.Close(g, new RectangleF(
            _closeRect.X + (box - 13f) / 2f,
            _closeRect.Y + (box - 13f) / 2f, 13f, 13f),
            DeltaTorTheme.Text);

        var textW = Width - Pad * 2f - box - 12f;
        using (var brush = new SolidBrush(DeltaTorTheme.Text))
            DrawUtil.DrawSpaced(g, "TRANSPORT", _titleFont, brush,
                Pad, HeaderY, textW, 1.6f);

        var subtitle = "Pick how Tor connects. Auto tries transports one by one.";
        using (var brush = new SolidBrush(DeltaTorTheme.Muted))
            DrawUtil.DrawSpaced(g, subtitle, _subFont, brush,
                Pad, HeaderY + _titleH + 4f, textW, 0f);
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

        // Row background (Android): Surface for a normal row, an accent wash
        // with 1px Accent border for the active one.
        bool isFirst = node == _nodes[0];
        bool isLast = node == _nodes[^1];
        // Android rounds only the list's outer corners: 12dp on the first
        // row's top and the last row's bottom, square everywhere between.
        using (var rowPath = RowPath(new RectangleF(x, rowY, rowW, node.H), 12f,
                   isFirst, isLast))
        {
            if (node.Selected)
            {
                using (var wash = new SolidBrush(Color.FromArgb(0x2E, DeltaTorTheme.Accent)))
                    g.FillPath(wash, rowPath);
            }
            else
            {
                using (var fill = new SolidBrush(DeltaTorTheme.Surface))
                    g.FillPath(fill, rowPath);
            }
        }

        if (node.Selected)
        {
            using var edgePath = RowPath(
                new RectangleF(x + 0.5f, rowY + 0.5f, rowW - 1f, node.H - 1f), 12f,
                isFirst, isLast);
            using var edge = new Pen(DeltaTorTheme.Accent);
            g.DrawPath(edge, edgePath);
        }

        // Left-aligned label (Android: Modifier.weight(1f) on Text in a Row).
        // 16dp horizontal padding on both sides, vertically centered.
        const int labelPadX = 16;
        const int checkmarkW = 20;  // the ✓ box is 20dp in Android
        var labelX = x + labelPadX;
        var labelW = node.Selected
            ? rowW - labelPadX - checkmarkW - labelPadX
            : rowW - labelPadX * 2;
        using var labelBrush = new SolidBrush(
            node.Selected ? DeltaTorTheme.AccentLight : DeltaTorTheme.Text);
        // The active mode is bold in Android (fontWeight = Bold).
        DrawUtil.DrawSpaced(g, node.Label, node.Selected ? _nameBoldFont : _nameFont, labelBrush,
            labelX, rowY + (node.H - _nameH) / 2f, labelW, 0f);

        // Checkmark on the active mode (the ✓ Android puts at the row's end,
        // inside the row's own 16dp padding).
        if (node.Selected)
        {
            using var checkBrush = new SolidBrush(DeltaTorTheme.AccentLight);
            DrawUtil.DrawSpaced(g, "\u2713", _nameFont, checkBrush,
                x + rowW - labelPadX - checkmarkW, rowY + (node.H - _nameH) / 2f,
                checkmarkW, 0f);
        }

        // Divider (Android DividerLine): 1px horizontal gradient
        // transparent → Border → transparent.
        if (node != _nodes[^1])
        {
            var divY = rowY + node.H;
            using var divBrush = new System.Drawing.Drawing2D.LinearGradientBrush(
                new RectangleF(x, divY, rowW, 1f),
                Color.Transparent, Color.Transparent, 0f);
            divBrush.InterpolationColors = new System.Drawing.Drawing2D.ColorBlend(3)
            {
                Positions = new[] { 0f, 0.5f, 1f },
                Colors = new[] { Color.Transparent, DeltaTorTheme.Border, Color.Transparent }
            };
            g.FillRectangle(divBrush, x, divY, rowW, 1f);
        }
    }

    /// <summary>A rectangle whose top and/or bottom corners are rounded, for the
    /// list's first and last rows (Compose's per-corner RoundedCornerShape).</summary>
    private static GraphicsPath RowPath(
        RectangleF r, float radius, bool roundTop, bool roundBottom)
    {
        var path = new GraphicsPath();
        var d = Math.Min(radius, Math.Min(r.Width, r.Height) / 2f);
        if (d <= 0f)
        {
            path.AddRectangle(r);
            return path;
        }

        if (roundTop)
        {
            path.AddArc(r.X, r.Y, d * 2f, d * 2f, 180f, 90f);
            path.AddArc(r.Right - d * 2f, r.Y, d * 2f, d * 2f, 270f, 90f);
        }
        else
        {
            path.AddLine(r.X, r.Y, r.Right, r.Y);
        }

        if (roundBottom)
        {
            path.AddArc(r.Right - d * 2f, r.Bottom - d * 2f, d * 2f, d * 2f, 0f, 90f);
            path.AddArc(r.X, r.Bottom - d * 2f, d * 2f, d * 2f, 90f, 90f);
        }
        else
        {
            path.AddLine(r.Right, r.Bottom, r.X, r.Bottom);
        }

        path.CloseFigure();
        return path;
    }
}