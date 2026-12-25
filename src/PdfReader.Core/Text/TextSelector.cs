using System.Text;
using PdfReader.Core.Models;

namespace PdfReader.Core.Text;

/// <summary>
/// Active text selection on a single page.
/// </summary>
public sealed record TextSelectionResult(
    int PageIndex,
    int StartCharIndex,
    int EndCharIndex,
    IReadOnlyList<NormalizedRect> Rects,
    string SelectedText,
    string SurroundingContext)
{
    public bool IsEmpty => string.IsNullOrWhiteSpace(SelectedText) || Rects.Count == 0;
}

/// <summary>
/// Character-accurate text selector with double-click word selection and surrounding context extraction.
/// </summary>
public static class TextSelector
{
    public static int HitTestCharIndex(PageTextLayout layout, float nx, float ny)
    {
        if (!layout.HasText)
            return -1;

        var lineIdx = LineLockedHighlighter.FindClosestLine(
            layout, nx, ny, toleranceY: 0.025f, toleranceX: 0.04f);
        if (lineIdx < 0)
            return -1;

        var line = layout.Lines[lineIdx];
        var pos = LineLockedHighlighter.FindClosestCharPos(line, nx);
        return line.Chars[pos].Index;
    }

    public static TextSelectionResult SelectRange(
        PageTextLayout layout,
        int anchorCharIndex,
        int activeCharIndex)
    {
        if (!layout.HasText || anchorCharIndex < 0 || activeCharIndex < 0)
            return Empty(layout.PageIndex);

        if (!layout.TryGetLineLocation(anchorCharIndex, out var anchorLineIdx, out var anchorPos) ||
            !layout.TryGetLineLocation(activeCharIndex, out var activeLineIdx, out var activePos))
        {
            return Empty(layout.PageIndex);
        }

        int firstLineIdx, firstPos, lastLineIdx, lastPos;
        if (anchorLineIdx < activeLineIdx || (anchorLineIdx == activeLineIdx && anchorPos <= activePos))
        {
            firstLineIdx = anchorLineIdx;
            firstPos = anchorPos;
            lastLineIdx = activeLineIdx;
            lastPos = activePos;
        }
        else
        {
            firstLineIdx = activeLineIdx;
            firstPos = activePos;
            lastLineIdx = anchorLineIdx;
            lastPos = anchorPos;
        }

        var rects = new List<NormalizedRect>(lastLineIdx - firstLineIdx + 1);
        var sb = new StringBuilder();

        for (var li = firstLineIdx; li <= lastLineIdx; li++)
        {
            var line = layout.Lines[li];
            if (line.Chars.Count == 0)
                continue;

            var s = li == firstLineIdx ? firstPos : 0;
            var e = li == lastLineIdx ? lastPos : line.Chars.Count - 1;
            rects.Add(line.GetSpanRect(s, e));

            if (sb.Length > 0) sb.Append('\n');
            sb.Append(line.GetText(s, e));
        }

        var rawStart = Math.Min(anchorCharIndex, activeCharIndex);
        var rawEnd = Math.Max(anchorCharIndex, activeCharIndex);
        var cleaned = PdfTextCleaner.CleanForTranslation(sb.ToString());
        var context = layout.GetSurroundingContext(rawStart, rawEnd);

        return new TextSelectionResult(layout.PageIndex, rawStart, rawEnd, rects, cleaned, context);
    }

    public static TextSelectionResult SelectWordAt(PageTextLayout layout, float nx, float ny)
    {
        var hit = HitTestCharIndex(layout, nx, ny);
        if (hit < 0 || !layout.TryGetLineLocation(hit, out var lineIdx, out var pos))
            return Empty(layout.PageIndex);

        var line = layout.Lines[lineIdx];
        var ch = line.Chars[pos].Char;
        if (char.IsWhiteSpace(ch))
            return Empty(layout.PageIndex);

        var isWord = IsWordChar(ch);
        var start = pos;
        var end = pos;

        while (start > 0 && IsWordChar(line.Chars[start - 1].Char) == isWord && !char.IsWhiteSpace(line.Chars[start - 1].Char))
            start--;
        while (end < line.Chars.Count - 1 && IsWordChar(line.Chars[end + 1].Char) == isWord && !char.IsWhiteSpace(line.Chars[end + 1].Char))
            end++;

        return SelectRange(layout, line.Chars[start].Index, line.Chars[end].Index);
    }

    private static bool IsWordChar(char c) =>
        char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '\'';

    public static TextSelectionResult Empty(int pageIndex) =>
        new(pageIndex, -1, -1, [], string.Empty, string.Empty);
}
