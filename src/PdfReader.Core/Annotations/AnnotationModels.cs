using PdfReader.Core.Models;

namespace PdfReader.Core.Annotations;

public enum AnnotationType
{
    Ink,
    Highlight
}

public abstract class PageAnnotation
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public int PageIndex { get; init; }
    public abstract AnnotationType Type { get; }
    public string ColorHex { get; set; } = "#FFE066";
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Freehand ink pen annotation stored in normalized page coordinates.
/// </summary>
public sealed class InkAnnotation : PageAnnotation
{
    public override AnnotationType Type => AnnotationType.Ink;

    /// <summary>Stroke width expressed in PDF points (scales cleanly with zoom).</summary>
    public float StrokeWidthPt { get; set; } = 2.0f;

    public List<NormalizedPoint> Points { get; init; } = [];
}

/// <summary>
/// Locked-line fluorescent highlight annotation stored in normalized page coordinates.
/// </summary>
public sealed class HighlightAnnotation : PageAnnotation
{
    public override AnnotationType Type => AnnotationType.Highlight;

    public float Opacity { get; set; } = 0.52f;

    public List<NormalizedRect> Rects { get; init; } = [];

    public string SelectedText { get; set; } = string.Empty;
}
