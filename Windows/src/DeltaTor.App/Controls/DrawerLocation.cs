using DeltaTor.Core;

namespace DeltaTor.App.Controls;

/// <summary>
/// The LOCATION half of the drawer's flow: the section header with the live
/// selection summary, the amber caution card, the "Any location" row, and
/// the country directory split into the capacity head and the rest of the
/// world. Every builder measures at layout time (cached font metrics and
/// TextRenderer wraps) and returns a node whose draw closure only paints —
/// rows outside the viewport are skipped by the core loop before any of
/// this runs.
/// </summary>
public sealed partial class DrawerPanel
{
    private const int PickerTop = 25; // EXIT_PICKER_TOP (MainActivity 499)

    private bool _showCountries;
    private bool _showAllCountries;
    private readonly HashSet<string> _selected = new(StringComparer.Ordinal);

    private IReadOnlyList<ExitCountry> _directory = Array.Empty<ExitCountry>();
    private int _dirCapCount = -1;

    private void BuildLocation(Flow flow)
    {
        _selected.Clear();
        foreach (var c in ExitNodes.Codes) _selected.Add(c);
        var selection = SelectionSummary();

        AddSectionHeader(flow, "LOCATION", selection, _showCountries,
            () =>
            {
                _showCountries = !_showCountries;
                MarkDirty();
                Invalidate();
            });
        if (!_showCountries) return;

        AddFastExitsCard(flow);
        if (FastExits.Enabled)
        {
            AddFastExitsNote(flow);
            return;
        }

        var canClear = ExitNodes.Codes.Count > 0;
        AddWarnCard(flow, canClear,
            () =>
            {
                ExitNodes.Clear();
                MarkDirty();
                Invalidate();
            });

        var directory = Directory();
        AddCountryRow(flow, "🌐", "Any location · default", "--",
            _selected.Count == 0, 0, 0,
            () =>
            {
                ExitNodes.Clear();
                MarkDirty();
                Invalidate();
            }, last: directory.Count == 0);

        if (directory.Count == 0)
        {
            AddLoading(flow);
            return;
        }

        void Row(ExitCountry c, int exits, double share, bool last) =>
            AddCountryRow(flow, UiHelpers.FlagEmoji(c.Code), c.Name, c.Code,
                _selected.Contains(c.Code), exits, share,
                () =>
                {
                    ExitNodes.Toggle(c.Code, c.Name);
                    MarkDirty();
                    Invalidate();
                }, last);

        var capacity = ExitCapacityIndex.ByCountry;
        if (capacity.Count == 0)
        {
            // No exit data yet: the alphabetical directory in one group —
            // an empty picker until a background table arrives would read
            // as broken.
            AddGroupHeader(flow, "COUNTRIES", "EXIT DATA NOT LOADED", true, null);
            for (var i = 0; i < directory.Count; i++)
                Row(directory[i], 0, 0, i == directory.Count - 1);
            return;
        }

        var withExits = directory.Take(PickerTop).ToList();
        var without = directory.Skip(withExits.Count).ToList();

        if (withExits.Count > 0)
        {
            AddGroupHeader(flow,
                "COUNTRIES WITH THE MOST EXIT BANDWIDTH",
                $"TOP {withExits.Count} OF {directory.Count}", false, null);
        }

        for (var i = 0; i < withExits.Count; i++)
        {
            var c = withExits[i];
            capacity.TryGetValue(c.Code, out var cap);
            Row(c, cap?.Exits ?? 0, cap?.Weight ?? 0,
                without.Count == 0 && i == withExits.Count - 1);
        }

        if (without.Count > 0)
        {
            // A country picked before the relay data arrived lives in this
            // group and nowhere else, so the group opens itself rather than
            // hiding the selection.
            var holdsSelection = without.Any(c => _selected.Contains(c.Code));
            AddGroupHeader(flow,
                "REST OF WORLD · MOST HAVE NO EXIT",
                _showAllCountries ? "HIDE" : "SHOW ALL", true,
                () =>
                {
                    // Clear a selection that lives in this group before it
                    // collapses, so nothing gets stuck hidden.
                    if (holdsSelection) ExitNodes.Clear();
                    _showAllCountries = !_showAllCountries;
                    MarkDirty();
                    Invalidate();
                });

            if (_showAllCountries || holdsSelection)
            {
                for (var i = 0; i < without.Count; i++)
                    Row(without[i], 0, 0, i == without.Count - 1);
            }
        }
    }

    private void AddFastExitsCard(Flow flow)
    {
        var w = flow.W;
        var x = CardMargin + CardPadX;
        var iw = w - CardMargin * 2f - CardPadX * 2f;
        var top = flow.Y;

        var cy = CardPadY;
        var titleTop = cy;
        cy += 2f + _cardTitleLineH + 2f;

        var status = FastExits.Summary;
        var desc = FastExits.Enabled
            ? $"On. New conflux sets use the shared fast-exit list ({status}) via ConfluxExitFile, so Conflux stays enabled. If none is usable, Tor falls back to normal exits."
            : $"Off. Turn on to make new conflux sets use the shared fast-exit list ({status}).";
        var toggle = MakeToggle(x, iw, cy, "Use fast exits", desc,
            FastExits.Enabled,
            () =>
            {
                FastExits.Enabled = !FastExits.Enabled;
                MarkDirty();
                Invalidate();
            }, true);
        cy += toggle.H;

        var refreshH = 10f + _labelLineH + 10f;
        var refreshLabel = FastExits.IsRefreshing ? "REFRESHING..." : "REFRESH";
        var refreshW = 16f + DrawUtil.SpacedWidth(refreshLabel, _fLabel, 1.2f) + 16f;
        var refreshRel = cy;
        cy += refreshH + 4f;

        var error = FastExits.LastError;
        Size errorSize = default;
        var errorRel = cy;
        if (!string.IsNullOrEmpty(error))
        {
            errorSize = Wrap("Last refresh failed: " + error, _fBody, iw);
            cy += errorSize.Height;
        }

        var cardH = cy + CardPadY;
        flow.Add(cardH + CardGap, (g, sy) =>
        {
            CardBg(g, CardMargin, sy, w - CardMargin * 2f, cardH);
            DrawCardTitle(g, sy + titleTop, x, iw, "FAST EXITS", null, default, null, top + titleTop);
            DrawToggle(g, toggle, x, iw, sy, top);

            var rect = new RectangleF(x, sy + refreshRel, refreshW, refreshH);
            DrawBox(g, rect, true, refreshLabel, DeltaTorTheme.AccentLight);
            _scrollHits.Add((
                new RectangleF(x, top + refreshRel, refreshW, refreshH),
                () =>
                {
                    FastExits.Refresh();
                    MarkDirty();
                    Invalidate();
                }));

            if (!string.IsNullOrEmpty(error))
                DrawWrap(g, "Last refresh failed: " + error, _fBody, DeltaTorTheme.Red,
                    x, sy + errorRel, errorSize);
        });
    }

    private void AddFastExitsNote(Flow flow)
    {
        var w = flow.W;
        var x = CardMargin + CardPadX;
        var iw = w - CardMargin * 2f - CardPadX * 2f;
        const string text =
            "Fast exits override the country picker while enabled. " +
            "Turn the toggle off to choose countries again.";
        var size = Wrap(text, _fBody, iw);
        var cardH = CardPadY + size.Height + CardPadY;
        flow.Add(cardH + CardGap, (g, sy) =>
        {
            CardBg(g, CardMargin, sy, w - CardMargin * 2f, cardH);
            DrawWrap(g, text, _fBody, DeltaTorTheme.Muted, x, sy + CardPadY, size);
        });
    }

    private string SelectionSummary()
    {
        if (FastExits.Enabled)
            return FastExits.Count > 0
                ? $"Fast exits - {FastExits.Count} relays"
                : "Fast exits - no list";
        var codes = ExitNodes.Codes;
        if (codes.Count == 0) return "Any location · default";
        if (codes.Count == 1)
        {
            var only = codes[0];
            var names = ExitNodes.Names;
            return $"{UiHelpers.FlagEmoji(only)}  {(names.TryGetValue(only, out var n) ? n : "")}".Trim();
        }
        return $"{codes.Count} countries selected";
    }

    /// <summary>The picker order (ExitNodes.order, MainActivity 90): capacity
    /// head first, the rest alphabetical. Cached until the capacity table grows.</summary>
    private IReadOnlyList<ExitCountry> Directory()
    {
        var cap = ExitCapacityIndex.ByCountry;
        if (_dirCapCount == cap.Count && _directory.Count > 0) return _directory;
        var all = BridgeCountries.TopSync();
        if (cap.Count == 0)
        {
            _directory = all;
            _dirCapCount = 0;
            return _directory;
        }
        var byCode = all.ToDictionary(c => c.Code, StringComparer.Ordinal);
        var head = cap
            .OrderByDescending(kv => kv.Value.Weight)
            .Select(kv => byCode.TryGetValue(kv.Key, out var c) ? c : null)
            .Where(c => c != null)
            .Cast<ExitCountry>()
            .ToList();
        var rest = all
            .Where(c => !cap.ContainsKey(c.Code))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        _directory = head.Concat(rest).ToList();
        _dirCapCount = cap.Count;
        return _directory;
    }

    // ---- nodes --------------------------------------------------------------

    /// <summary>The amber caution card over the country list (MainActivity 706).</summary>
    private void AddWarnCard(Flow flow, bool canClear, Action onClear)
    {
        var w = flow.W;
        const float marginX = 20f;
        var cardW = w - marginX * 2f;
        var innerX = marginX + 16f;
        var innerW = cardW - 32f;
        var boxX = innerX + 12f;
        var boxW = innerW - 24f;
        var boxRight = innerX + innerW;
        const string paragraph =
            "Picking a country sends your traffic through a relay there. " +
            "It can lower your speed and make the connection less stable.";

        var clearW = canClear ? DrawUtil.SpacedWidth("CLEAR", _fLabel, 1.2f) : 0f;
        // CLEAR carries 10dp horizontal and 3dp vertical padding in Android.
        var clearX = boxRight - 12f - clearW - 10f;
        var labelX = boxX + 16f + 8f;
        var labelMaxW = (canClear ? clearX - 10f : boxRight - 12f) - labelX;

        var headH = Math.Max(16f, _labelLineH + (canClear ? 6f : 0f));
        var paraSize = Wrap(paragraph, _fBody, boxW);
        var boxH = 11f + headH + 6f + paraSize.Height + 11f;
        var cardH = 8f + boxH + 8f;
        var top = flow.Y;

        flow.Add(cardH, (g, sy) =>
        {
            var card = new RectangleF(marginX, sy, cardW, cardH);
            using (var path = DrawUtil.RoundedRect(card, 18f))
            {
                using var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                    card, Color.FromArgb(0xFF, 0x20, 0x24, 0x2F),
                    DeltaTorTheme.Surface, 90f);
                g.FillPath(brush, path);
                using var pen = new Pen(DeltaTorTheme.Border);
                g.DrawPath(pen, path);
            }

            var boxY = sy + 8f;
            var box = new RectangleF(innerX, boxY, innerW, boxH);
            using (var path = DrawUtil.RoundedRect(box, 12f))
            {
                using var fill = new SolidBrush(Color.FromArgb(26, DeltaTorTheme.Amber));
                g.FillPath(fill, path);
            }

            Icons.Warn(g,
                new RectangleF(boxX, boxY + 11f + (headH - 16f) / 2f, 16f, 16f),
                DeltaTorTheme.Amber);
            var labelY = boxY + 11f + (headH - _labelLineH) / 2f;
            using (var b = new SolidBrush(DeltaTorTheme.Amber))
                DrawUtil.DrawSpaced(g, "USE ONLY WHEN NEEDED", _fLabel, b,
                    labelX, labelY, labelMaxW, 1.2f);

            if (canClear)
            {
                var clearY = boxY + 11f + (headH - _labelLineH) / 2f - 3f;
                using (var b = new SolidBrush(DeltaTorTheme.Red))
                    DrawUtil.DrawSpaced(g, "CLEAR", _fLabel, b,
                        clearX, clearY + 3f, clearW + 2f, 1.2f);
                _scrollHits.Add((
                    new RectangleF(clearX - 10f, top + (clearY - sy),
                        clearW + 20f, _labelLineH + 6f),
                    onClear));
            }

            DrawWrap(g, paragraph, _fBody, DeltaTorTheme.Muted,
                boxX, sy + 8f + 11f + headH + 6f, paraSize);
        });
    }

    /// <summary>CountryRow (MainActivity 2798): emoji, name, capacity numbers,
    /// code and the check circle, over a DrawerRow divider.</summary>
    private void AddCountryRow(
        Flow flow, string emoji, string name, string code, bool selected,
        int exits, double share, Action onClick, bool last)
    {
        const float inset = 20f;
        var w = flow.W;
        var blockH = Math.Max(17f, Math.Max(_emojiLineH, _nameLineH));
        var h = 10f + blockH + 10f;

        flow.Add(h, (g, sy) =>
        {
            var row = new RectangleF(inset, sy, w - inset * 2f, h);
            if (selected)
            {
                using var path = DrawUtil.RoundedRect(row, 10f);
                using var fill = new SolidBrush(Color.FromArgb(31, DeltaTorTheme.Accent));
                g.FillPath(fill, path);
            }

            var contentY = sy + (h - blockH) / 2f;
            var x = row.X + 8f;
            // Flags are images: regional-indicator emoji render as the plain
            // letters "DE" without the emoji font, and GDI never applies the
            // pair substitution anyway. "--" gets a drawn globe; a missing
            // file falls back to the emoji string as a last resort.
            if (!UiHelpers.DrawFlag(g, code, x, contentY + 2f, 17f))
            {
                if (code == "--")
                    Icons.Globe(g, new RectangleF(x + 1f, contentY + 1f, 15f, 15f),
                        DeltaTorTheme.Text);
                else
                    TextRenderer.DrawText(g, emoji, _fEmoji!,
                        new Point((int)x, (int)(contentY + (17f - _emojiLineH) / 2f)),
                        DeltaTorTheme.Text,
                        TextFormatFlags.NoPadding | TextFormatFlags.PreserveGraphicsClipping);
            }
            x += 19f + 12f;

            // Capacity numbers sit between the name and the code; measured
            // here because only visible rows ever reach this closure.
            var shareText = $"{UiHelpers.Format1((float)(share * 100))}%";
            var exitsText = $"{exits}";
            var shareW = exits > 0 ? DrawUtil.SpacedWidth(shareText, _fLabel, 0.4f) : 0f;
            var exitsW = exits > 0 ? DrawUtil.SpacedWidth(exitsText, _fLabel, 0.4f) : 0f;
            var codeW = DrawUtil.SpacedWidth(code, _fLabelReg, 1f);
            var tailW = 10f + codeW + 10f + 16f + 8f;
            if (exits > 0) tailW += shareW + 8f + exitsW + 10f;
            var nameMaxW = row.Right - 8f - x - tailW;
            using (var b = new SolidBrush(
                selected ? DeltaTorTheme.Text : DeltaTorTheme.Muted))
                DrawUtil.DrawSpaced(g, name, selected ? _fNameBold : _fName, b,
                    x, contentY + (blockH - _nameLineH) / 2f, nameMaxW, 0f);

            var right = row.Right - 8f;
            var circle = new RectangleF(right - 16f, sy + (h - 16f) / 2f, 16f, 16f);
            using (var path = DrawUtil.RoundedRect(circle, 8f))
            {
                if (selected)
                {
                    using var fill = new SolidBrush(DeltaTorTheme.AccentLight);
                    g.FillPath(fill, path);
                }
                using var pen = new Pen(selected ? DeltaTorTheme.AccentLight : DeltaTorTheme.Border);
                g.DrawPath(pen, path);
            }
            if (selected)
                Icons.Check(g,
                    new RectangleF(circle.X + 3f, circle.Y + 3f, 10f, 10f),
                    Color.FromArgb(0xFF, 0x14, 0x17, 0x1F));
            right -= 16f + 10f;

            var labelY = contentY + (blockH - _labelLineH) / 2f;
            using (var b = new SolidBrush(Color.FromArgb(204, DeltaTorTheme.Muted)))
                DrawUtil.DrawSpaced(g, code, _fLabelReg, b,
                    right - codeW, labelY, codeW + 2f, 1f);
            right -= codeW + 10f;

            if (exits > 0)
            {
                // Right-to-left: the code sits 10 left of the circle, the
                // count 10 left of the code, the share 8 left of the count.
                right -= exitsW;
                using (var b = new SolidBrush(Color.FromArgb(140, DeltaTorTheme.Muted)))
                    DrawUtil.DrawSpaced(g, exitsText, _fLabel, b,
                        right, labelY, exitsW + 2f, 0.4f);
                right -= 8f + shareW;
                using (var b = new SolidBrush(selected
                    ? DeltaTorTheme.AccentLight
                    : Color.FromArgb(217, DeltaTorTheme.Muted)))
                    DrawUtil.DrawSpaced(g, shareText, _fLabel, b,
                        right, labelY, shareW + 2f, 0.4f);
            }

            if (!last)
            {
                using var div = new SolidBrush(Color.FromArgb(153, DeltaTorTheme.BorderLight));
                g.FillRectangle(div, inset, sy + h, w - inset * 2f, 1f);
            }
        }, onClick);
    }

    /// <summary>DrawerGroupHeader (MainActivity 2756): muted caption left,
    /// trailing action right; the row itself is the hit when actionable.</summary>
    private void AddGroupHeader(
        Flow flow, string title, string trailing, bool muted, Action? onClick)
    {
        var w = flow.W;
        // DrawerGroupHeader: padding start 26, end 20, top 14, bottom 6;
        // labelSmall with 1.2 tracking on both sides.
        var h = 14f + _labelLineH + 6f;
        flow.Add(h, (g, sy) =>
        {
            var color = muted
                ? Color.FromArgb(153, DeltaTorTheme.Muted)
                : DeltaTorTheme.Muted;
            using (var b = new SolidBrush(color))
                DrawUtil.DrawSpaced(g, title, _fLabel, b, 26f, sy + 14f,
                    w - 26f - 20f - 8f, 1.2f);

            var trailW = DrawUtil.SpacedWidth(trailing, _fLabel, 1.2f);
            using (var b = new SolidBrush(
                onClick != null
                    ? DeltaTorTheme.AccentLight
                    : Color.FromArgb(179, DeltaTorTheme.Muted)))
                DrawUtil.DrawSpaced(g, trailing, _fLabel, b,
                    w - 20f - trailW, sy + 14f, trailW + 2f, 1.2f);
        }, onClick);
    }

    private void AddLoading(Flow flow)
    {
        var h = 12f + _bodyLineH + 12f;
        flow.Add(h, (g, sy) =>
        {
            using var b = new SolidBrush(Color.FromArgb(191, DeltaTorTheme.Muted));
            g.DrawString("Reading country list …", _fBody, b, 26f, sy + 12f);
        });
    }

    /// <summary>The emoji face, found once: walking FontFamily.Families per
    /// row per paint was the single most expensive thing in a scroll frame.</summary>
    private Font EmojiFont()
    {
        if (_fEmoji != null) return _fEmoji;
        foreach (var f in FontFamily.Families)
        {
            if (f.Name is not ("Segoe UI Emoji" or "Segoe UI Symbol")) continue;
            _fEmoji = new Font(f, 14.25f);
            return _fEmoji;
        }
        _fEmoji = new Font(DeltaTorTheme.FontFamilyName, 14.25f);
        return _fEmoji;
    }
}
