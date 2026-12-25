namespace PdfReader.Core.Models;

/// <summary>
/// A point in normalized upright page display space: (0,0) = top-left, (1,1) = bottom-right.
/// </summary>
public readonly record struct NormalizedPoint(float X, float Y, float Pressure = 0.5f)
{
    public NormalizedPoint Clamp() =>
        new(Math.Clamp(X, 0f, 1f), Math.Clamp(Y, 0f, 1f), Math.Clamp(Pressure, 0f, 1f));
}

/// <summary>
/// A rectangle in normalized upright page display space: (0,0) = top-left, (1,1) = bottom-right.
/// </summary>
public readonly record struct NormalizedRect(float Left, float Top, float Right, float Bottom)
{
    public float Width => Math.Max(0f, Right - Left);
    public float Height => Math.Max(0f, Bottom - Top);
    public float CenterX => (Left + Right) * 0.5f;
    public float CenterY => (Top + Bottom) * 0.5f;
    public bool IsEmpty => Right <= Left || Bottom <= Top;

    public static NormalizedRect Empty => new(0f, 0f, 0f, 0f);

    public NormalizedRect Normalize() => new(
        Math.Min(Left, Right),
        Math.Min(Top, Bottom),
        Math.Max(Left, Right),
        Math.Max(Top, Bottom));

    public NormalizedRect Clamp() => new(
        Math.Clamp(Math.Min(Left, Right), 0f, 1f),
        Math.Clamp(Math.Min(Top, Bottom), 0f, 1f),
        Math.Clamp(Math.Max(Left, Right), 0f, 1f),
        Math.Clamp(Math.Max(Top, Bottom), 0f, 1f));

    public bool Contains(float x, float y) =>
        x >= Left && x <= Right && y >= Top && y <= Bottom;

    public bool Intersects(NormalizedRect other) =>
        Left < other.Right && Right > other.Left && Top < other.Bottom && Bottom > other.Top;

    public NormalizedRect Inflate(float dx, float dy) =>
        new(Left - dx, Top - dy, Right + dx, Bottom + dy);

    public static NormalizedRect Union(NormalizedRect a, NormalizedRect b)
    {
        if (a.IsEmpty) return b;
        if (b.IsEmpty) return a;
        return new(
            Math.Min(a.Left, b.Left),
            Math.Min(a.Top, b.Top),
            Math.Max(a.Right, b.Right),
            Math.Max(a.Bottom, b.Bottom));
    }
}

/// <summary>
/// Logical page dimensions in PDF points (1 pt = 1/72 inch).
/// </summary>
public readonly record struct PageSizeInfo(float WidthPt, float HeightPt)
{
    public float AspectRatio => HeightPt > 0.001f ? WidthPt / HeightPt : 0.707f;
}

/// <summary>
/// Hierarchical table-of-contents (outline/bookmark) entry.
/// </summary>
public sealed class BookmarkNode
{
    public required string Title { get; init; }
    public int PageIndex { get; init; } = -1;
    /// <summary>Normalized vertical offset [0..1] on the target page, or null if unspecified.</summary>
    public float? NormalizedY { get; init; }
    public List<BookmarkNode> Children { get; } = [];
    public bool IsExpanded { get; set; }
}

/// <summary>
/// A search hit on a page, with one or more per-line highlight rects.
/// </summary>
public sealed record SearchMatch(
    int PageIndex,
    int StartCharIndex,
    int Length,
    string Snippet,
    IReadOnlyList<NormalizedRect> Rects);

/// <summary>
/// Saved reading state for a document.
/// </summary>
public sealed record DocumentReadingState(
    string DocumentHash,
    string LastPath,
    int LastPageIndex,
    double ScrollY,
    double Zoom,
    DateTimeOffset UpdatedAt);
