using System.Runtime.InteropServices;
using PdfReader.Core.Engine;
using PdfReader.Core.Models;

namespace PdfReader.Core.Annotations;

/// <summary>
/// Exports SQLite Ink and Highlight annotations into a standard PDF copy using PDFium.
/// </summary>
public static class PdfAnnotationExporter
{
    private const int VirtualDeviceExtent = 100000;

    public static Task ExportAnnotatedPdfAsync(
        string sourceFilePath,
        string destinationFilePath,
        IReadOnlyDictionary<int, List<PageAnnotation>> annotationsByPage,
        CancellationToken cancellationToken = default)
    {
        return PdfiumWorker.Shared.RunAsync(() =>
        {
            var fullSource = Path.GetFullPath(sourceFilePath);
            var fullDest = Path.GetFullPath(destinationFilePath);

            using var inStream = new FileStream(
                fullSource,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            if (inStream.Length <= 0 || inStream.Length > uint.MaxValue)
                throw new InvalidDataException("源 PDF 文件大小无效。");

            var holder = new ReadHolder(inStream);
            var holderHandle = GCHandle.Alloc(holder);
            PdfiumNative.GetBlockDelegate readDelegate = ReadBlock;

            var access = new PdfiumNative.FPDF_FILEACCESS
            {
                m_FileLen = (uint)inStream.Length,
                m_GetBlock = Marshal.GetFunctionPointerForDelegate(readDelegate),
                m_Param = GCHandle.ToIntPtr(holderHandle)
            };

            var doc = PdfiumNative.FPDF_LoadCustomDocument(ref access, IntPtr.Zero);
            if (doc == IntPtr.Zero)
            {
                holderHandle.Free();
                throw new InvalidDataException($"无法打开源 PDF 文档进行导出 (错误码: {PdfiumNative.FPDF_GetLastError()})。");
            }

            try
            {
                var pageCount = PdfiumNative.FPDF_GetPageCount(doc);
                foreach (var (pageIndex, annots) in annotationsByPage)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (pageIndex < 0 || pageIndex >= pageCount || annots.Count == 0)
                        continue;

                    var page = PdfiumNative.FPDF_LoadPage(doc, pageIndex);
                    if (page == IntPtr.Zero) continue;

                    try
                    {
                        foreach (var annot in annots)
                        {
                            switch (annot)
                            {
                                case InkAnnotation ink:
                                    AddInkAnnotation(page, ink);
                                    break;
                                case HighlightAnnotation hl:
                                    AddHighlightAnnotation(page, hl);
                                    break;
                            }
                        }
                    }
                    finally
                    {
                        PdfiumNative.FPDF_ClosePage(page);
                    }
                }

                var tempDest = fullDest + ".tmp_" + Guid.NewGuid().ToString("N");
                try
                {
                    using (var outStream = new FileStream(tempDest, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        var writerHolder = new WriteHolder(outStream);
                        GCHandle writerHandle = GCHandle.Alloc(writerHolder);
                        _currentWriteStream = outStream;
                        PdfiumNative.WriteBlockDelegate writeDelegate = WriteBlockStatic;

                        try
                        {
                            var fw = new PdfiumNative.FPDF_FILEWRITE
                            {
                                Version = 1,
                                WriteBlock = Marshal.GetFunctionPointerForDelegate(writeDelegate)
                            };

                            var saved = PdfiumNative.FPDF_SaveAsCopy(doc, ref fw, PdfiumNative.FPDF_NO_INCREMENTAL);
                            GC.KeepAlive(writeDelegate);
                            if (saved == 0)
                                throw new IOException("PDFium 保存副本失败。");
                        }
                        finally
                        {
                            _currentWriteStream = null;
                            writerHandle.Free();
                        }
                    }

                    var destDir = Path.GetDirectoryName(fullDest);
                    if (!string.IsNullOrEmpty(destDir))
                        Directory.CreateDirectory(destDir);

                    File.Move(tempDest, fullDest, overwrite: true);
                }
                catch
                {
                    if (File.Exists(tempDest))
                    {
                        try { File.Delete(tempDest); } catch { }
                    }
                    throw;
                }
            }
            finally
            {
                PdfiumNative.FPDF_CloseDocument(doc);
                GC.KeepAlive(readDelegate);
                holderHandle.Free();
            }
        }, priority: 0, cancellationToken);
    }

    private static void AddInkAnnotation(IntPtr page, InkAnnotation ink)
    {
        if (ink.Points.Count < 2)
            return;

        var annot = PdfiumNative.FPDFPage_CreateAnnot(page, PdfiumNative.FPDF_ANNOT_INK);
        if (annot == IntPtr.Zero)
            return;

        try
        {
            var (r, g, b, a) = ParseHexColor(ink.ColorHex, 255);
            PdfiumNative.FPDFAnnot_SetFlags(annot, PdfiumNative.FPDF_ANNOT_FLAG_PRINT);
            PdfiumNative.FPDFAnnot_SetColor(annot, PdfiumNative.FPDFANNOT_COLORTYPE_Color, r, g, b, a);
            PdfiumNative.FPDFAnnot_SetBorder(annot, 0f, 0f, Math.Max(0.5f, ink.StrokeWidthPt));

            var pdfPts = new PdfiumNative.FS_POINTF[ink.Points.Count];
            var minX = float.MaxValue;
            var minY = float.MaxValue;
            var maxX = float.MinValue;
            var maxY = float.MinValue;

            for (var i = 0; i < ink.Points.Count; i++)
            {
                var (px, py) = NormalizedToPage(page, ink.Points[i].X, ink.Points[i].Y);
                pdfPts[i] = new PdfiumNative.FS_POINTF { X = px, Y = py };
                if (px < minX) minX = px;
                if (py < minY) minY = py;
                if (px > maxX) maxX = px;
                if (py > maxY) maxY = py;
            }

            var pad = Math.Max(1.0f, ink.StrokeWidthPt);
            var rect = new PdfiumNative.FS_RECTF
            {
                Left = minX - pad,
                Bottom = minY - pad,
                Right = maxX + pad,
                Top = maxY + pad
            };
            PdfiumNative.FPDFAnnot_SetRect(annot, ref rect);
            PdfiumNative.FPDFAnnot_AddInkStroke(annot, pdfPts, (nuint)pdfPts.Length);
        }
        finally
        {
            PdfiumNative.FPDFPage_CloseAnnot(annot);
        }
    }

    private static void AddHighlightAnnotation(IntPtr page, HighlightAnnotation hl)
    {
        if (hl.Rects.Count == 0)
            return;

        var annot = PdfiumNative.FPDFPage_CreateAnnot(page, PdfiumNative.FPDF_ANNOT_HIGHLIGHT);
        if (annot == IntPtr.Zero)
            return;

        try
        {
            var alphaByte = (uint)Math.Clamp((int)Math.Round(hl.Opacity * 255), 30, 230);
            var (r, g, b, _) = ParseHexColor(hl.ColorHex, alphaByte);
            PdfiumNative.FPDFAnnot_SetFlags(annot, PdfiumNative.FPDF_ANNOT_FLAG_PRINT);
            PdfiumNative.FPDFAnnot_SetColor(annot, PdfiumNative.FPDFANNOT_COLORTYPE_Color, r, g, b, alphaByte);

            var minX = float.MaxValue;
            var minY = float.MaxValue;
            var maxX = float.MinValue;
            var maxY = float.MinValue;

            foreach (var nr in hl.Rects)
            {
                var (x1, yTop) = NormalizedToPage(page, nr.Left, nr.Top);
                var (x2, yBot) = NormalizedToPage(page, nr.Right, nr.Bottom);

                var left = Math.Min(x1, x2);
                var right = Math.Max(x1, x2);
                var top = Math.Max(yTop, yBot);
                var bottom = Math.Min(yTop, yBot);

                if (left < minX) minX = left;
                if (bottom < minY) minY = bottom;
                if (right > maxX) maxX = right;
                if (top > maxY) maxY = top;

                var quad = new PdfiumNative.FS_QUADPOINTSF
                {
                    X1 = left, Y1 = top,
                    X2 = right, Y2 = top,
                    X3 = left, Y3 = bottom,
                    X4 = right, Y4 = bottom
                };
                PdfiumNative.FPDFAnnot_AppendAttachmentPoints(annot, ref quad);
            }

            var bounds = new PdfiumNative.FS_RECTF
            {
                Left = minX,
                Bottom = minY,
                Right = maxX,
                Top = maxY
            };
            PdfiumNative.FPDFAnnot_SetRect(annot, ref bounds);
        }
        finally
        {
            PdfiumNative.FPDFPage_CloseAnnot(annot);
        }
    }

    private static (float X, float Y) NormalizedToPage(IntPtr page, float nx, float ny)
    {
        var dx = (int)Math.Round(Math.Clamp(nx, 0f, 1f) * VirtualDeviceExtent);
        var dy = (int)Math.Round(Math.Clamp(ny, 0f, 1f) * VirtualDeviceExtent);
        PdfiumNative.FPDF_DeviceToPage(page, 0, 0, VirtualDeviceExtent, VirtualDeviceExtent, 0, dx, dy, out var px, out var py);
        return ((float)px, (float)py);
    }

    public static (uint R, uint G, uint B, uint A) ParseHexColor(string hex, uint defaultAlpha = 255)
    {
        var s = (hex ?? string.Empty).Trim().TrimStart('#');
        if (s.Length == 6 &&
            uint.TryParse(s[0..2], System.Globalization.NumberStyles.HexNumber, null, out var r) &&
            uint.TryParse(s[2..4], System.Globalization.NumberStyles.HexNumber, null, out var g) &&
            uint.TryParse(s[4..6], System.Globalization.NumberStyles.HexNumber, null, out var b))
        {
            return (r, g, b, defaultAlpha);
        }

        if (s.Length == 8 &&
            uint.TryParse(s[0..2], System.Globalization.NumberStyles.HexNumber, null, out var a) &&
            uint.TryParse(s[2..4], System.Globalization.NumberStyles.HexNumber, null, out var r8) &&
            uint.TryParse(s[4..6], System.Globalization.NumberStyles.HexNumber, null, out var g8) &&
            uint.TryParse(s[6..8], System.Globalization.NumberStyles.HexNumber, null, out var b8))
        {
            return (r8, g8, b8, a);
        }

        return (255, 224, 102, defaultAlpha);
    }

    // Runs exclusively on the single PdfiumWorker thread.
    [ThreadStatic]
    private static FileStream? _currentWriteStream;

    private static int ReadBlock(IntPtr param, uint position, IntPtr pBuf, uint size)
    {
        try
        {
            var handle = GCHandle.FromIntPtr(param);
            if (handle.Target is not ReadHolder holder) return 0;

            holder.Stream.Position = position;
            var buf = new byte[size];
            var total = 0;
            while (total < size)
            {
                var n = holder.Stream.Read(buf, total, (int)size - total);
                if (n <= 0) break;
                total += n;
            }
            if (total <= 0) return 0;
            Marshal.Copy(buf, 0, pBuf, total);
            return total == size ? 1 : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static int WriteBlockStatic(IntPtr pThis, IntPtr pData, uint size)
    {
        try
        {
            var stream = _currentWriteStream;
            if (stream == null || size == 0) return stream != null ? 1 : 0;
            var buf = new byte[size];
            Marshal.Copy(pData, buf, 0, (int)size);
            stream.Write(buf, 0, buf.Length);
            return 1;
        }
        catch
        {
            return 0;
        }
    }

    private sealed class ReadHolder(FileStream stream) { public FileStream Stream { get; } = stream; }
    private sealed class WriteHolder(FileStream stream) { public FileStream Stream { get; } = stream; }
}
