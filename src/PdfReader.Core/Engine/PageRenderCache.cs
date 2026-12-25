using PdfReader.Core.Models;
using PdfReader.Core.Text;
using SkiaSharp;

namespace PdfReader.Core.Engine;

/// <summary>
/// Reference-counted rendered page bitmap so UI rendering never hits a disposed SKBitmap
/// when background eviction runs concurrently during rapid scrolling.
/// </summary>
public sealed class CachedPageBitmap : IDisposable
{
    public int PageIndex { get; }
    public int FullWidthPx { get; }
    public int FullHeightPx { get; }
    /// <summary>Normalized sub-rectangle of the page covered by this bitmap (full page = [0,0,1,1]).</summary>
    public NormalizedRect NormalizedRegion { get; }
    public SKBitmap Bitmap { get; }
    public long ByteSize { get; }
    public bool IsFullPage =>
        NormalizedRegion.Left <= 0.001f && NormalizedRegion.Top <= 0.001f &&
        NormalizedRegion.Right >= 0.999f && NormalizedRegion.Bottom >= 0.999f;

    private int _refCount = 1;

    public CachedPageBitmap(
        int pageIndex,
        int fullWidthPx,
        int fullHeightPx,
        NormalizedRect normalizedRegion,
        SKBitmap bitmap)
    {
        PageIndex = pageIndex;
        FullWidthPx = fullWidthPx;
        FullHeightPx = fullHeightPx;
        NormalizedRegion = normalizedRegion;
        Bitmap = bitmap;
        ByteSize = Math.Max(1, bitmap.ByteCount);
    }

    public bool TryAddRef()
    {
        while (true)
        {
            var current = Volatile.Read(ref _refCount);
            if (current <= 0)
                return false;
            if (Interlocked.CompareExchange(ref _refCount, current + 1, current) == current)
                return true;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Decrement(ref _refCount) == 0)
        {
            Bitmap.Dispose();
        }
    }
}

public readonly record struct FullPageKey(int PageIndex, int WidthPx, int HeightPx);

/// <summary>
/// Thread-safe LRU cache holding low-res thumbnails, byte-budgeted high-res pages,
/// high-zoom viewport tile, and extracted text layouts.
/// </summary>
public sealed class PageRenderCache : IDisposable
{
    private readonly object _lock = new();
    private readonly int _maxLowResPages;
    private readonly long _maxHighResBytes;
    private readonly int _maxTextLayouts;

    private readonly Dictionary<int, LinkedListNode<(int Key, CachedPageBitmap Value)>> _lowResMap = new();
    private readonly LinkedList<(int Key, CachedPageBitmap Value)> _lowResList = new();

    private readonly Dictionary<FullPageKey, LinkedListNode<(FullPageKey Key, CachedPageBitmap Value)>> _highResMap = new();
    private readonly LinkedList<(FullPageKey Key, CachedPageBitmap Value)> _highResList = new();
    private long _highResBytes;

    // For very high zoom, keep a small LRU of viewport crop tiles (up to 6).
    private readonly List<CachedPageBitmap> _tiles = [];
    private const int MaxTiles = 6;

    private readonly Dictionary<int, LinkedListNode<(int Key, PageTextLayout Value)>> _textMap = new();
    private readonly LinkedList<(int Key, PageTextLayout Value)> _textList = new();

    public PageRenderCache(
        int maxLowResPages = 80,
        long maxHighResBytes = 180L * 1024 * 1024,
        int maxTextLayouts = 16)
    {
        _maxLowResPages = maxLowResPages;
        _maxHighResBytes = maxHighResBytes;
        _maxTextLayouts = maxTextLayouts;
    }

    public CachedPageBitmap? TryGetLowRes(int pageIndex)
    {
        lock (_lock)
        {
            if (!_lowResMap.TryGetValue(pageIndex, out var node))
                return null;
            _lowResList.Remove(node);
            _lowResList.AddFirst(node);
            return node.Value.Value.TryAddRef() ? node.Value.Value : null;
        }
    }

    public bool HasLowRes(int pageIndex)
    {
        lock (_lock) return _lowResMap.ContainsKey(pageIndex);
    }

    public void PutLowRes(CachedPageBitmap bitmap)
    {
        List<CachedPageBitmap>? toDispose = null;
        lock (_lock)
        {
            if (_lowResMap.TryGetValue(bitmap.PageIndex, out var existing))
            {
                _lowResList.Remove(existing);
                (toDispose ??= []).Add(existing.Value.Value);
                _lowResMap.Remove(bitmap.PageIndex);
            }

            var node = _lowResList.AddFirst((bitmap.PageIndex, bitmap));
            _lowResMap[bitmap.PageIndex] = node;

            while (_lowResList.Count > _maxLowResPages && _lowResList.Last is { } last)
            {
                _lowResList.RemoveLast();
                _lowResMap.Remove(last.Value.Key);
                (toDispose ??= []).Add(last.Value.Value);
            }
        }
        DisposeAll(toDispose);
    }

    public CachedPageBitmap? TryGetHighResExact(int pageIndex, int widthPx, int heightPx)
    {
        var key = new FullPageKey(pageIndex, widthPx, heightPx);
        lock (_lock)
        {
            if (!_highResMap.TryGetValue(key, out var node))
                return null;
            _highResList.Remove(node);
            _highResList.AddFirst(node);
            return node.Value.Value.TryAddRef() ? node.Value.Value : null;
        }
    }

    public bool HasHighResExact(int pageIndex, int widthPx, int heightPx)
    {
        var key = new FullPageKey(pageIndex, widthPx, heightPx);
        lock (_lock) return _highResMap.ContainsKey(key);
    }

    /// <summary>
    /// Returns the best available cached bitmap for a page matching the requested full size and visible region.
    /// ExactMatch is true when no higher-res re-render is required.
    /// </summary>
    public (CachedPageBitmap? Bitmap, bool ExactMatch) TryGetBestBitmap(
        int pageIndex,
        int desiredFullWidthPx,
        int desiredFullHeightPx,
        NormalizedRect visibleRegion)
    {
        lock (_lock)
        {
            // 1. Exact full-page high-res match
            var exactKey = new FullPageKey(pageIndex, desiredFullWidthPx, desiredFullHeightPx);
            if (_highResMap.TryGetValue(exactKey, out var exactNode))
            {
                _highResList.Remove(exactNode);
                _highResList.AddFirst(exactNode);
                if (exactNode.Value.Value.TryAddRef())
                    return (exactNode.Value.Value, true);
            }

            // 2. High-zoom tile covering the visible region at the exact target resolution
            for (var i = _tiles.Count - 1; i >= 0; i--)
            {
                var tile = _tiles[i];
                if (tile.PageIndex == pageIndex &&
                    tile.FullWidthPx == desiredFullWidthPx &&
                    tile.FullHeightPx == desiredFullHeightPx &&
                    Covers(tile.NormalizedRegion, visibleRegion))
                {
                    if (tile.TryAddRef())
                    {
                        _tiles.RemoveAt(i);
                        _tiles.Add(tile);
                        return (tile, true);
                    }
                }
            }

            // 3. Any close high-res bitmap for the same page (prevents flicker during zoom)
            CachedPageBitmap? fallbackHigh = null;
            var bestDiff = int.MaxValue;
            foreach (var entry in _highResList)
            {
                if (entry.Key.PageIndex != pageIndex)
                    continue;
                var diff = Math.Abs(entry.Key.WidthPx - desiredFullWidthPx);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    fallbackHigh = entry.Value;
                }
            }
            if (fallbackHigh != null && fallbackHigh.TryAddRef())
                return (fallbackHigh, false);

            // 4. Low-res thumbnail for instant scroll feedback
            if (_lowResMap.TryGetValue(pageIndex, out var lowNode) && lowNode.Value.Value.TryAddRef())
                return (lowNode.Value.Value, false);

            return (null, false);
        }
    }

    public void PutHighRes(CachedPageBitmap bitmap)
    {
        List<CachedPageBitmap>? toDispose = null;
        var key = new FullPageKey(bitmap.PageIndex, bitmap.FullWidthPx, bitmap.FullHeightPx);
        lock (_lock)
        {
            if (_highResMap.TryGetValue(key, out var existing))
            {
                _highResList.Remove(existing);
                _highResBytes -= existing.Value.Value.ByteSize;
                (toDispose ??= []).Add(existing.Value.Value);
                _highResMap.Remove(key);
            }

            var node = _highResList.AddFirst((key, bitmap));
            _highResMap[key] = node;
            _highResBytes += bitmap.ByteSize;

            while (_highResBytes > _maxHighResBytes && _highResList.Count > 1 && _highResList.Last is { } last)
            {
                _highResList.RemoveLast();
                _highResMap.Remove(last.Value.Key);
                _highResBytes -= last.Value.Value.ByteSize;
                (toDispose ??= []).Add(last.Value.Value);
            }
        }
        DisposeAll(toDispose);
    }

    public void PutTile(CachedPageBitmap tile)
    {
        List<CachedPageBitmap>? toDispose = null;
        lock (_lock)
        {
            _tiles.Add(tile);
            while (_tiles.Count > MaxTiles)
            {
                (toDispose ??= []).Add(_tiles[0]);
                _tiles.RemoveAt(0);
            }
        }
        DisposeAll(toDispose);
    }

    public PageTextLayout? TryGetTextLayout(int pageIndex)
    {
        lock (_lock)
        {
            if (!_textMap.TryGetValue(pageIndex, out var node))
                return null;
            _textList.Remove(node);
            _textList.AddFirst(node);
            return node.Value.Value;
        }
    }

    public void PutTextLayout(PageTextLayout layout)
    {
        lock (_lock)
        {
            if (_textMap.TryGetValue(layout.PageIndex, out var existing))
            {
                _textList.Remove(existing);
                _textMap.Remove(layout.PageIndex);
            }

            var node = _textList.AddFirst((layout.PageIndex, layout));
            _textMap[layout.PageIndex] = node;

            while (_textList.Count > _maxTextLayouts && _textList.Last is { } last)
            {
                _textList.RemoveLast();
                _textMap.Remove(last.Value.Key);
            }
        }
    }

    private static bool Covers(NormalizedRect container, NormalizedRect inner)
    {
        const float eps = 0.002f;
        return container.Left <= inner.Left + eps &&
               container.Top <= inner.Top + eps &&
               container.Right >= inner.Right - eps &&
               container.Bottom >= inner.Bottom - eps;
    }

    private static void DisposeAll(List<CachedPageBitmap>? list)
    {
        if (list == null) return;
        foreach (var item in list)
            item.Dispose();
    }

    public void Dispose()
    {
        List<CachedPageBitmap> all = [];
        lock (_lock)
        {
            foreach (var n in _lowResList) all.Add(n.Value);
            _lowResList.Clear();
            _lowResMap.Clear();

            foreach (var n in _highResList) all.Add(n.Value);
            _highResList.Clear();
            _highResMap.Clear();
            _highResBytes = 0;

            all.AddRange(_tiles);
            _tiles.Clear();

            _textList.Clear();
            _textMap.Clear();
        }
        DisposeAll(all);
    }
}
