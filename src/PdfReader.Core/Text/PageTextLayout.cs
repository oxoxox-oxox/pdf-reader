using System.Text;
using PdfReader.Core.Models;

namespace PdfReader.Core.Text;

/// <summary>
/// A single character glyph with its normalized upright bounding box on a page.
/// </summary>
public readonly record struct CharBox(
    int Index,
    char Char,
    float Left,
    float Top,
    float Right,
    float Bottom)
{
    public float Width => Math.Max(0f, Right - Left);
    public float Height => Math.Max(0f, Bottom - Top);
    public float CenterX => (Left + Right) * 0.5f;
    public float CenterY => (Top + Bottom) * 0.5f;
    public bool IsWhitespace => char.IsWhiteSpace(Char);
    public NormalizedRect Rect => new(Left, Top, Right, Bottom);
}

/// <summary>
/// A single logical horizontal text line with accurate bounding box and ordered characters.
/// </summary>
public sealed class TextLine
{
    public int LineIndex { get; }
    public NormalizedRect Bounds { get; }
    public IReadOnlyList<CharBox> Chars { get; }
    public int StartCharIndex { get; }
    public int EndCharIndex { get; }

    public TextLine(
        int lineIndex,
        NormalizedRect bounds,
        IReadOnlyList<CharBox> chars,
        int startCharIndex,
        int endCharIndex)
    {
        LineIndex = lineIndex;
        Bounds = bounds;
        Chars = chars;
        StartCharIndex = startCharIndex;
        EndCharIndex = endCharIndex;
    }

    public string GetText(int startPos, int endPos)
    {
        if (Chars.Count == 0)
            return string.Empty;

        var s = Math.Clamp(Math.Min(startPos, endPos), 0, Chars.Count - 1);
        var e = Math.Clamp(Math.Max(startPos, endPos), 0, Chars.Count - 1);
        var sb = new StringBuilder(e - s + 1);
        for (var i = s; i <= e; i++)
            sb.Append(Chars[i].Char);
        return sb.ToString();
    }

    public NormalizedRect GetSpanRect(int startPos, int endPos)
    {
        if (Chars.Count == 0)
            return Bounds;

        var s = Math.Clamp(Math.Min(startPos, endPos), 0, Chars.Count - 1);
        var e = Math.Clamp(Math.Max(startPos, endPos), 0, Chars.Count - 1);

        var left = float.MaxValue;
        var right = float.MinValue;
        for (var i = s; i <= e; i++)
        {
            var c = Chars[i];
            if (c.Right > c.Left)
            {
                if (c.Left < left) left = c.Left;
                if (c.Right > right) right = c.Right;
            }
        }

        if (left > right)
        {
            left = Chars[s].Left;
            right = Math.Max(Chars[e].Right, left + 0.002f);
        }

        return new NormalizedRect(left, Bounds.Top, right, Bounds.Bottom).Clamp();
    }
}

/// <summary>
/// Full character and line layout extracted from a single PDF page.
/// </summary>
public sealed class PageTextLayout
{
    public int PageIndex { get; }
    public IReadOnlyList<CharBox> AllChars { get; }
    public IReadOnlyList<TextLine> Lines { get; }
    public string FullText { get; }
    public bool HasText => Lines.Count > 0;

    private readonly Dictionary<int, (int LineIdx, int PosInLine)> _charToLineMap;

    public PageTextLayout(
        int pageIndex,
        IReadOnlyList<CharBox> allChars,
        IReadOnlyList<TextLine> lines)
    {
        PageIndex = pageIndex;
        AllChars = allChars;
        Lines = lines;

        var sb = new StringBuilder(allChars.Count);
        foreach (var c in allChars)
            sb.Append(c.Char);
        FullText = sb.ToString();

        _charToLineMap = new Dictionary<int, (int, int)>(allChars.Count);
        for (var li = 0; li < lines.Count; li++)
        {
            var line = lines[li];
            for (var pi = 0; pi < line.Chars.Count; pi++)
            {
                _charToLineMap[line.Chars[pi].Index] = (li, pi);
            }
        }
    }

    public static PageTextLayout Empty(int pageIndex) => new(pageIndex, [], []);

    public bool TryGetLineLocation(int charIndex, out int lineIndex, out int posInLine)
    {
        if (_charToLineMap.TryGetValue(charIndex, out var loc))
        {
            lineIndex = loc.LineIdx;
            posInLine = loc.PosInLine;
            return true;
        }
        lineIndex = -1;
        posInLine = -1;
        return false;
    }

    /// <summary>
    /// Computes per-line bounding rectangles for a raw PDFium character index span (e.g., search hits).
    /// </summary>
    public List<NormalizedRect> GetRectsForCharRange(int startCharIndex, int length)
    {
        var result = new List<NormalizedRect>();
        if (length <= 0 || Lines.Count == 0)
            return result;

        var endCharIndex = startCharIndex + length - 1;
        foreach (var line in Lines)
        {
            if (line.EndCharIndex < startCharIndex || line.StartCharIndex > endCharIndex)
                continue;

            var firstPos = -1;
            var lastPos = -1;
            for (var i = 0; i < line.Chars.Count; i++)
            {
                var idx = line.Chars[i].Index;
                if (idx >= startCharIndex && idx <= endCharIndex)
                {
                    if (firstPos < 0) firstPos = i;
                    lastPos = i;
                }
            }

            if (firstPos >= 0 && lastPos >= firstPos)
                result.Add(line.GetSpanRect(firstPos, lastPos));
        }

        return result;
    }

    /// <summary>
    /// Extracts surrounding context around a character range on the same page for contextual translation.
    /// </summary>
    public string GetSurroundingContext(int startCharIndex, int endCharIndex, int radius = 260)
    {
        if (AllChars.Count == 0)
            return string.Empty;

        var s = Math.Clamp(Math.Min(startCharIndex, endCharIndex) - radius, 0, AllChars.Count - 1);
        var e = Math.Clamp(Math.Max(startCharIndex, endCharIndex) + radius, 0, AllChars.Count - 1);

        var sb = new StringBuilder(e - s + 1);
        for (var i = s; i <= e; i++)
            sb.Append(AllChars[i].Char);

        return PdfTextCleaner.CleanForTranslation(sb.ToString());
    }
}
