using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfReader.App.Models;
using PdfReader.Core.Annotations;
using PdfReader.Core.Models;
using PdfReader.Core.Text;
using SkiaSharp;

namespace PdfReader.App.Controls;

/// <summary>
/// High-performance virtualized PDF viewport backed by a single WriteableBitmap + SkiaSharp SKSurface.
/// - Zero WPF visual tree bloat for 1000+ page documents (binary search layout lookup).
/// - 1:1 physical pixel rendering via PerMonitorV2 DPI awareness.
/// - Async low-res preview + high-res / tiled crop rendering without blocking UI frames.
/// - Strict layer ordering: paper -> PDF bitmap -> Multiply fluorescent highlights -> selection -> search -> smooth Bezier ink.
/// </summary>
public sealed class PdfViewportControl : FrameworkElement
{
    private const double PageGapDip = 16.0;
    private const double VerticalPaddingDip = 20.0;
    private const double HorizontalPaddingDip = 24.0;
    private const double BasePointsPerDip = 72.0 / 96.0; // 100% zoom = 1 PDF pt at 72 DPI -> 1.333 DIP
    private const double MinZoom = 0.25;
    private const double MaxZoom = 5.0;

    private readonly struct PageMetric(double topDip, double heightDip, double widthDip)
    {
        public double TopDip { get; } = topDip;
        public double HeightDip { get; } = heightDip;
        public double WidthDip { get; } = widthDip;
        public double BottomDip => TopDip + HeightDip;
    }

    private DocumentTab? _tab;
    private PageMetric[] _metrics = [];
    private double[] _pageBottoms = [];
    private double _contentWidthDip;
    private double _contentHeightDip;
    private double _scrollX;
    private double _scrollY;
    private double _zoom = 1.0;

    private WriteableBitmap? _backBuffer;
    private int _backWidthPx;
    private int _backHeightPx;

    private ReaderToolMode _toolMode = ReaderToolMode.Select;
    private string _highlightColorHex = "#FFE066";
    private string _penColorHex = "#E53935";
    private float _penWidthPt = 2.0f;

    // Active interaction states
    private bool _isPanning;
    private Point _panStartScreen;
    private double _panStartScrollX;
    private double _panStartScrollY;
    private bool _isSpaceHeld;

    private bool _isSelecting;
    private int _selectionPageIndex = -1;
    private int _selectionAnchorChar = -1;
    private TextSelectionResult? _activeSelection;
    private PageTextLayout? _interactionLayout;

    private bool _isHighlighting;
    private int _highlightPageIndex = -1;
    private LineLockedHighlighter? _highlighter;
    private HighlightSelectionResult? _activeHighlightPreview;

    private bool _isInking;
    private int _inkPageIndex = -1;
    private readonly List<NormalizedPoint> _activeInkPoints = [];

    private bool _isErasing;
    private readonly HashSet<string> _erasedInDrag = [];

    private int _lastReportedPage = -1;
    private long _currentGeneration;

    // Reusable Skia paints (single-threaded on UI thread)
    private readonly SKPaint _shadowPaint = new()
    {
        Color = new SKColor(0, 0, 0, 34),
        IsAntialias = false,
        Style = SKPaintStyle.Fill
    };
    private readonly SKPaint _paperPaint = new()
    {
        Color = SKColors.White,
        Style = SKPaintStyle.Fill
    };
    private readonly SKPaint _pageBorderPaint = new()
    {
        Color = new SKColor(200, 205, 214),
        Style = SKPaintStyle.Stroke,
        StrokeWidth = 1f
    };
    private readonly SKPaint _highlightPaint = new()
    {
        Style = SKPaintStyle.Fill,
        BlendMode = SKBlendMode.Multiply,
        IsAntialias = true
    };
    private readonly SKPaint _selectionPaint = new()
    {
        Color = new SKColor(0, 120, 215, 76),
        Style = SKPaintStyle.Fill
    };
    private readonly SKPaint _searchPaint = new()
    {
        Color = new SKColor(255, 193, 7, 115),
        Style = SKPaintStyle.Fill
    };
    private readonly SKPaint _activeSearchPaint = new()
    {
        Color = new SKColor(255, 111, 0, 155),
        Style = SKPaintStyle.Fill
    };
    private readonly SKPaint _inkPaint = new()
    {
        Style = SKPaintStyle.Stroke,
        StrokeCap = SKStrokeCap.Round,
        StrokeJoin = SKStrokeJoin.Round,
        IsAntialias = true
    };

    // Events
    public event Action? ViewportStateChanged;
    public event Action<int>? CurrentPageChanged;
    public event Action<TextSelectionResult?, Rect>? SelectionCompleted;
    public event Action<PageAnnotation>? AnnotationAdded;
    public event Action<PageAnnotation>? AnnotationRemoved;
    public event Action? AnnotationBatchChanged;

    public DocumentTab? ActiveTab => _tab;
    public double ScrollX => _scrollX;
    public double ScrollY => _scrollY;
    public double Zoom => _zoom;
    public double ContentWidthDip => _contentWidthDip;
    public double ContentHeightDip => _contentHeightDip;
    public double MaxScrollX => Math.Max(0, _contentWidthDip - ActualWidth);
    public double MaxScrollY => Math.Max(0, _contentHeightDip - ActualHeight);
    public TextSelectionResult? ActiveSelection => _activeSelection;

    public ReaderToolMode ToolMode
    {
        get => _toolMode;
        set
        {
            if (_toolMode == value) return;
            _toolMode = value;
            CancelActiveInteraction();
            UpdateCursor();
            InvalidateVisual();
        }
    }

    public string HighlightColorHex
    {
        get => _highlightColorHex;
        set => _highlightColorHex = value;
    }

    public string PenColorHex
    {
        get => _penColorHex;
        set => _penColorHex = value;
    }

    public float PenWidthPt
    {
        get => _penWidthPt;
        set => _penWidthPt = Math.Clamp(value, 0.75f, 16f);
    }

    public PdfViewportControl()
    {
        Focusable = true;
        ClipToBounds = true;
        SnapsToDevicePixels = true;
    }

    public void SetTab(DocumentTab? tab)
    {
        if (_tab != null)
        {
            _tab.ScrollX = _scrollX;
            _tab.ScrollY = _scrollY;
            _tab.Zoom = _zoom;
        }

        CancelActiveInteraction();
        _activeSelection = null;
        _tab = tab;

        if (_tab == null)
        {
            _metrics = [];
            _pageBottoms = [];
            _contentWidthDip = 0;
            _contentHeightDip = 0;
            _scrollX = 0;
            _scrollY = 0;
            _lastReportedPage = -1;
            InvalidateVisual();
            ViewportStateChanged?.Invoke();
            return;
        }

        _zoom = Math.Clamp(_tab.Zoom > 0.05 ? _tab.Zoom : 1.0, MinZoom, MaxZoom);
        RebuildLayout();

        if (_tab.HasPendingFitWidth && ActualWidth > 120)
        {
            _tab.HasPendingFitWidth = false;
            FitWidth(resetScroll: false);
        }

        SetScroll(_tab.ScrollX, _tab.ScrollY, notify: true);
        _currentGeneration = _tab.Session.BumpRenderGeneration();
        UpdateCursor();
        ReportCurrentPageIfChanged();
        InvalidateVisual();
    }

    public void SetSpacePanActive(bool active)
    {
        _isSpaceHeld = active;
        UpdateCursor();
    }

    public void ClearSelection()
    {
        if (_activeSelection == null) return;
        _activeSelection = null;
        SelectionCompleted?.Invoke(null, Rect.Empty);
        InvalidateVisual();
    }

    public void SetScroll(double x, double y, bool notify = true)
    {
        var clampedX = Math.Clamp(x, 0, MaxScrollX);
        var clampedY = Math.Clamp(y, 0, MaxScrollY);

        var changed = Math.Abs(clampedX - _scrollX) > 0.1 || Math.Abs(clampedY - _scrollY) > 0.1;
        _scrollX = clampedX;
        _scrollY = clampedY;

        if (_tab != null)
        {
            _tab.ScrollX = _scrollX;
            _tab.ScrollY = _scrollY;
            if (changed)
                _currentGeneration = _tab.Session.BumpRenderGeneration();
        }

        ReportCurrentPageIfChanged();
        InvalidateVisual();
        if (notify)
            ViewportStateChanged?.Invoke();
    }

    public void ScrollBy(double dx, double dy) => SetScroll(_scrollX + dx, _scrollY + dy);

    public void SetZoom(double newZoom, Point? anchorScreenDip = null)
    {
        if (_tab == null) return;

        var clamped = Math.Clamp(newZoom, MinZoom, MaxZoom);
        if (Math.Abs(clamped - _zoom) < 0.001) return;

        var anchor = anchorScreenDip ?? new Point(ActualWidth * 0.5, ActualHeight * 0.5);
        var docRatioX = _contentWidthDip > 1 ? (_scrollX + anchor.X) / _contentWidthDip : 0.5;
        var docRatioY = _contentHeightDip > 1 ? (_scrollY + anchor.Y) / _contentHeightDip : 0.0;

        _zoom = clamped;
        _tab.Zoom = _zoom;
        RebuildLayout();

        var newScrollX = docRatioX * _contentWidthDip - anchor.X;
        var newScrollY = docRatioY * _contentHeightDip - anchor.Y;
        _currentGeneration = _tab.Session.BumpRenderGeneration();
        SetScroll(newScrollX, newScrollY, notify: true);
    }

    public void FitWidth(bool resetScroll = false)
    {
        if (_tab == null || _tab.Session.PageCount == 0 || ActualWidth < 60)
            return;

        var pageIdx = Math.Clamp(GetCurrentPageIndex(), 0, _tab.Session.PageCount - 1);
        var pageWidthDip100 = _tab.Session.PageSizes[pageIdx].WidthPt / BasePointsPerDip;
        var availableW = Math.Max(120, ActualWidth - HorizontalPaddingDip * 2);
        var targetZoom = availableW / pageWidthDip100;

        if (resetScroll)
        {
            _zoom = Math.Clamp(targetZoom, MinZoom, MaxZoom);
            _tab.Zoom = _zoom;
            RebuildLayout();
            SetScroll(0, 0);
        }
        else
        {
            SetZoom(targetZoom);
        }
    }

    public void FitPage()
    {
        if (_tab == null || _tab.Session.PageCount == 0 || ActualWidth < 60 || ActualHeight < 60)
            return;

        var pageIdx = Math.Clamp(GetCurrentPageIndex(), 0, _tab.Session.PageCount - 1);
        var sz = _tab.Session.PageSizes[pageIdx];
        var pageWDip100 = sz.WidthPt / BasePointsPerDip;
        var pageHDip100 = sz.HeightPt / BasePointsPerDip;

        var zoomW = (ActualWidth - HorizontalPaddingDip * 2) / pageWDip100;
        var zoomH = (ActualHeight - VerticalPaddingDip * 2) / pageHDip100;
        var target = Math.Min(zoomW, zoomH);

        _zoom = Math.Clamp(target, MinZoom, MaxZoom);
        _tab.Zoom = _zoom;
        RebuildLayout();
        JumpToPage(pageIdx, 0f);
    }

    public void JumpToPage(int pageIndex, float? normalizedY = null)
    {
        if (_tab == null || _metrics.Length == 0)
            return;

        var idx = Math.Clamp(pageIndex, 0, _metrics.Length - 1);
        var m = _metrics[idx];
        var yOffset = m.TopDip - 10.0;
        if (normalizedY.HasValue)
            yOffset = m.TopDip + Math.Clamp(normalizedY.Value, 0f, 1f) * m.HeightDip - 16.0;

        SetScroll(_scrollX, yOffset);
    }

    public void JumpToSearchMatch(SearchMatch match)
    {
        float? normY = match.Rects.Count > 0 ? Math.Max(0f, match.Rects[0].Top - 0.15f) : 0f;
        JumpToPage(match.PageIndex, normY);
        InvalidateVisual();
    }

    public int GetCurrentPageIndex()
    {
        if (_metrics.Length == 0)
            return 0;

        var probeY = _scrollY + Math.Min(ActualHeight * 0.35, 180.0);
        return FindFirstPageEndingAfter(probeY);
    }

    public HighlightAnnotation? CommitActiveSelectionAsHighlight()
    {
        if (_tab == null || _activeSelection == null || _activeSelection.IsEmpty)
            return null;

        var hl = new HighlightAnnotation
        {
            PageIndex = _activeSelection.PageIndex,
            ColorHex = _highlightColorHex,
            Opacity = 0.52f,
            Rects = [.. _activeSelection.Rects],
            SelectedText = _activeSelection.SelectedText
        };
        AnnotationAdded?.Invoke(hl);
        ClearSelection();
        InvalidateVisual();
        return hl;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_tab != null && _tab.HasPendingFitWidth && sizeInfo.NewSize.Width > 120)
        {
            _tab.HasPendingFitWidth = false;
            FitWidth(resetScroll: true);
        }
        else
        {
            _scrollX = Math.Clamp(_scrollX, 0, MaxScrollX);
            _scrollY = Math.Clamp(_scrollY, 0, MaxScrollY);
            ViewportStateChanged?.Invoke();
        }
        InvalidateVisual();
    }

    private void RebuildLayout()
    {
        if (_tab == null || _tab.Session.PageCount == 0)
        {
            _metrics = [];
            _pageBottoms = [];
            _contentWidthDip = 0;
            _contentHeightDip = 0;
            return;
        }

        var count = _tab.Session.PageCount;
        var metrics = new PageMetric[count];
        var bottoms = new double[count];
        var scale = _zoom / BasePointsPerDip;

        var y = VerticalPaddingDip;
        var maxW = 0.0;
        for (var i = 0; i < count; i++)
        {
            var sz = _tab.Session.PageSizes[i];
            var w = sz.WidthPt * scale;
            var h = sz.HeightPt * scale;
            metrics[i] = new PageMetric(y, h, w);
            bottoms[i] = y + h;
            if (w > maxW) maxW = w;
            y += h + PageGapDip;
        }

        _metrics = metrics;
        _pageBottoms = bottoms;
        _contentWidthDip = maxW + HorizontalPaddingDip * 2;
        _contentHeightDip = y - PageGapDip + VerticalPaddingDip;
    }

    private int FindFirstPageEndingAfter(double yDip)
    {
        if (_pageBottoms.Length == 0)
            return 0;

        var idx = Array.BinarySearch(_pageBottoms, yDip);
        if (idx < 0) idx = ~idx;
        return Math.Clamp(idx, 0, _pageBottoms.Length - 1);
    }

    private Rect GetPageScreenRectDip(int pageIndex)
    {
        var m = _metrics[pageIndex];
        var viewportW = Math.Max(ActualWidth, _contentWidthDip);
        var centeredLeft = (viewportW - m.WidthDip) * 0.5;
        return new Rect(centeredLeft - _scrollX, m.TopDip - _scrollY, m.WidthDip, m.HeightDip);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var widthDip = ActualWidth;
        var heightDip = ActualHeight;
        if (widthDip <= 1 || heightDip <= 1)
            return;

        var dpi = VisualTreeHelper.GetDpi(this);
        var scaleX = dpi.DpiScaleX;
        var scaleY = dpi.DpiScaleY;
        var pxW = Math.Max(1, (int)Math.Ceiling(widthDip * scaleX));
        var pxH = Math.Max(1, (int)Math.Ceiling(heightDip * scaleY));

        EnsureBackBuffer(pxW, pxH, dpi.PixelsPerInchX, dpi.PixelsPerInchY);
        if (_backBuffer == null)
            return;

        _backBuffer.Lock();
        try
        {
            var info = new SKImageInfo(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info, _backBuffer.BackBuffer, _backBuffer.BackBufferStride);
            if (surface != null)
            {
                var canvas = surface.Canvas;
                RenderFrame(canvas, pxW, pxH, scaleX, scaleY);
                canvas.Flush();
            }
            _backBuffer.AddDirtyRect(new Int32Rect(0, 0, pxW, pxH));
        }
        finally
        {
            _backBuffer.Unlock();
        }

        dc.DrawImage(_backBuffer, new Rect(0, 0, pxW / scaleX, pxH / scaleY));
    }

    private void EnsureBackBuffer(int pxW, int pxH, double dpiX, double dpiY)
    {
        if (_backBuffer != null && _backWidthPx == pxW && _backHeightPx == pxH)
            return;

        _backBuffer = new WriteableBitmap(pxW, pxH, dpiX, dpiY, PixelFormats.Pbgra32, null);
        _backWidthPx = pxW;
        _backHeightPx = pxH;
    }

    private void RenderFrame(SKCanvas canvas, int pxW, int pxH, double dpiScaleX, double dpiScaleY)
    {
        // Cool light neutral desktop canvas background
        canvas.Clear(new SKColor(232, 235, 240));

        if (_tab == null || _metrics.Length == 0)
            return;

        var viewTopDip = _scrollY;
        var viewBottomDip = _scrollY + pxH / dpiScaleY;
        var firstVisible = FindFirstPageEndingAfter(viewTopDip - 20);
        var lastVisible = firstVisible;
        while (lastVisible + 1 < _metrics.Length && _metrics[lastVisible + 1].TopDip <= viewBottomDip + 20)
            lastVisible++;

        var session = _tab.Session;
        var generation = _currentGeneration;
        var viewportPxRect = new SKRect(0, 0, pxW, pxH);

        // Prefetch low-res thumbnails for adjacent pages for silky fast scrolling
        var prefetchStart = Math.Max(0, firstVisible - 2);
        var prefetchEnd = Math.Min(_metrics.Length - 1, lastVisible + 3);
        for (var i = prefetchStart; i <= prefetchEnd; i++)
        {
            if (i < firstVisible || i > lastVisible)
            {
                session.RequestLowResRender(i, 260, OnBackgroundPageRendered);
            }
        }

        var searchMatches = _tab.SearchMatches;
        var activeSearchIdx = _tab.ActiveSearchMatchIndex;

        for (var pageIdx = firstVisible; pageIdx <= lastVisible; pageIdx++)
        {
            var rectDip = GetPageScreenRectDip(pageIdx);
            var pagePxRect = new SKRect(
                (float)(rectDip.Left * dpiScaleX),
                (float)(rectDip.Top * dpiScaleY),
                (float)(rectDip.Right * dpiScaleX),
                (float)(rectDip.Bottom * dpiScaleY));

            var fullWidthPx = Math.Max(16, (int)Math.Round(pagePxRect.Width));
            var fullHeightPx = Math.Max(16, (int)Math.Round(pagePxRect.Height));

            // Compute normalized visible region of this page
            var visLeft = Math.Clamp((viewportPxRect.Left - pagePxRect.Left) / pagePxRect.Width, 0f, 1f);
            var visTop = Math.Clamp((viewportPxRect.Top - pagePxRect.Top) / pagePxRect.Height, 0f, 1f);
            var visRight = Math.Clamp((viewportPxRect.Right - pagePxRect.Left) / pagePxRect.Width, 0f, 1f);
            var visBottom = Math.Clamp((viewportPxRect.Bottom - pagePxRect.Top) / pagePxRect.Height, 0f, 1f);
            var visRegion = new NormalizedRect(visLeft, visTop, visRight, visBottom);

            // Layer 1: Drop shadow + crisp white paper sheet
            var shadowOffset = (float)(3.0 * dpiScaleX);
            canvas.DrawRect(
                pagePxRect.Left + shadowOffset,
                pagePxRect.Top + shadowOffset,
                pagePxRect.Width,
                pagePxRect.Height,
                _shadowPaint);
            canvas.DrawRect(pagePxRect, _paperPaint);

            // Layer 2: Rendered PDF bitmap (exact high-res / tile, or fallback low-res preview)
            var (cached, exact) = session.Cache.TryGetBestBitmap(pageIdx, fullWidthPx, fullHeightPx, visRegion);
            if (cached != null)
            {
                using (cached)
                {
                    var destRect = new SKRect(
                        pagePxRect.Left + cached.NormalizedRegion.Left * pagePxRect.Width,
                        pagePxRect.Top + cached.NormalizedRegion.Top * pagePxRect.Height,
                        pagePxRect.Left + cached.NormalizedRegion.Right * pagePxRect.Width,
                        pagePxRect.Top + cached.NormalizedRegion.Bottom * pagePxRect.Height);

                    var sampling = exact
                        ? new SKSamplingOptions(SKFilterMode.Nearest)
                        : new SKSamplingOptions(SKFilterMode.Linear);
                    using var img = SKImage.FromBitmap(cached.Bitmap);
                    if (img != null)
                        canvas.DrawImage(img, destRect, sampling);
                }
            }
            else
            {
                session.RequestLowResRender(pageIdx, 260, OnBackgroundPageRendered);
            }

            if (!exact)
            {
                session.RequestHighResRender(pageIdx, fullWidthPx, fullHeightPx, visRegion, generation, OnBackgroundPageRendered);
            }

            canvas.DrawRect(pagePxRect, _pageBorderPaint);

            // Layer 3: Committed & preview fluorescent highlights (SKBlendMode.Multiply preserves sharp black text)
            var pageAnnots = _tab.GetPageAnnotations(pageIdx);
            foreach (var annot in pageAnnots)
            {
                if (annot is HighlightAnnotation hl)
                    DrawHighlight(canvas, pagePxRect, hl.Rects, hl.ColorHex, hl.Opacity);
            }
            if (_isHighlighting && _highlightPageIndex == pageIdx && _activeHighlightPreview is { Rects.Count: > 0 })
            {
                DrawHighlight(canvas, pagePxRect, _activeHighlightPreview.Rects, _highlightColorHex, 0.52f);
            }

            // Layer 4: Active text selection
            if (_activeSelection != null && !_activeSelection.IsEmpty && _activeSelection.PageIndex == pageIdx)
            {
                foreach (var nr in _activeSelection.Rects)
                    canvas.DrawRect(ToScreenRect(nr, pagePxRect), _selectionPaint);
            }

            // Layer 5: Search match highlights
            if (searchMatches.Count > 0)
            {
                for (var si = 0; si < searchMatches.Count; si++)
                {
                    var match = searchMatches[si];
                    if (match.PageIndex != pageIdx) continue;
                    var paint = si == activeSearchIdx ? _activeSearchPaint : _searchPaint;
                    foreach (var nr in match.Rects)
                        canvas.DrawRect(ToScreenRect(nr, pagePxRect), paint);
                }
            }

            // Layer 6: Committed & active smooth Bezier ink pen strokes
            var pageWidthPt = session.PageSizes[pageIdx].WidthPt;
            var pxPerPt = pageWidthPt > 0.1f ? pagePxRect.Width / pageWidthPt : (float)(_zoom * dpiScaleX);

            foreach (var annot in pageAnnots)
            {
                if (annot is InkAnnotation ink)
                    DrawInk(canvas, pagePxRect, ink.Points, ink.ColorHex, ink.StrokeWidthPt * pxPerPt);
            }
            if (_isInking && _inkPageIndex == pageIdx && _activeInkPoints.Count > 0)
            {
                DrawInk(canvas, pagePxRect, _activeInkPoints, _penColorHex, _penWidthPt * pxPerPt);
            }
        }
    }

    private void DrawHighlight(
        SKCanvas canvas,
        SKRect pageRect,
        IReadOnlyList<NormalizedRect> rects,
        string colorHex,
        float opacity)
    {
        var (r, g, b, _) = PdfAnnotationExporter.ParseHexColor(colorHex, 255);
        var alpha = (byte)Math.Clamp((int)Math.Round(opacity * 255), 30, 230);
        // Mix with white slightly so Multiply feels like a bright fluorescent marker while preserving dark text.
        _highlightPaint.Color = new SKColor((byte)r, (byte)g, (byte)b, alpha);

        foreach (var nr in rects)
        {
            var sr = ToScreenRect(nr, pageRect);
            canvas.DrawRoundRect(sr, 1.5f, 1.5f, _highlightPaint);
        }
    }

    private void DrawInk(
        SKCanvas canvas,
        SKRect pageRect,
        IReadOnlyList<NormalizedPoint> points,
        string colorHex,
        float strokeWidthPx)
    {
        if (points.Count == 0) return;

        var (r, g, b, a) = PdfAnnotationExporter.ParseHexColor(colorHex, 255);
        _inkPaint.Color = new SKColor((byte)r, (byte)g, (byte)b, (byte)a);
        _inkPaint.StrokeWidth = Math.Max(1.0f, strokeWidthPx);

        using var path = StrokeSmoother.BuildSmoothPath(points, pageRect);
        canvas.DrawPath(path, _inkPaint);
    }

    private static SKRect ToScreenRect(NormalizedRect nr, SKRect pageRect) => new(
        pageRect.Left + nr.Left * pageRect.Width,
        pageRect.Top + nr.Top * pageRect.Height,
        pageRect.Left + nr.Right * pageRect.Width,
        pageRect.Top + nr.Bottom * pageRect.Height);

    private void OnBackgroundPageRendered(int pageIndex)
    {
        Dispatcher.BeginInvoke(InvalidateVisual, System.Windows.Threading.DispatcherPriority.Render);
    }

    private void ReportCurrentPageIfChanged()
    {
        var current = GetCurrentPageIndex();
        if (_tab != null)
            _tab.CurrentPageIndex = current;
        if (current != _lastReportedPage)
        {
            _lastReportedPage = current;
            CurrentPageChanged?.Invoke(current);
        }
    }

    private bool HitTestPage(Point screenDip, out int pageIndex, out float nx, out float ny)
    {
        pageIndex = -1;
        nx = 0;
        ny = 0;
        if (_tab == null || _metrics.Length == 0)
            return false;

        var docY = screenDip.Y + _scrollY;
        var candidate = FindFirstPageEndingAfter(docY);
        var rect = GetPageScreenRectDip(candidate);
        if (rect.Width < 1 || rect.Height < 1)
            return false;

        if (!rect.Contains(screenDip))
            return false;

        pageIndex = candidate;
        nx = (float)Math.Clamp((screenDip.X - rect.Left) / rect.Width, 0.0, 1.0);
        ny = (float)Math.Clamp((screenDip.Y - rect.Top) / rect.Height, 0.0, 1.0);
        return true;
    }

    private async Task<PageTextLayout> GetOrLoadTextLayoutAsync(int pageIndex)
    {
        if (_tab == null)
            return PageTextLayout.Empty(pageIndex);

        var cached = _tab.Session.Cache.TryGetTextLayout(pageIndex);
        if (cached != null)
            return cached;

        return await _tab.Session.GetTextLayoutAsync(pageIndex);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (_tab == null) return;

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            var factor = e.Delta > 0 ? 1.14 : 1.0 / 1.14;
            SetZoom(_zoom * factor, e.GetPosition(this));
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            ScrollBy(-e.Delta * 0.75, 0);
        }
        else
        {
            ScrollBy(0, -e.Delta * 0.85);
        }
        e.Handled = true;
    }

    protected override async void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();

        if (_tab == null) return;
        var pos = e.GetPosition(this);

        if (_isSpaceHeld)
        {
            _isPanning = true;
            _panStartScreen = pos;
            _panStartScrollX = _scrollX;
            _panStartScrollY = _scrollY;
            CaptureMouse();
            UpdateCursor();
            e.Handled = true;
            return;
        }

        if (!HitTestPage(pos, out var pageIndex, out var nx, out var ny))
        {
            ClearSelection();
            return;
        }

        if (_toolMode == ReaderToolMode.Pen)
        {
            ClearSelection();
            _isInking = true;
            _inkPageIndex = pageIndex;
            _activeInkPoints.Clear();
            _activeInkPoints.Add(new NormalizedPoint(nx, ny));
            CaptureMouse();
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (_toolMode == ReaderToolMode.Eraser)
        {
            ClearSelection();
            _isErasing = true;
            _erasedInDrag.Clear();
            CaptureMouse();
            EraseAt(pageIndex, nx, ny);
            e.Handled = true;
            return;
        }

        if (_toolMode == ReaderToolMode.Highlighter)
        {
            ClearSelection();
            var layout = await GetOrLoadTextLayoutAsync(pageIndex);
            if (_tab == null || Mouse.LeftButton != MouseButtonState.Pressed)
                return;

            _interactionLayout = layout;
            _highlightPageIndex = pageIndex;
            _highlighter = LineLockedHighlighter.Begin(layout, nx, ny);
            _activeHighlightPreview = _highlighter.Update(nx, ny);
            _isHighlighting = true;
            CaptureMouse();
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        // Select mode
        if (e.ClickCount == 2)
        {
            var layout = await GetOrLoadTextLayoutAsync(pageIndex);
            if (_tab == null) return;

            var wordSel = TextSelector.SelectWordAt(layout, nx, ny);
            _activeSelection = wordSel.IsEmpty ? null : wordSel;
            InvalidateVisual();
            NotifySelectionCompleted();
            e.Handled = true;
            return;
        }

        var selLayout = await GetOrLoadTextLayoutAsync(pageIndex);
        if (_tab == null) return;

        var hitChar = TextSelector.HitTestCharIndex(selLayout, nx, ny);
        if (hitChar < 0)
        {
            ClearSelection();
            return;
        }

        _interactionLayout = selLayout;
        _selectionPageIndex = pageIndex;
        _selectionAnchorChar = hitChar;
        _activeSelection = null;
        _isSelecting = true;
        if (Mouse.LeftButton == MouseButtonState.Pressed)
            CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_tab == null) return;

        var pos = e.GetPosition(this);

        if (_isPanning)
        {
            var dx = pos.X - _panStartScreen.X;
            var dy = pos.Y - _panStartScreen.Y;
            SetScroll(_panStartScrollX - dx, _panStartScrollY - dy);
            return;
        }

        if (_isInking && _inkPageIndex >= 0)
        {
            var (nx, ny) = ProjectOntoPage(pos, _inkPageIndex);
            var last = _activeInkPoints[^1];
            if ((nx - last.X) * (nx - last.X) + (ny - last.Y) * (ny - last.Y) > 0.000001f)
            {
                _activeInkPoints.Add(new NormalizedPoint(nx, ny));
                InvalidateVisual();
            }
            return;
        }

        if (_isErasing)
        {
            if (HitTestPage(pos, out var pIdx, out var nx, out var ny))
                EraseAt(pIdx, nx, ny);
            return;
        }

        if (_isHighlighting && _highlighter != null && _highlightPageIndex >= 0)
        {
            var (nx, ny) = ProjectOntoPage(pos, _highlightPageIndex);
            _activeHighlightPreview = _highlighter.Update(nx, ny);
            InvalidateVisual();
            return;
        }

        if (_isSelecting && _interactionLayout != null && _selectionPageIndex >= 0)
        {
            var (nx, ny) = ProjectOntoPage(pos, _selectionPageIndex);
            var activeChar = TextSelector.HitTestCharIndex(_interactionLayout, nx, ny);
            if (activeChar >= 0)
            {
                _activeSelection = TextSelector.SelectRange(_interactionLayout, _selectionAnchorChar, activeChar);
                InvalidateVisual();
            }
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);

        if (_isPanning)
        {
            _isPanning = false;
            ReleaseMouseCapture();
            UpdateCursor();
            return;
        }

        if (_isInking && _tab != null && _inkPageIndex >= 0)
        {
            _isInking = false;
            ReleaseMouseCapture();
            var smoothed = StrokeSmoother.FilterJitter(_activeInkPoints);
            if (smoothed.Count >= 1)
            {
                var ink = new InkAnnotation
                {
                    PageIndex = _inkPageIndex,
                    ColorHex = _penColorHex,
                    StrokeWidthPt = _penWidthPt,
                    Points = smoothed
                };
                AnnotationAdded?.Invoke(ink);
            }
            _activeInkPoints.Clear();
            _inkPageIndex = -1;
            InvalidateVisual();
            return;
        }

        if (_isErasing)
        {
            _isErasing = false;
            var removedAny = _erasedInDrag.Count > 0;
            _erasedInDrag.Clear();
            ReleaseMouseCapture();
            if (removedAny)
                AnnotationBatchChanged?.Invoke();
            return;
        }

        if (_isHighlighting && _tab != null && _highlightPageIndex >= 0)
        {
            _isHighlighting = false;
            ReleaseMouseCapture();
            if (_activeHighlightPreview is { Rects.Count: > 0 })
            {
                var hl = new HighlightAnnotation
                {
                    PageIndex = _highlightPageIndex,
                    ColorHex = _highlightColorHex,
                    Opacity = 0.52f,
                    Rects = [.. _activeHighlightPreview.Rects],
                    SelectedText = _activeHighlightPreview.SelectedText
                };
                AnnotationAdded?.Invoke(hl);
            }
            _highlighter = null;
            _activeHighlightPreview = null;
            _highlightPageIndex = -1;
            _interactionLayout = null;
            InvalidateVisual();
            return;
        }

        if (_isSelecting)
        {
            _isSelecting = false;
            ReleaseMouseCapture();
            _interactionLayout = null;
            if (_activeSelection == null || _activeSelection.IsEmpty)
            {
                _activeSelection = null;
                SelectionCompleted?.Invoke(null, Rect.Empty);
            }
            else
            {
                NotifySelectionCompleted();
            }
            InvalidateVisual();
        }
    }

    private void EraseAt(int pageIndex, float nx, float ny)
    {
        if (_tab == null) return;
        var annots = _tab.GetPageAnnotations(pageIndex).ToList();
        var aspect = _tab.Session.PageSizes[pageIndex].AspectRatio;

        foreach (var annot in annots)
        {
            if (_erasedInDrag.Contains(annot.Id))
                continue;

            var hit = annot switch
            {
                InkAnnotation ink => StrokeSmoother.HitTestInk(ink, nx, ny, aspect),
                HighlightAnnotation hl => StrokeSmoother.HitTestHighlight(hl, nx, ny),
                _ => false
            };

            if (hit)
            {
                _erasedInDrag.Add(annot.Id);
                AnnotationRemoved?.Invoke(annot);
                InvalidateVisual();
            }
        }
    }

    private (float nx, float ny) ProjectOntoPage(Point screenDip, int pageIndex)
    {
        var rect = GetPageScreenRectDip(pageIndex);
        if (rect.Width < 1 || rect.Height < 1)
            return (0f, 0f);
        var nx = (float)Math.Clamp((screenDip.X - rect.Left) / rect.Width, 0.0, 1.0);
        var ny = (float)Math.Clamp((screenDip.Y - rect.Top) / rect.Height, 0.0, 1.0);
        return (nx, ny);
    }

    private void NotifySelectionCompleted()
    {
        if (_activeSelection == null || _activeSelection.IsEmpty || _metrics.Length == 0)
        {
            SelectionCompleted?.Invoke(null, Rect.Empty);
            return;
        }

        var pageRect = GetPageScreenRectDip(_activeSelection.PageIndex);
        var union = NormalizedRect.Empty;
        foreach (var r in _activeSelection.Rects)
            union = NormalizedRect.Union(union, r);

        var anchorDip = new Rect(
            pageRect.Left + union.Left * pageRect.Width,
            pageRect.Top + union.Top * pageRect.Height,
            union.Width * pageRect.Width,
            union.Height * pageRect.Height);

        SelectionCompleted?.Invoke(_activeSelection, anchorDip);
    }

    private void CancelActiveInteraction()
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
        _isPanning = false;
        _isSelecting = false;
        _isHighlighting = false;
        _isInking = false;
        _isErasing = false;
        _highlighter = null;
        _activeHighlightPreview = null;
        _activeInkPoints.Clear();
        _interactionLayout = null;
    }

    private void UpdateCursor()
    {
        if (_isPanning)
            Cursor = Cursors.ScrollAll;
        else if (_isSpaceHeld)
            Cursor = Cursors.Hand;
        else
            Cursor = _toolMode switch
            {
                ReaderToolMode.Select => Cursors.IBeam,
                ReaderToolMode.Highlighter => Cursors.IBeam,
                ReaderToolMode.Pen => Cursors.Cross,
                ReaderToolMode.Eraser => Cursors.No,
                _ => Cursors.Arrow
            };
    }
}
