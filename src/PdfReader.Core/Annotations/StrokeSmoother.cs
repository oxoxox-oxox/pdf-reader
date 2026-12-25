using PdfReader.Core.Models;
using SkiaSharp;

namespace PdfReader.Core.Annotations;

/// <summary>
/// Smooths raw ink pointer samples and performs fast hit-testing for the eraser tool.
/// </summary>
public static class StrokeSmoother
{
    /// <summary>
    /// Removes sub-threshold jitter samples while preserving endpoints and pressure.
    /// </summary>
    public static List<NormalizedPoint> FilterJitter(
        IReadOnlyList<NormalizedPoint> raw,
        float minDistance = 0.0012f)
    {
        if (raw.Count <= 2)
            return [.. raw];

        var result = new List<NormalizedPoint>(raw.Count) { raw[0] };
        var minDistSq = minDistance * minDistance;
        var last = raw[0];

        for (var i = 1; i < raw.Count - 1; i++)
        {
            var pt = raw[i];
            var dx = pt.X - last.X;
            var dy = pt.Y - last.Y;
            if (dx * dx + dy * dy >= minDistSq)
            {
                result.Add(pt);
                last = pt;
            }
        }

        result.Add(raw[^1]);
        return result;
    }

    /// <summary>
    /// Builds a smooth quadratic midpoint Bezier SKPath mapped into the given page pixel rectangle.
    /// </summary>
    public static SKPath BuildSmoothPath(
        IReadOnlyList<NormalizedPoint> points,
        SKRect pageRect)
    {
        if (points.Count == 0)
            return new SKPath();

        SKPoint ToScreen(NormalizedPoint p) => new(
            pageRect.Left + p.X * pageRect.Width,
            pageRect.Top + p.Y * pageRect.Height);

        var builder = new SKPathBuilder();
        var p0 = ToScreen(points[0]);
        if (points.Count == 1)
        {
            builder.MoveTo(p0);
            builder.LineTo(p0.X + 0.01f, p0.Y + 0.01f);
            return builder.Detach();
        }

        builder.MoveTo(p0);
        if (points.Count == 2)
        {
            builder.LineTo(ToScreen(points[1]));
            return builder.Detach();
        }

        for (var i = 1; i < points.Count - 1; i++)
        {
            var cur = ToScreen(points[i]);
            var next = ToScreen(points[i + 1]);
            var midX = (cur.X + next.X) * 0.5f;
            var midY = (cur.Y + next.Y) * 0.5f;
            builder.QuadTo(cur.X, cur.Y, midX, midY);
        }

        builder.LineTo(ToScreen(points[^1]));
        return builder.Detach();
    }

    /// <summary>
    /// Returns true if the normalized point lies within threshold distance of any stroke segment.
    /// </summary>
    public static bool HitTestInk(
        InkAnnotation ink,
        float nx,
        float ny,
        float aspectRatio,
        float normalizedThreshold = 0.015f)
    {
        var pts = ink.Points;
        if (pts.Count == 0)
            return false;

        // Scale X by aspectRatio so hit circle is round on non-square pages (e.g. A4 portrait).
        var ax = nx * aspectRatio;
        var ay = ny;
        var threshSq = normalizedThreshold * normalizedThreshold;

        if (pts.Count == 1)
        {
            var dx = ax - pts[0].X * aspectRatio;
            var dy = ay - pts[0].Y;
            return dx * dx + dy * dy <= threshSq;
        }

        for (var i = 0; i < pts.Count - 1; i++)
        {
            var x1 = pts[i].X * aspectRatio;
            var y1 = pts[i].Y;
            var x2 = pts[i + 1].X * aspectRatio;
            var y2 = pts[i + 1].Y;

            if (PointToSegmentDistanceSq(ax, ay, x1, y1, x2, y2) <= threshSq)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true if the normalized point lies inside (or slightly around) any highlight rect.
    /// </summary>
    public static bool HitTestHighlight(
        HighlightAnnotation highlight,
        float nx,
        float ny,
        float padding = 0.004f)
    {
        foreach (var rect in highlight.Rects)
        {
            if (rect.Inflate(padding, padding).Contains(nx, ny))
                return true;
        }
        return false;
    }

    public static float PointToSegmentDistanceSq(
        float px, float py,
        float x1, float y1,
        float x2, float y2)
    {
        var dx = x2 - x1;
        var dy = y2 - y1;
        var lenSq = dx * dx + dy * dy;

        if (lenSq < 1e-10f)
        {
            var ox = px - x1;
            var oy = py - y1;
            return ox * ox + oy * oy;
        }

        var t = Math.Clamp(((px - x1) * dx + (py - y1) * dy) / lenSq, 0f, 1f);
        var projX = x1 + t * dx;
        var projY = y1 + t * dy;
        var ex = px - projX;
        var ey = py - projY;
        return ex * ex + ey * ey;
    }
}
