using System.Text;
using PdfReader.Core.Models;

namespace PdfReader.Core.Text;

/// <summary>
/// Result of a locked-line highlighter drag gesture.
/// </summary>
public sealed record HighlightSelectionResult(
    IReadOnlyList<NormalizedRect> Rects,
    string SelectedText,
    int AnchorLineIndex,
    int ActiveLineIndex,
    bool IsFallbackBand);

/// <summary>
/// Pure state machine for fluorescent highlighter behavior:
/// 1. Locks onto the hit text line on pointer down.
/// 2. Keeps strictly locked to that line (ignoring vertical hand jitter inside a hysteresis band),
///    snapping horizontally character-by-character.
/// 3. Cleanly extends line-by-line when dragging deliberately across rows.
/// 4. Falls back to a fixed-height horizontal band on scanned / no-text pages.
/// </summary>
public sealed class LineLockedHighlighter
{
    public const float FallbackBandHeight = 0.018f;
    public const float LockHysteresisFactor = 0.45f;
    public const float LineHitToleranceY = 0.020f;
    public const float LineHitToleranceX = 0.025f;

    private readonly PageTextLayout _layout;
    private readonly int _anchorLineIndex;
    private readonly int _anchorCharPos;
    private readonly float _anchorX;
    private readonly float _anchorY;

    public bool IsLockedToTextLine => _anchorLineIndex >= 0;

    private LineLockedHighlighter(
        PageTextLayout layout,
        int anchorLineIndex,
        int anchorCharPos,
        float anchorX,
        float anchorY)
    {
        _layout = layout;
        _anchorLineIndex = anchorLineIndex;
        _anchorCharPos = anchorCharPos;
        _anchorX = Math.Clamp(anchorX, 0f, 1f);
        _anchorY = Math.Clamp(anchorY, 0f, 1f);
    }

    public static LineLockedHighlighter Begin(PageTextLayout layout, float nx, float ny)
    {
        nx = Math.Clamp(nx, 0f, 1f);
        ny = Math.Clamp(ny, 0f, 1f);

        if (layout.HasText)
        {
            var lineIdx = FindClosestLine(layout, nx, ny, LineHitToleranceY, LineHitToleranceX);
            if (lineIdx >= 0)
            {
                var charPos = FindClosestCharPos(layout.Lines[lineIdx], nx);
                return new LineLockedHighlighter(layout, lineIdx, charPos, nx, ny);
            }
        }

        // Scanned PDF / whitespace margin fallback: lock horizontal Y band
        return new LineLockedHighlighter(layout, -1, -1, nx, ny);
    }

    public HighlightSelectionResult Update(float cx, float cy)
    {
        cx = Math.Clamp(cx, 0f, 1f);
        cy = Math.Clamp(cy, 0f, 1f);

        if (_anchorLineIndex < 0)
        {
            var left = Math.Min(_anchorX, cx);
            var right = Math.Max(_anchorX, cx);
            if (right - left < 0.002f)
                right = Math.Min(1f, left + 0.002f);

            var top = Math.Clamp(_anchorY - FallbackBandHeight * 0.5f, 0f, 1f - FallbackBandHeight);
            var rect = new NormalizedRect(left, top, right, top + FallbackBandHeight);
            return new HighlightSelectionResult([rect], string.Empty, -1, -1, IsFallbackBand: true);
        }

        var anchorLine = _layout.Lines[_anchorLineIndex];
        var h = Math.Max(0.008f, anchorLine.Bounds.Height);
        var hysteresisTop = anchorLine.Bounds.Top - h * LockHysteresisFactor;
        var hysteresisBottom = anchorLine.Bounds.Bottom + h * LockHysteresisFactor;

        int targetLineIdx;
        if (cy >= hysteresisTop && cy <= hysteresisBottom)
        {
            // Strictly locked to the anchor line: vertical jitter does nothing!
            targetLineIdx = _anchorLineIndex;
        }
        else
        {
            targetLineIdx = FindBestTargetLine(_layout, _anchorLineIndex, cx, cy);
        }

        var targetLine = _layout.Lines[targetLineIdx];
        var targetCharPos = FindClosestCharPos(targetLine, cx);

        if (targetLineIdx == _anchorLineIndex)
        {
            var rect = anchorLine.GetSpanRect(_anchorCharPos, targetCharPos);
            var text = anchorLine.GetText(_anchorCharPos, targetCharPos).Trim();
            return new HighlightSelectionResult([rect], text, _anchorLineIndex, targetLineIdx, IsFallbackBand: false);
        }

        // Order start/end in reading order (supports both downward and upward drag).
        int firstLineIdx, firstCharPos, lastLineIdx, lastCharPos;
        if (_anchorLineIndex < targetLineIdx)
        {
            firstLineIdx = _anchorLineIndex;
            firstCharPos = _anchorCharPos;
            lastLineIdx = targetLineIdx;
            lastCharPos = targetCharPos;
        }
        else
        {
            firstLineIdx = targetLineIdx;
            firstCharPos = targetCharPos;
            lastLineIdx = _anchorLineIndex;
            lastCharPos = _anchorCharPos;
        }

        var rects = new List<NormalizedRect>(lastLineIdx - firstLineIdx + 1);
        var sb = new StringBuilder();

        for (var li = firstLineIdx; li <= lastLineIdx; li++)
        {
            var line = _layout.Lines[li];
            if (line.Chars.Count == 0)
                continue;

            var s = li == firstLineIdx ? firstCharPos : 0;
            var e = li == lastLineIdx ? lastCharPos : line.Chars.Count - 1;
            rects.Add(line.GetSpanRect(s, e));

            if (sb.Length > 0) sb.Append('\n');
            sb.Append(line.GetText(s, e).Trim());
        }

        return new HighlightSelectionResult(
            rects,
            PdfTextCleaner.CleanForTranslation(sb.ToString()),
            _anchorLineIndex,
            targetLineIdx,
            IsFallbackBand: false);
    }

    internal static int FindClosestLine(
        PageTextLayout layout,
        float nx,
        float ny,
        float toleranceY,
        float toleranceX)
    {
        var bestIdx = -1;
        var bestScore = float.MaxValue;

        for (var i = 0; i < layout.Lines.Count; i++)
        {
            var b = layout.Lines[i].Bounds;

            var dy = 0f;
            if (ny < b.Top) dy = b.Top - ny;
            else if (ny > b.Bottom) dy = ny - b.Bottom;

            if (dy > toleranceY)
                continue;

            var dx = 0f;
            if (nx < b.Left) dx = b.Left - nx;
            else if (nx > b.Right) dx = nx - b.Right;

            if (dx > toleranceX)
                continue;

            // Prioritize lines vertically containing the pointer, then horizontal proximity.
            var score = dy * 4.0f + dx + Math.Abs(ny - b.CenterY) * 0.1f;
            if (score < bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }

        return bestIdx;
    }

    private static int FindBestTargetLine(PageTextLayout layout, int anchorLineIdx, float cx, float cy)
    {
        var exact = FindClosestLine(layout, cx, cy, 0.08f, 0.25f);
        if (exact >= 0)
            return exact;

        // If cursor drifted out in the margin, find the nearest line strictly by vertical distance.
        var bestIdx = anchorLineIdx;
        var bestDy = float.MaxValue;
        for (var i = 0; i < layout.Lines.Count; i++)
        {
            var b = layout.Lines[i].Bounds;
            var dy = Math.Abs(cy - b.CenterY);
            if (dy < bestDy)
            {
                bestDy = dy;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    internal static int FindClosestCharPos(TextLine line, float nx)
    {
        if (line.Chars.Count == 0)
            return 0;

        // First check direct horizontal hit
        for (var i = 0; i < line.Chars.Count; i++)
        {
            var c = line.Chars[i];
            if (nx >= c.Left && nx <= c.Right)
                return i;
        }

        // Otherwise snap to nearest character center
        var bestPos = 0;
        var bestDist = float.MaxValue;
        for (var i = 0; i < line.Chars.Count; i++)
        {
            var dist = Math.Abs(nx - line.Chars[i].CenterX);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestPos = i;
            }
        }
        return bestPos;
    }
}
