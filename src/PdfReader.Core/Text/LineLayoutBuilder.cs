using PdfReader.Core.Models;

namespace PdfReader.Core.Text;

/// <summary>
/// Groups raw PDFium character boxes into crisp, visually accurate horizontal text lines.
/// Handles explicit line breaks, vertical overlap checks, column jumps, and zero-width spaces.
/// </summary>
public static class LineLayoutBuilder
{
    public static PageTextLayout Build(int pageIndex, IReadOnlyList<CharBox> rawChars)
    {
        if (rawChars.Count == 0)
            return PageTextLayout.Empty(pageIndex);

        var lines = new List<TextLine>();
        var current = new List<CharBox>();
        var coreTop = 0f;
        var coreBottom = 0f;
        var lastVisibleRight = 0f;
        var avgHeight = EstimateMedianHeight(rawChars);
        if (avgHeight <= 0.0005f)
            avgHeight = 0.015f;

        void FlushCurrent()
        {
            if (current.Count == 0)
                return;

            // Trim trailing/leading whitespace-only lines
            if (!current.Any(c => !c.IsWhitespace && c.Right > c.Left))
            {
                current.Clear();
                return;
            }

            InterpolateSpaceBoxes(current);

            var top = float.MaxValue;
            var bottom = float.MinValue;
            var left = float.MaxValue;
            var right = float.MinValue;

            foreach (var c in current)
            {
                if (c.IsWhitespace || c.Right <= c.Left || c.Bottom <= c.Top)
                    continue;
                if (c.Top < top) top = c.Top;
                if (c.Bottom > bottom) bottom = c.Bottom;
                if (c.Left < left) left = c.Left;
                if (c.Right > right) right = c.Right;
            }

            if (top >= bottom || left >= right)
            {
                current.Clear();
                return;
            }

            var lineHeight = bottom - top;
            var padY = Math.Clamp(lineHeight * 0.08f, 0.0008f, 0.0035f);
            var bounds = new NormalizedRect(left, top - padY, right, bottom + padY).Clamp();

            var startIdx = current[0].Index;
            var endIdx = current[^1].Index;
            lines.Add(new TextLine(lines.Count, bounds, current.ToArray(), startIdx, endIdx));
            current.Clear();
        }

        foreach (var ch in rawChars)
        {
            if (ch.Char == '\r' || ch.Char == '\n' || ch.Char == '\0')
            {
                FlushCurrent();
                continue;
            }

            var hasValidBox = !ch.IsWhitespace && ch.Right > ch.Left && ch.Bottom > ch.Top;

            if (ch.IsWhitespace && !hasValidBox)
            {
                if (current.Count > 0)
                    current.Add(ch);
                continue;
            }

            if (current.Count == 0)
            {
                current.Add(ch);
                if (hasValidBox)
                {
                    coreTop = ch.Top;
                    coreBottom = ch.Bottom;
                    lastVisibleRight = ch.Right;
                }
                continue;
            }

            if (hasValidBox)
            {
                var lineCoreHeight = Math.Max(0.0001f, coreBottom - coreTop);
                var charHeight = Math.Max(0.0001f, ch.Bottom - ch.Top);
                var overlap = Math.Min(coreBottom, ch.Bottom) - Math.Max(coreTop, ch.Top);
                var minH = Math.Min(lineCoreHeight, charHeight);

                var verticalBreak = overlap < minH * 0.35f;
                var backwardWrap = ch.Left < lastVisibleRight - Math.Max(avgHeight * 2.5f, 0.05f);
                var columnGap = ch.Left - lastVisibleRight > Math.Max(avgHeight * 4.0f, 0.09f);

                if (verticalBreak || backwardWrap || columnGap)
                {
                    // Drop trailing whitespace belonging before the break
                    while (current.Count > 0 && current[^1].IsWhitespace)
                        current.RemoveAt(current.Count - 1);

                    FlushCurrent();
                    current.Add(ch);
                    coreTop = ch.Top;
                    coreBottom = ch.Bottom;
                    lastVisibleRight = ch.Right;
                    continue;
                }

                // Update running line core envelope smoothly (ignore tiny punctuation collapsing core)
                if (charHeight >= avgHeight * 0.45f)
                {
                    coreTop = Math.Min(coreTop, ch.Top);
                    coreBottom = Math.Max(coreBottom, ch.Bottom);
                }
                lastVisibleRight = Math.Max(lastVisibleRight, ch.Right);
            }

            current.Add(ch);
        }

        FlushCurrent();
        return new PageTextLayout(pageIndex, rawChars, lines);
    }

    private static void InterpolateSpaceBoxes(List<CharBox> chars)
    {
        for (var i = 0; i < chars.Count; i++)
        {
            var c = chars[i];
            if (!c.IsWhitespace && c.Right > c.Left && c.Bottom > c.Top)
                continue;

            // Find previous and next non-empty glyph
            var prev = -1;
            for (var p = i - 1; p >= 0; p--)
            {
                if (chars[p].Right > chars[p].Left && chars[p].Bottom > chars[p].Top)
                {
                    prev = p;
                    break;
                }
            }

            var next = -1;
            for (var n = i + 1; n < chars.Count; n++)
            {
                if (chars[n].Right > chars[n].Left && chars[n].Bottom > chars[n].Top)
                {
                    next = n;
                    break;
                }
            }

            if (prev >= 0 && next >= 0 && chars[next].Left >= chars[prev].Right)
            {
                var spanCount = next - prev;
                var slot = (i - prev) / (float)spanCount;
                var slotNext = (i - prev + 1) / (float)spanCount;
                var totalGap = chars[next].Left - chars[prev].Right;
                var l = chars[prev].Right + totalGap * slot;
                var r = chars[prev].Right + totalGap * slotNext;
                chars[i] = c with
                {
                    Left = l,
                    Right = Math.Max(l, r),
                    Top = Math.Min(chars[prev].Top, chars[next].Top),
                    Bottom = Math.Max(chars[prev].Bottom, chars[next].Bottom)
                };
            }
            else if (prev >= 0)
            {
                chars[i] = c with
                {
                    Left = chars[prev].Right,
                    Right = chars[prev].Right,
                    Top = chars[prev].Top,
                    Bottom = chars[prev].Bottom
                };
            }
            else if (next >= 0)
            {
                chars[i] = c with
                {
                    Left = chars[next].Left,
                    Right = chars[next].Left,
                    Top = chars[next].Top,
                    Bottom = chars[next].Bottom
                };
            }
        }
    }

    private static float EstimateMedianHeight(IReadOnlyList<CharBox> chars)
    {
        var heights = new List<float>();
        foreach (var c in chars)
        {
            if (!c.IsWhitespace && c.Height > 0.001f && c.Height < 0.15f)
                heights.Add(c.Height);
        }
        if (heights.Count == 0)
            return 0.015f;

        heights.Sort();
        return heights[heights.Count / 2];
    }
}
