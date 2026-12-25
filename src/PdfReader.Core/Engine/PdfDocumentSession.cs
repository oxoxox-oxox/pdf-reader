using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using PdfReader.Core.Models;
using PdfReader.Core.Text;
using SkiaSharp;

namespace PdfReader.Core.Engine;

/// <summary>
/// Manages an open PDF document via PDFium custom streaming access (Unicode-safe paths, low RAM).
/// Supports fast 1000-page geometry scan, outline extraction, low/high-res async rendering,
/// viewport crop tiling at high zoom, normalized coordinate mapping, text extraction, and search.
/// </summary>
public sealed class PdfDocumentSession : IAsyncDisposable, IDisposable
{
    public const int MaxFullPageWidthPx = 2400;
    public const int MaxFullPageHeightPx = 3200;
    private const int VirtualDeviceExtent = 100000;

    public string FilePath { get; }
    public string FileName { get; }
    public string DocumentHash { get; }
    public int PageCount { get; }
    public IReadOnlyList<PageSizeInfo> PageSizes { get; }
    public IReadOnlyList<BookmarkNode> Bookmarks { get; }
    public PageRenderCache Cache { get; } = new();

    private IntPtr _docHandle;
    private FileStream? _fileStream;
    private readonly object _streamLock = new();
    private PdfiumNative.GetBlockDelegate? _getBlockDelegate;
    private GCHandle _selfHandle;
    private int _disposed;
    private long _renderGeneration;

    private readonly HashSet<FullPageKey> _inFlightHigh = [];
    private readonly HashSet<int> _inFlightLow = [];
    private readonly HashSet<string> _inFlightTiles = [];
    private readonly object _inFlightLock = new();

    private PdfDocumentSession(
        string filePath,
        string docHash,
        IntPtr docHandle,
        FileStream fileStream,
        PdfiumNative.GetBlockDelegate getBlockDelegate,
        GCHandle selfHandle,
        PageSizeInfo[] pageSizes,
        List<BookmarkNode> bookmarks)
    {
        FilePath = filePath;
        FileName = Path.GetFileName(filePath);
        DocumentHash = docHash;
        _docHandle = docHandle;
        _fileStream = fileStream;
        _getBlockDelegate = getBlockDelegate;
        _selfHandle = selfHandle;
        PageCount = pageSizes.Length;
        PageSizes = pageSizes;
        Bookmarks = bookmarks;
    }

    public static async Task<PdfDocumentSession> OpenAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("找不到指定的 PDF 文件。", fullPath);

        var hash = await Task.Run(() => ComputeFastDocumentHash(fullPath), cancellationToken)
            .ConfigureAwait(false);

        return await PdfiumWorker.Shared.RunAsync(() =>
        {
            var fs = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 64 * 1024,
                useAsync: false);

            var fileLen = fs.Length;
            if (fileLen <= 0 || fileLen > uint.MaxValue)
            {
                fs.Dispose();
                throw new InvalidDataException("PDF 文件为空或超出支持的大小范围 (4GB)。");
            }

            var holder = new StreamHolder(fs);
            var selfHandle = GCHandle.Alloc(holder);
            PdfiumNative.GetBlockDelegate getBlock = ReadStreamBlock;

            var access = new PdfiumNative.FPDF_FILEACCESS
            {
                m_FileLen = (uint)fileLen,
                m_GetBlock = Marshal.GetFunctionPointerForDelegate(getBlock),
                m_Param = GCHandle.ToIntPtr(selfHandle)
            };

            var doc = PdfiumNative.FPDF_LoadCustomDocument(ref access, IntPtr.Zero);
            if (doc == IntPtr.Zero)
            {
                var err = PdfiumNative.FPDF_GetLastError();
                selfHandle.Free();
                fs.Dispose();
                throw new InvalidDataException(FormatPdfiumError(err));
            }

            var pageCount = PdfiumNative.FPDF_GetPageCount(doc);
            var sizes = new PageSizeInfo[pageCount];
            for (var i = 0; i < pageCount; i++)
            {
                if (PdfiumNative.FPDF_GetPageSizeByIndexF(doc, i, out var s) != 0 &&
                    s.Width > 0.1f && s.Height > 0.1f)
                {
                    sizes[i] = new PageSizeInfo(s.Width, s.Height);
                }
                else
                {
                    sizes[i] = new PageSizeInfo(595.28f, 841.89f); // A4 fallback
                }
            }

            var bookmarks = ExtractBookmarks(doc, pageCount, sizes);
            return new PdfDocumentSession(fullPath, hash, doc, fs, getBlock, selfHandle, sizes, bookmarks);
        }, priority: 0, cancellationToken).ConfigureAwait(false);
    }

    public long BumpRenderGeneration() => Interlocked.Increment(ref _renderGeneration);
    public long CurrentRenderGeneration => Volatile.Read(ref _renderGeneration);

    /// <summary>
    /// Requests an asynchronous low-res thumbnail render (for instant non-blank scrolling).
    /// Returns true if a new job was queued.
    /// </summary>
    public bool RequestLowResRender(int pageIndex, int targetWidthPx, Action<int> onRendered)
    {
        if (IsDisposed || pageIndex < 0 || pageIndex >= PageCount)
            return false;
        if (Cache.HasLowRes(pageIndex))
            return false;

        lock (_inFlightLock)
        {
            if (!_inFlightLow.Add(pageIndex))
                return false;
        }

        var size = PageSizes[pageIndex];
        var w = Math.Clamp(targetWidthPx, 120, 420);
        var h = Math.Max(1, (int)Math.Round(w / size.AspectRatio));

        _ = PdfiumWorker.Shared.RunAsync(() =>
        {
            try
            {
                if (IsDisposed || Cache.HasLowRes(pageIndex))
                    return;

                var bmp = RenderFullPageInternal(pageIndex, w, h, lcdText: false);
                if (bmp != null)
                {
                    Cache.PutLowRes(bmp);
                    onRendered(pageIndex);
                }
            }
            finally
            {
                lock (_inFlightLock)
                    _inFlightLow.Remove(pageIndex);
            }
        }, priority: 2);

        return true;
    }

    /// <summary>
    /// Requests an asynchronous crisp high-res render (or viewport crop tile when zoomed deeply).
    /// Drops stale requests automatically if generation changes before execution.
    /// </summary>
    public void RequestHighResRender(
        int pageIndex,
        int fullWidthPx,
        int fullHeightPx,
        NormalizedRect visibleRegion,
        long generation,
        Action<int> onRendered)
    {
        if (IsDisposed || pageIndex < 0 || pageIndex >= PageCount)
            return;

        fullWidthPx = Math.Max(16, fullWidthPx);
        fullHeightPx = Math.Max(16, fullHeightPx);

        var needsTile = fullWidthPx > MaxFullPageWidthPx || fullHeightPx > MaxFullPageHeightPx;
        if (!needsTile)
        {
            var key = new FullPageKey(pageIndex, fullWidthPx, fullHeightPx);
            if (Cache.HasHighResExact(pageIndex, fullWidthPx, fullHeightPx))
                return;

            lock (_inFlightLock)
            {
                if (!_inFlightHigh.Add(key))
                    return;
            }

            _ = PdfiumWorker.Shared.RunAsync(() =>
            {
                try
                {
                    if (IsDisposed || generation != CurrentRenderGeneration)
                        return;
                    if (Cache.HasHighResExact(pageIndex, fullWidthPx, fullHeightPx))
                        return;

                    var bmp = RenderFullPageInternal(pageIndex, fullWidthPx, fullHeightPx, lcdText: true);
                    if (bmp != null)
                    {
                        Cache.PutHighRes(bmp);
                        onRendered(pageIndex);
                    }
                }
                finally
                {
                    lock (_inFlightLock)
                        _inFlightHigh.Remove(key);
                }
            }, priority: 1);
            return;
        }

        // High-zoom tiled crop with modest margin around visible region
        var padRegion = visibleRegion.Inflate(0.08f, 0.08f).Clamp();
        if (padRegion.IsEmpty)
            return;

        var tileKey = $"{pageIndex}:{fullWidthPx}x{fullHeightPx}:{padRegion.Left:F2},{padRegion.Top:F2},{padRegion.Right:F2},{padRegion.Bottom:F2}";
        lock (_inFlightLock)
        {
            if (!_inFlightTiles.Add(tileKey))
                return;
        }

        _ = PdfiumWorker.Shared.RunAsync(() =>
        {
            try
            {
                if (IsDisposed || generation != CurrentRenderGeneration)
                    return;

                var tile = RenderRegionTileInternal(pageIndex, fullWidthPx, fullHeightPx, padRegion);
                if (tile != null)
                {
                    Cache.PutTile(tile);
                    onRendered(pageIndex);
                }
            }
            finally
            {
                lock (_inFlightLock)
                    _inFlightTiles.Remove(tileKey);
            }
        }, priority: 1);
    }

    public Task<CachedPageBitmap?> RenderPageAsync(int pageIndex, int widthPx, int heightPx, CancellationToken ct = default)
    {
        return PdfiumWorker.Shared.RunAsync(() =>
        {
            if (IsDisposed || pageIndex < 0 || pageIndex >= PageCount)
                return null;
            return RenderFullPageInternal(pageIndex, Math.Max(1, widthPx), Math.Max(1, heightPx), lcdText: true);
        }, priority: 1, ct);
    }

    private CachedPageBitmap? RenderFullPageInternal(int pageIndex, int widthPx, int heightPx, bool lcdText)
    {
        if (IsDisposed) return null;
        var page = PdfiumNative.FPDF_LoadPage(_docHandle, pageIndex);
        if (page == IntPtr.Zero) return null;

        try
        {
            var info = new SKImageInfo(widthPx, heightPx, SKColorType.Bgra8888, SKAlphaType.Premul);
            var bitmap = new SKBitmap(info);
            var ptr = bitmap.GetPixels();
            var stride = bitmap.RowBytes;

            var fpdfBitmap = PdfiumNative.FPDFBitmap_CreateEx(widthPx, heightPx, PdfiumNative.FPDFBitmap_BGRA, ptr, stride);
            if (fpdfBitmap == IntPtr.Zero)
            {
                bitmap.Dispose();
                return null;
            }

            try
            {
                PdfiumNative.FPDFBitmap_FillRect(fpdfBitmap, 0, 0, widthPx, heightPx, 0xFFFFFFFF);
                var flags = PdfiumNative.FPDF_ANNOT | (lcdText ? PdfiumNative.FPDF_LCD_TEXT : 0);
                PdfiumNative.FPDF_RenderPageBitmap(fpdfBitmap, page, 0, 0, widthPx, heightPx, 0, flags);
            }
            finally
            {
                PdfiumNative.FPDFBitmap_Destroy(fpdfBitmap);
            }

            return new CachedPageBitmap(
                pageIndex,
                widthPx,
                heightPx,
                new NormalizedRect(0f, 0f, 1f, 1f),
                bitmap);
        }
        finally
        {
            PdfiumNative.FPDF_ClosePage(page);
        }
    }

    private CachedPageBitmap? RenderRegionTileInternal(
        int pageIndex,
        int fullWidthPx,
        int fullHeightPx,
        NormalizedRect region)
    {
        if (IsDisposed) return null;
        var page = PdfiumNative.FPDF_LoadPage(_docHandle, pageIndex);
        if (page == IntPtr.Zero) return null;

        try
        {
            var startPxX = (int)Math.Floor(region.Left * fullWidthPx);
            var startPxY = (int)Math.Floor(region.Top * fullHeightPx);
            var endPxX = (int)Math.Ceiling(region.Right * fullWidthPx);
            var endPxY = (int)Math.Ceiling(region.Bottom * fullHeightPx);

            var tileW = Math.Clamp(endPxX - startPxX, 1, 3200);
            var tileH = Math.Clamp(endPxY - startPxY, 1, 3200);

            var pageW = PdfiumNative.FPDF_GetPageWidthF(page);
            var pageH = PdfiumNative.FPDF_GetPageHeightF(page);
            if (pageW <= 0.1f || pageH <= 0.1f)
                return null;

            var scaleX = fullWidthPx / pageW;
            var scaleY = fullHeightPx / pageH;

            // Map page coordinates (origin bottom-left) to tile pixel space (origin top-left).
            var matrix = new PdfiumNative.FS_MATRIX
            {
                A = scaleX,
                B = 0f,
                C = 0f,
                D = -scaleY,
                E = -startPxX,
                F = fullHeightPx - startPxY
            };

            var clipping = new PdfiumNative.FS_RECTF
            {
                Left = 0f,
                Top = 0f,
                Right = tileW,
                Bottom = tileH
            };

            var info = new SKImageInfo(tileW, tileH, SKColorType.Bgra8888, SKAlphaType.Premul);
            var bitmap = new SKBitmap(info);
            var fpdfBitmap = PdfiumNative.FPDFBitmap_CreateEx(
                tileW, tileH, PdfiumNative.FPDFBitmap_BGRA, bitmap.GetPixels(), bitmap.RowBytes);
            if (fpdfBitmap == IntPtr.Zero)
            {
                bitmap.Dispose();
                return null;
            }

            try
            {
                PdfiumNative.FPDFBitmap_FillRect(fpdfBitmap, 0, 0, tileW, tileH, 0xFFFFFFFF);
                PdfiumNative.FPDF_RenderPageBitmapWithMatrix(
                    fpdfBitmap, page, ref matrix, ref clipping, PdfiumNative.FPDF_ANNOT | PdfiumNative.FPDF_LCD_TEXT);
            }
            finally
            {
                PdfiumNative.FPDFBitmap_Destroy(fpdfBitmap);
            }

            var actualRegion = new NormalizedRect(
                startPxX / (float)fullWidthPx,
                startPxY / (float)fullHeightPx,
                (startPxX + tileW) / (float)fullWidthPx,
                (startPxY + tileH) / (float)fullHeightPx).Clamp();

            return new CachedPageBitmap(pageIndex, fullWidthPx, fullHeightPx, actualRegion, bitmap);
        }
        finally
        {
            PdfiumNative.FPDF_ClosePage(page);
        }
    }

    public Task<PageTextLayout> GetTextLayoutAsync(int pageIndex, CancellationToken ct = default)
    {
        if (pageIndex < 0 || pageIndex >= PageCount)
            return Task.FromResult(PageTextLayout.Empty(pageIndex));

        var cached = Cache.TryGetTextLayout(pageIndex);
        if (cached != null)
            return Task.FromResult(cached);

        return PdfiumWorker.Shared.RunAsync(() =>
        {
            if (IsDisposed)
                return PageTextLayout.Empty(pageIndex);

            var recheck = Cache.TryGetTextLayout(pageIndex);
            if (recheck != null)
                return recheck;

            var layout = ExtractTextLayoutInternal(pageIndex);
            Cache.PutTextLayout(layout);
            return layout;
        }, priority: 1, ct);
    }

    private PageTextLayout ExtractTextLayoutInternal(int pageIndex)
    {
        var page = PdfiumNative.FPDF_LoadPage(_docHandle, pageIndex);
        if (page == IntPtr.Zero)
            return PageTextLayout.Empty(pageIndex);

        try
        {
            var textPage = PdfiumNative.FPDFText_LoadPage(page);
            if (textPage == IntPtr.Zero)
                return PageTextLayout.Empty(pageIndex);

            try
            {
                var count = PdfiumNative.FPDFText_CountChars(textPage);
                if (count <= 0)
                    return PageTextLayout.Empty(pageIndex);

                var chars = new List<CharBox>(count);
                for (var i = 0; i < count; i++)
                {
                    var codePoint = PdfiumNative.FPDFText_GetUnicode(textPage, i);
                    var ch = codePoint <= char.MaxValue ? (char)codePoint : ' ';

                    var hasBox = PdfiumNative.FPDFText_GetCharBox(
                        textPage, i, out var l, out var r, out var b, out var t) != 0;

                    if (hasBox && !double.IsNaN(l) && !double.IsNaN(r) && !double.IsNaN(b) && !double.IsNaN(t))
                    {
                        PdfiumNative.FPDF_PageToDevice(page, 0, 0, VirtualDeviceExtent, VirtualDeviceExtent, 0, l, t, out var dx1, out var dy1);
                        PdfiumNative.FPDF_PageToDevice(page, 0, 0, VirtualDeviceExtent, VirtualDeviceExtent, 0, r, b, out var dx2, out var dy2);

                        var nl = Math.Clamp(Math.Min(dx1, dx2) / (float)VirtualDeviceExtent, 0f, 1f);
                        var nr = Math.Clamp(Math.Max(dx1, dx2) / (float)VirtualDeviceExtent, 0f, 1f);
                        var nt = Math.Clamp(Math.Min(dy1, dy2) / (float)VirtualDeviceExtent, 0f, 1f);
                        var nb = Math.Clamp(Math.Max(dy1, dy2) / (float)VirtualDeviceExtent, 0f, 1f);

                        chars.Add(new CharBox(i, ch, nl, nt, nr, nb));
                    }
                    else
                    {
                        chars.Add(new CharBox(i, ch, 0f, 0f, 0f, 0f));
                    }
                }

                return LineLayoutBuilder.Build(pageIndex, chars);
            }
            finally
            {
                PdfiumNative.FPDFText_ClosePage(textPage);
            }
        }
        finally
        {
            PdfiumNative.FPDF_ClosePage(page);
        }
    }

    public Task<List<SearchMatch>> SearchAllPagesAsync(string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Task.FromResult(new List<SearchMatch>());

        return PdfiumWorker.Shared.RunAsync(() =>
        {
            var results = new List<SearchMatch>();
            if (IsDisposed) return results;

            const int maxMatches = 2000;
            for (var p = 0; p < PageCount && results.Count < maxMatches; p++)
            {
                if (ct.IsCancellationRequested)
                    break;

                var page = PdfiumNative.FPDF_LoadPage(_docHandle, p);
                if (page == IntPtr.Zero) continue;

                try
                {
                    var textPage = PdfiumNative.FPDFText_LoadPage(page);
                    if (textPage == IntPtr.Zero) continue;

                    try
                    {
                        var find = PdfiumNative.FPDFText_FindStart(textPage, query, 0, 0);
                        if (find == IntPtr.Zero) continue;

                        PageTextLayout? layout = null;
                        try
                        {
                            while (PdfiumNative.FPDFText_FindNext(find) != 0 && results.Count < maxMatches)
                            {
                                var start = PdfiumNative.FPDFText_GetSchResultIndex(find);
                                var len = PdfiumNative.FPDFText_GetSchCount(find);
                                if (start < 0 || len <= 0) continue;

                                layout ??= Cache.TryGetTextLayout(p) ?? ExtractTextLayoutInternal(p);
                                var rects = layout.GetRectsForCharRange(start, len);
                                var snippet = ExtractSnippet(layout.FullText, start, len);
                                results.Add(new SearchMatch(p, start, len, snippet, rects));
                            }
                        }
                        finally
                        {
                            PdfiumNative.FPDFText_FindClose(find);
                        }
                    }
                    finally
                    {
                        PdfiumNative.FPDFText_ClosePage(textPage);
                    }
                }
                finally
                {
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }

            return results;
        }, priority: 2, ct);
    }

    public Task<int> GetAnnotationCountAsync(int pageIndex, CancellationToken ct = default)
    {
        if (pageIndex < 0 || pageIndex >= PageCount)
            return Task.FromResult(0);

        return PdfiumWorker.Shared.RunAsync(() =>
        {
            if (IsDisposed) return 0;
            var page = PdfiumNative.FPDF_LoadPage(_docHandle, pageIndex);
            if (page == IntPtr.Zero) return 0;
            try
            {
                return PdfiumNative.FPDFPage_GetAnnotCount(page);
            }
            finally
            {
                PdfiumNative.FPDF_ClosePage(page);
            }
        }, priority: 1, ct);
    }

    internal IntPtr UnsafeDocumentHandle => _docHandle;

    private static string ExtractSnippet(string text, int start, int len)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var s = Math.Clamp(start - 20, 0, text.Length);
        var e = Math.Clamp(start + len + 20, s, text.Length);
        return text[s..e].Replace('\r', ' ').Replace('\n', ' ').Trim();
    }

    private static List<BookmarkNode> ExtractBookmarks(IntPtr doc, int pageCount, PageSizeInfo[] sizes)
    {
        var roots = new List<BookmarkNode>();
        ExtractBookmarksRecursive(doc, IntPtr.Zero, roots, pageCount, sizes, depth: 0);
        return roots;
    }

    private static void ExtractBookmarksRecursive(
        IntPtr doc,
        IntPtr parent,
        List<BookmarkNode> target,
        int pageCount,
        PageSizeInfo[] sizes,
        int depth)
    {
        if (depth > 32)
            return;

        var bm = PdfiumNative.FPDFBookmark_GetFirstChild(doc, parent);
        var siblingGuard = 0;
        while (bm != IntPtr.Zero && siblingGuard++ < 10000)
        {
            var title = ReadBookmarkTitle(bm);
            var (pageIdx, normY) = ResolveBookmarkDestination(doc, bm, pageCount, sizes);

            var node = new BookmarkNode
            {
                Title = string.IsNullOrWhiteSpace(title) ? "(无标题)" : title.Trim(),
                PageIndex = pageIdx,
                NormalizedY = normY,
                IsExpanded = depth == 0
            };

            ExtractBookmarksRecursive(doc, bm, node.Children, pageCount, sizes, depth + 1);
            target.Add(node);

            bm = PdfiumNative.FPDFBookmark_GetNextSibling(doc, bm);
        }
    }

    private static string ReadBookmarkTitle(IntPtr bookmark)
    {
        var byteLen = PdfiumNative.FPDFBookmark_GetTitle(bookmark, IntPtr.Zero, 0);
        if (byteLen <= 2)
            return string.Empty;

        var buf = Marshal.AllocHGlobal((int)byteLen);
        try
        {
            PdfiumNative.FPDFBookmark_GetTitle(bookmark, buf, byteLen);
            var bytes = new byte[byteLen];
            Marshal.Copy(buf, bytes, 0, (int)byteLen);
            var str = Encoding.Unicode.GetString(bytes);
            var nul = str.IndexOf('\0');
            return nul >= 0 ? str[..nul] : str;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static (int PageIndex, float? NormalizedY) ResolveBookmarkDestination(
        IntPtr doc,
        IntPtr bookmark,
        int pageCount,
        PageSizeInfo[] sizes)
    {
        var dest = PdfiumNative.FPDFBookmark_GetDest(doc, bookmark);
        if (dest == IntPtr.Zero)
        {
            var action = PdfiumNative.FPDFBookmark_GetAction(bookmark);
            if (action != IntPtr.Zero && PdfiumNative.FPDFAction_GetType(action) == PdfiumNative.PDFACTION_GOTO)
            {
                dest = PdfiumNative.FPDFAction_GetDest(doc, action);
            }
        }

        if (dest == IntPtr.Zero)
            return (-1, null);

        var pageIdx = PdfiumNative.FPDFDest_GetDestPageIndex(doc, dest);
        if (pageIdx < 0 || pageIdx >= pageCount)
            return (-1, null);

        float? normY = null;
        if (PdfiumNative.FPDFDest_GetLocationInPage(dest, out _, out var hasY, out _, out _, out var yVal, out _) != 0 &&
            hasY != 0 && !float.IsNaN(yVal) && !float.IsInfinity(yVal))
        {
            var h = sizes[pageIdx].HeightPt;
            if (h > 0.1f)
            {
                normY = Math.Clamp((h - yVal) / h, 0f, 1f);
            }
        }

        return (pageIdx, normY);
    }

    private static int ReadStreamBlock(IntPtr param, uint position, IntPtr pBuf, uint size)
    {
        if (param == IntPtr.Zero || size == 0)
            return 0;

        try
        {
            var handle = GCHandle.FromIntPtr(param);
            if (handle.Target is not StreamHolder holder)
                return 0;

            lock (holder.Lock)
            {
                var fs = holder.Stream;
                if (position >= fs.Length)
                    return 0;

                fs.Position = position;
                var buffer = new byte[size];
                var totalRead = 0;
                while (totalRead < size)
                {
                    var n = fs.Read(buffer, totalRead, (int)size - totalRead);
                    if (n <= 0) break;
                    totalRead += n;
                }

                if (totalRead <= 0)
                    return 0;

                Marshal.Copy(buffer, 0, pBuf, totalRead);
                return totalRead == size ? 1 : 0;
            }
        }
        catch
        {
            return 0;
        }
    }

    private sealed class StreamHolder(FileStream stream)
    {
        public FileStream Stream { get; } = stream;
        public object Lock { get; } = new();
    }

    public static string ComputeFastDocumentHash(string filePath)
    {
        const int chunkSize = 64 * 1024;
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sha = SHA256.Create();

        var lenBytes = BitConverter.GetBytes(fs.Length);
        sha.TransformBlock(lenBytes, 0, lenBytes.Length, null, 0);

        var buf = new byte[chunkSize];
        // First 64KB
        var n = fs.Read(buf, 0, chunkSize);
        if (n > 0) sha.TransformBlock(buf, 0, n, null, 0);

        // Middle 64KB
        if (fs.Length > chunkSize * 2)
        {
            fs.Position = fs.Length / 2 - chunkSize / 2;
            n = fs.Read(buf, 0, chunkSize);
            if (n > 0) sha.TransformBlock(buf, 0, n, null, 0);
        }

        // Last 64KB
        if (fs.Length > chunkSize)
        {
            fs.Position = Math.Max(0, fs.Length - chunkSize);
            n = fs.Read(buf, 0, chunkSize);
            if (n > 0) sha.TransformBlock(buf, 0, n, null, 0);
        }

        sha.TransformFinalBlock([], 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    private static string FormatPdfiumError(uint code) => code switch
    {
        2 => "文件无法读取或已损坏。",
        3 => "不是有效的 PDF 格式。",
        4 => "该 PDF 需要密码才能打开（当前版本暂不支持加密 PDF）。",
        5 => "不支持的安全策略。",
        6 => "页面不存在或已损坏。",
        _ => $"无法打开 PDF 文档 (错误码: {code})。"
    };

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Cache.Dispose();
        var doc = _docHandle;
        var fs = _fileStream;
        var handle = _selfHandle;
        _docHandle = IntPtr.Zero;
        _fileStream = null;
        _getBlockDelegate = null;

        _ = PdfiumWorker.Shared.RunAsync(() =>
        {
            if (doc != IntPtr.Zero)
                PdfiumNative.FPDF_CloseDocument(doc);
            fs?.Dispose();
            if (handle.IsAllocated)
                handle.Free();
        }, priority: 0);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Cache.Dispose();
        var doc = _docHandle;
        var fs = _fileStream;
        var handle = _selfHandle;
        _docHandle = IntPtr.Zero;
        _fileStream = null;
        _getBlockDelegate = null;

        await PdfiumWorker.Shared.RunAsync(() =>
        {
            if (doc != IntPtr.Zero)
                PdfiumNative.FPDF_CloseDocument(doc);
            fs?.Dispose();
            if (handle.IsAllocated)
                handle.Free();
        }, priority: 0).ConfigureAwait(false);
    }
}
