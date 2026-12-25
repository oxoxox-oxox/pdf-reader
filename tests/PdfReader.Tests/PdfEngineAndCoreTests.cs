using System.Diagnostics;
using System.Net;
using System.Text;
using PdfReader.Core.Annotations;
using PdfReader.Core.Engine;
using PdfReader.Core.Models;
using PdfReader.Core.Storage;
using PdfReader.Core.Text;
using PdfReader.Core.Translation;
using SkiaSharp;
using Xunit;

namespace PdfReader.Tests;

public sealed class PdfEngineAndCoreTests : IDisposable
{
    private readonly string _tempDir;

    public PdfEngineAndCoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "PdfReaderTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public async Task OpenAndRender_1000PagePdf_IsFastAndProducesValidPixelsAndBookmarks()
    {
        var pdfPath = Path.Combine(_tempDir, "thousand_pages.pdf");
        TestPdfGenerator.GeneratePdf(pdfPath, pageCount: 1000, includeOutline: true);

        var sw = Stopwatch.StartNew();
        await using var session = await PdfDocumentSession.OpenAsync(pdfPath);
        sw.Stop();

        Assert.Equal(1000, session.PageCount);
        Assert.Equal(1000, session.PageSizes.Count);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"Opening 1000-page PDF took {sw.ElapsedMilliseconds}ms (expected < 1000ms)");

        // Verify hierarchical bookmarks
        Assert.Equal(3, session.Bookmarks.Count);
        Assert.Equal("Chapter 1: Intro", session.Bookmarks[0].Title);
        Assert.Equal(0, session.Bookmarks[0].PageIndex);
        Assert.Single(session.Bookmarks[0].Children);
        Assert.Equal("Section 1.1: Engine", session.Bookmarks[0].Children[0].Title);
        Assert.Equal(1, session.Bookmarks[0].Children[0].PageIndex);
        Assert.Equal(500, session.Bookmarks[1].PageIndex);
        Assert.Equal(999, session.Bookmarks[2].PageIndex);

        // Verify rendering first, middle, and last page yields non-white pixels (rendered text ink)
        foreach (var pageIdx in new[] { 0, 499, 999 })
        {
            using var rendered = await session.RenderPageAsync(pageIdx, 400, 520);
            Assert.NotNull(rendered);
            Assert.True(HasNonWhitePixel(rendered.Bitmap), $"Page {pageIdx + 1} bitmap was completely blank white.");
        }

        // Verify text extraction on page 500
        var layout = await session.GetTextLayoutAsync(499);
        Assert.True(layout.HasText);
        Assert.Contains("SearchTokenPage500", layout.FullText);

        // Verify search finds exact token
        var hits = await session.SearchAllPagesAsync("SearchTokenPage500");
        Assert.Single(hits);
        Assert.Equal(499, hits[0].PageIndex);
        Assert.NotEmpty(hits[0].Rects);
    }

    [Fact]
    public async Task SaveInPlace_WritesVisibleColoredAnnotations_AndSubsequentSaveDoesNotDuplicate()
    {
        var pdfPath = Path.Combine(_tempDir, "inplace.pdf");
        var tempPath1 = pdfPath + ".saving_1.tmp";
        var tempPath2 = pdfPath + ".saving_2.tmp";
        TestPdfGenerator.GeneratePdf(pdfPath, pageCount: 3, includeOutline: false);

        var session1 = await PdfDocumentSession.OpenAsync(pdfPath);
        Assert.Equal(3, session1.PageCount);

        var firstBatch = new Dictionary<int, List<PageAnnotation>>
        {
            [0] =
            [
                new InkAnnotation
                {
                    PageIndex = 0,
                    ColorHex = "#E53935",
                    StrokeWidthPt = 4.0f,
                    Points =
                    [
                        new NormalizedPoint(0.15f, 0.35f),
                        new NormalizedPoint(0.45f, 0.35f),
                        new NormalizedPoint(0.65f, 0.40f)
                    ]
                },
                new HighlightAnnotation
                {
                    PageIndex = 0,
                    ColorHex = "#FFE066",
                    Opacity = 0.65f,
                    SelectedText = "sample",
                    Rects = [new NormalizedRect(0.10f, 0.12f, 0.55f, 0.18f)]
                }
            ]
        };

        await PdfAnnotationExporter.ExportAnnotatedPdfAsync(pdfPath, tempPath1, firstBatch);
        await session1.DisposeAsync();
        File.Move(tempPath1, pdfPath, overwrite: true);

        // Re-open and verify annotations exist AND render with visible color
        var session2 = await PdfDocumentSession.OpenAsync(pdfPath);
        Assert.Equal(3, session2.PageCount);
        Assert.Equal(2, await session2.GetAnnotationCountAsync(0));

        using (var rendered = await session2.RenderPageAsync(0, 600, 776))
        {
            Assert.NotNull(rendered);
            Assert.True(HasColoredPixel(rendered.Bitmap), "Saved PDF annotations did not render any visible colored pixels.");
        }

        // Second in-place save adding only 1 new annotation (drafts cleared after first save)
        var secondBatch = new Dictionary<int, List<PageAnnotation>>
        {
            [0] =
            [
                new InkAnnotation
                {
                    PageIndex = 0,
                    ColorHex = "#1E88E5",
                    StrokeWidthPt = 3.0f,
                    Points =
                    [
                        new NormalizedPoint(0.20f, 0.60f),
                        new NormalizedPoint(0.50f, 0.65f)
                    ]
                }
            ]
        };

        await PdfAnnotationExporter.ExportAnnotatedPdfAsync(pdfPath, tempPath2, secondBatch);
        await session2.DisposeAsync();
        File.Move(tempPath2, pdfPath, overwrite: true);

        await using var session3 = await PdfDocumentSession.OpenAsync(pdfPath);
        Assert.Equal(3, await session3.GetAnnotationCountAsync(0));
    }

    [Fact]
    public void LineLockedHighlighter_LocksSingleLineDespiteJitter_AndSupportsMultiLineAndReverseDrag()
    {
        var layout = BuildSyntheticTwoLineLayout();
        var line0 = layout.Lines[0];
        var line1 = layout.Lines[1];

        // Start on char index 0 of line 0 ("H"), drag right to char 4 ("o") with slight vertical jitter
        var hl = LineLockedHighlighter.Begin(layout, line0.Chars[0].CenterX, line0.Bounds.CenterY);
        var resJitter = hl.Update(line0.Chars[4].CenterX, line0.Bounds.Bottom + line0.Bounds.Height * 0.25f);

        Assert.False(resJitter.IsFallbackBand);
        Assert.Single(resJitter.Rects); // Strictly locked to single line!
        Assert.Equal(line0.Bounds.Top, resJitter.Rects[0].Top, 4);
        Assert.Equal(line0.Bounds.Bottom, resJitter.Rects[0].Bottom, 4);
        Assert.Equal("Hello", resJitter.SelectedText);

        // Deliberate multi-line drag down to line 1
        var resMulti = hl.Update(line1.Chars[3].CenterX, line1.Bounds.CenterY);
        Assert.Equal(2, resMulti.Rects.Count);
        Assert.Equal(line0.Bounds.Top, resMulti.Rects[0].Top, 4);
        Assert.Equal(line1.Bounds.Bottom, resMulti.Rects[1].Bottom, 4);
        Assert.StartsWith("Hello", resMulti.SelectedText);

        // Reverse drag (from line 1 upward to line 0)
        var hlRev = LineLockedHighlighter.Begin(layout, line1.Chars[4].CenterX, line1.Bounds.CenterY);
        var resRev = hlRev.Update(line0.Chars[0].CenterX, line0.Bounds.CenterY);
        Assert.Equal(2, resRev.Rects.Count);
        Assert.Equal(line0.Bounds.Top, resRev.Rects[0].Top, 4);
        Assert.Equal(line1.Bounds.Bottom, resRev.Rects[1].Bottom, 4);
    }

    [Fact]
    public void LineLockedHighlighter_OnEmptyPage_FallsBackToLockedHorizontalBand()
    {
        var empty = PageTextLayout.Empty(0);
        var hl = LineLockedHighlighter.Begin(empty, 0.2f, 0.4f);
        var res = hl.Update(0.7f, 0.49f); // Large vertical wobble ignored!

        Assert.True(res.IsFallbackBand);
        Assert.Single(res.Rects);
        Assert.Equal(LineLockedHighlighter.FallbackBandHeight, res.Rects[0].Height, 4);
        Assert.Equal(0.4f, res.Rects[0].CenterY, 3);
    }

    [Fact]
    public void StrokeSmoother_FiltersJitterAndHitTestsInkAndHighlight()
    {
        var raw = new List<NormalizedPoint>
        {
            new(0.10f, 0.10f),
            new(0.1001f, 0.1001f),
            new(0.1002f, 0.1002f),
            new(0.20f, 0.20f)
        };
        var filtered = StrokeSmoother.FilterJitter(raw);
        Assert.Equal(2, filtered.Count);

        var ink = new InkAnnotation { Points = filtered };
        Assert.True(StrokeSmoother.HitTestInk(ink, 0.15f, 0.15f, aspectRatio: 0.77f));
        Assert.False(StrokeSmoother.HitTestInk(ink, 0.60f, 0.60f, aspectRatio: 0.77f));

        var hl = new HighlightAnnotation { Rects = [new NormalizedRect(0.2f, 0.3f, 0.5f, 0.33f)] };
        Assert.True(StrokeSmoother.HitTestHighlight(hl, 0.35f, 0.315f));
        Assert.False(StrokeSmoother.HitTestHighlight(hl, 0.8f, 0.8f));
    }

    [Fact]
    public void AnnotationStore_SqliteRoundTrip_WorksForAnnotationsAndReadingState()
    {
        var dbPath = Path.Combine(_tempDir, "test_reader.db");
        using var store = new AnnotationStore(dbPath);

        const string docHash = "abc123def456";
        var ink = new InkAnnotation
        {
            PageIndex = 2,
            ColorHex = "#1E88E5",
            StrokeWidthPt = 3.0f,
            Points = [new NormalizedPoint(0.1f, 0.2f), new NormalizedPoint(0.4f, 0.5f)]
        };
        var hl = new HighlightAnnotation
        {
            PageIndex = 5,
            ColorHex = "#86EFAC",
            Opacity = 0.5f,
            Rects = [new NormalizedRect(0.1f, 0.3f, 0.6f, 0.32f)],
            SelectedText = "hello world"
        };

        store.SaveAnnotation(docHash, ink);
        store.SaveAnnotation(docHash, hl);
        store.SaveReadingState(new DocumentReadingState(docHash, @"C:\demo.pdf", 42, 1234.5, 1.35, DateTimeOffset.UtcNow));

        var loaded = store.LoadAnnotations(docHash);
        Assert.Equal(2, loaded.Count);
        Assert.Single(loaded[2]);
        Assert.Single(loaded[5]);
        Assert.Equal("hello world", ((HighlightAnnotation)loaded[5][0]).SelectedText);

        var state = store.LoadReadingState(docHash);
        Assert.NotNull(state);
        Assert.Equal(42, state.LastPageIndex);
        Assert.Equal(1.35, state.Zoom, 3);

        store.DeleteAnnotation(ink.Id);
        var afterDelete = store.LoadAnnotations(docHash);
        Assert.False(afterDelete.ContainsKey(2));
        Assert.True(afterDelete.ContainsKey(5));

        store.DeleteAnnotationsForDocument(docHash);
        var afterClear = store.LoadAnnotations(docHash);
        Assert.Empty(afterClear);
    }

    [Fact]
    public void PdfTextCleaner_MergesHyphenWrapsAndRespectsCjk()
    {
        Assert.Equal("algorithm design", PdfTextCleaner.CleanForTranslation("algo-\nrithm\ndesign"));
        Assert.Equal("深度学习模型", PdfTextCleaner.CleanForTranslation("深度学\n习模型"));
        Assert.True(PdfTextCleaner.IsShortTerm("gradient descent"));
        Assert.False(PdfTextCleaner.IsShortTerm("This is a complete sentence with more than four words inside it."));
    }

    [Fact]
    public async Task DeepSeekTranslator_StreamsSseAndCachesAndReportsErrors()
    {
        var callCount = 0;
        var handler = new FakeHttpHandler(req =>
        {
            Interlocked.Increment(ref callCount);
            if (req.Headers.Authorization?.Parameter == "bad-key")
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);

            var sse =
                "data: {\"choices\":[{\"delta\":{\"content\":\"算法\"}}]}\n\n" +
                "data: {\"choices\":[{\"delta\":{\"content\":\"（名词）\"}}]}\n\n" +
                "data: [DONE]\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });

        using var http = new HttpClient(handler);
        using var translator = new DeepSeekTranslator(http);

        var settings = new AppSettings { DeepSeekApiKey = "sk-test-key" };
        var chunks = new List<string>();
        var result = await translator.TranslateSelectionAsync(
            "algorithm",
            "An algorithm is a step-by-step procedure.",
            settings,
            onDelta: c => chunks.Add(c));

        Assert.Equal("算法（名词）", result);
        Assert.Equal(2, chunks.Count);
        Assert.Equal(1, callCount);

        // Repeat identical query -> served from cache without hitting HTTP again
        var cached = await translator.TranslateSelectionAsync(
            "algorithm",
            "An algorithm is a step-by-step procedure.",
            settings);
        Assert.Equal("算法（名词）", cached);
        Assert.Equal(1, callCount);

        // Missing key error
        var noKeySettings = new AppSettings { DeepSeekApiKey = "" };
        var prevEnv = Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("DEEPSEEK_API_KEY", null);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                translator.TranslateSelectionAsync("test", "ctx", noKeySettings));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DEEPSEEK_API_KEY", prevEnv);
        }

        // HTTP 401 error
        var badKeySettings = new AppSettings { DeepSeekApiKey = "bad-key" };
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            translator.TranslateSelectionAsync("unique-word", "ctx", badKeySettings));
        Assert.Contains("401", ex.Message);
    }

    private static PageTextLayout BuildSyntheticTwoLineLayout()
    {
        var chars = new List<CharBox>();
        var idx = 0;

        void AddLine(string text, float yTop, float yBot)
        {
            var x = 0.10f;
            foreach (var ch in text)
            {
                chars.Add(new CharBox(idx++, ch, x, yTop, x + 0.02f, yBot));
                x += 0.022f;
            }
            chars.Add(new CharBox(idx++, '\n', 0, 0, 0, 0));
        }

        AddLine("Hello world", 0.20f, 0.225f);
        AddLine("Second line", 0.25f, 0.275f);
        return LineLayoutBuilder.Build(0, chars);
    }

    private static bool HasNonWhitePixel(SKBitmap bitmap)
    {
        for (var y = 0; y < bitmap.Height; y += 2)
        {
            for (var x = 0; x < bitmap.Width; x += 2)
            {
                var c = bitmap.GetPixel(x, y);
                if (c.Red < 245 || c.Green < 245 || c.Blue < 245)
                    return true;
            }
        }
        return false;
    }

    private static bool HasColoredPixel(SKBitmap bitmap)
    {
        for (var y = 0; y < bitmap.Height; y += 2)
        {
            for (var x = 0; x < bitmap.Width; x += 2)
            {
                var c = bitmap.GetPixel(x, y);
                var max = Math.Max(c.Red, Math.Max(c.Green, c.Blue));
                var min = Math.Min(c.Red, Math.Min(c.Green, c.Blue));
                if (max - min > 25)
                    return true;
            }
        }
        return false;
    }

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
