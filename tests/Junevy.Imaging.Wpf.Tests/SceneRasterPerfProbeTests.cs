using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Windows;
using Junevy.Imaging;
using Junevy.Imaging.Annotation;
using Junevy.Imaging.Editing;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Region;
using Junevy.Imaging.Wpf.Rendering;
using Xunit.Abstractions;

using Xunit;

namespace Junevy.Imaging.Wpf.Tests;

/// <summary>
/// <see cref="SceneRasterPresenter"/> 独立性能探针（手动在 Release x64 下执行，不进常规回归）。
/// 分别报告冷启动（前 5 帧）与稳态（充分预热到 Tier-1 JIT 后连续 30 帧的中位数、P95 及单帧托管分配）。
/// </summary>
[Trait("Category", "Perf")]
public sealed class SceneRasterPerfProbeTests(ITestOutputHelper output)
{
    private const int SourceWidth = 5472;
    private const int SourceHeight = 3648;
    private const int ColdFrames = 5;
    private const int WarmupFrames = 40;
    private const int SteadyFrames = 30;

    [Fact]
    public void Matrix_1600x1000_And_3840x2100_ColdAndSteadyBaseline() => OnSta(() =>
    {
        output.WriteLine($"Env: {Environment.OSVersion}, Processors={Environment.ProcessorCount}, Is64Bit={Environment.Is64BitProcess}, Runtime={Environment.Version}");
        output.WriteLine("| Resolution | Scenario | ColdAvg(ms) | SteadyMed(ms) | SteadyP95(ms) | AllocThread(B/f) | AllocTotal(B/f) | Pixels |");
        output.WriteLine("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |");

        using var mono = CreateFrame(SourceWidth, SourceHeight, ImagePixelFormat.Mono8);
        using var rgb = CreateFrame(SourceWidth, SourceHeight, ImagePixelFormat.Rgb24);
        using var bgr = CreateFrame(SourceWidth, SourceHeight, ImagePixelFormat.Bgr24);
        var bounds = new Rect(0, 0, SourceWidth, SourceHeight);

        var domain = IndexedImageRuns.Create(
            RegionRunsAlgebra.Difference(
                ImageRuns.Rectangle(200, 300, SourceHeight - 201, SourceWidth - 301),
                ImageRuns.Rectangle(1200, 1800, 2200, 3400)));
        var sparse20 = BuildMultiObjectLayers(20, SourceWidth, SourceHeight);
        var multi2000 = BuildMultiObjectLayers(2000, SourceWidth, SourceHeight);
        var stripes124M = IndexedImageRuns.Create(BuildStripedRuns(SourceWidth, SourceHeight, step: 16, runWidth: 8));
        var filled50 = new SceneRasterPresenter.FilledLayer[]
        {
            new(IndexedImageRuns.Create(ImageRuns.Rectangle(400, 600, 3100, 4800)), new AnnotationColor(255, 120, 40), 128),
        };
        using var brush = new MaskBrushEditor(SourceWidth, SourceHeight);
        brush.BeginStroke(600, 600, 81, BrushMode.Paint);
        brush.ContinueStroke(4600, 2900);
        brush.EndStroke();
        var effectiveBits = BuildEffectiveBits(SourceWidth, SourceHeight);
        var editorRaster = new EditorRaster(brush, effectiveBits);

        var resolutions = new (string Label, int TargetW, int TargetH)[]
        {
            ("1600x1000", 1600, 1000),
            ("3840x2100", 3840, 2100),
        };

        using var presenter = new SceneRasterPresenter();

        foreach (var (resLabel, targetW, targetH) in resolutions)
        {
            double fitScale = Math.Min((double)targetW / SourceWidth, (double)targetH / SourceHeight);
            double scale08 = Math.Min((double)targetW / (SourceWidth * 0.8), (double)targetH / (SourceHeight * 0.8));

            Rect FitVisible(int i) => new(0, 0, SourceWidth, SourceHeight);
            Rect Pan08Visible(int i) => new(100 + (i % 10) * 15, 80 + (i % 10) * 10, SourceWidth * 0.8, SourceHeight * 0.8);
            Rect LocalReducedVisible(int i) => new(1600 + (i % 10) * 12, 1000 + (i % 10) * 8, SourceWidth * 0.45, SourceHeight * 0.45);
            double localScale = Math.Min((double)targetW / (SourceWidth * 0.45), (double)targetH / (SourceHeight * 0.45));
            Rect Pan1to1Visible(int i) => new(400 + (i % 10) * 18, 300 + (i % 10) * 12, Math.Min(targetW, SourceWidth - 600), Math.Min(targetH, SourceHeight - 500));
            Rect Zoom4xVisible(int i) => new(1200 + (i % 10) * 8, 900 + (i % 10) * 6, targetW / 4.0, targetH / 4.0);

            RunCase(presenter, resLabel, "Mono8_Fit_Plain", mono, bounds, FitVisible, fitScale, SceneOverlayLoader.Overlays.Empty);
            RunCase(presenter, resLabel, "Rgb24_Fit_Plain", rgb, bounds, FitVisible, fitScale, SceneOverlayLoader.Overlays.Empty);
            RunCase(presenter, resLabel, "Bgr24_Fit_Plain", bgr, bounds, FitVisible, fitScale, SceneOverlayLoader.Overlays.Empty);
            RunCase(presenter, resLabel, "Mono8_Fit_Domain", mono, bounds, FitVisible, fitScale, new([domain], [], []));
            RunCase(presenter, resLabel, "Mono8_Fit_EmptyDomain", mono, bounds, FitVisible, fitScale, new([IndexedImageRuns.Empty], [], []));
            RunCase(presenter, resLabel, "Mono8_Fit_Domain_Sparse20", mono, bounds, FitVisible, fitScale, new([domain], sparse20, []));
            RunCase(presenter, resLabel, "Mono8_Fit_Multi2000", mono, bounds, FitVisible, fitScale, new([], multi2000, []));
            RunCase(presenter, resLabel, "Mono8_Fit_Stripes124M", mono, bounds, FitVisible, fitScale, new([], [new(stripes124M, OverlayPalette.RegionObjects[0])], []));
            RunCase(presenter, resLabel, "Mono8_0.8x_Stripes124M", mono, bounds, Pan08Visible, scale08, new([], [new(stripes124M, OverlayPalette.RegionObjects[0])], []));
            RunCase(presenter, resLabel, "Mono8_0.45xLocal_Stripes124M", mono, bounds, LocalReducedVisible, localScale, new([], [new(stripes124M, OverlayPalette.RegionObjects[0])], []));
            RunCase(presenter, resLabel, "Mono8_Fit_Filled50", mono, bounds, FitVisible, fitScale, new([], [], filled50));
            RunCase(presenter, resLabel, "Mono8_Fit_BrushEditor", mono, bounds, FitVisible, fitScale, new([domain], [], []), editor: editorRaster);
            RunCase(presenter, resLabel, "Mono8_1to1_Plain", mono, bounds, Pan1to1Visible, 1.0, SceneOverlayLoader.Overlays.Empty);
            RunCase(presenter, resLabel, "Bgr24_1to1_Plain", bgr, bounds, Pan1to1Visible, 1.0, SceneOverlayLoader.Overlays.Empty);
            RunCase(presenter, resLabel, "Mono8_1to1_Domain_Sparse20", mono, bounds, Pan1to1Visible, 1.0, new([domain], sparse20, []));
            RunCase(presenter, resLabel, "Mono8_1to1_Stripes124M", mono, bounds, Pan1to1Visible, 1.0, new([], [new(stripes124M, OverlayPalette.RegionObjects[0])], []));
            RunCase(presenter, resLabel, "Mono8_Zoom4x_Plain", mono, bounds, Zoom4xVisible, 4.0, SceneOverlayLoader.Overlays.Empty);
            RunCase(presenter, resLabel, "Mono8_Zoom4x_Domain_Sparse20", mono, bounds, Zoom4xVisible, 4.0, new([domain], sparse20, []));
            RunCase(presenter, resLabel, "NoFrame_Fit_FillRegions", null, bounds, FitVisible, fitScale, new([], sparse20, []), fillRegions: true);
        }
    });

    private void RunCase(
        SceneRasterPresenter presenter,
        string resLabel,
        string scenario,
        IImageFrame? frame,
        Rect bounds,
        Func<int, Rect> visibleAt,
        double scale,
        SceneOverlayLoader.Overlays overlays,
        bool fillRegions = false,
        EditorRaster? editor = null)
    {
        // Cold frames
        double coldSum = 0;
        var sw = new Stopwatch();
        for (var i = 0; i < ColdFrames; i++)
        {
            sw.Restart();
            presenter.Render(frame, bounds, visibleAt(i), scale, overlays, fillRegions, editor);
            sw.Stop();
            coldSum += sw.Elapsed.TotalMilliseconds;
        }
        var coldAvg = coldSum / ColdFrames;

        // Warmup to ensure tiered JIT promotion
        for (var i = 0; i < WarmupFrames; i++)
            presenter.Render(frame, bounds, visibleAt(i), scale, overlays, fillRegions, editor);

        // Steady measurement
        var times = new double[SteadyFrames];
        var threadAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var totalAllocBefore = GC.GetTotalAllocatedBytes(precise: false);
        for (var i = 0; i < SteadyFrames; i++)
        {
            sw.Restart();
            presenter.Render(frame, bounds, visibleAt(i), scale, overlays, fillRegions, editor);
            sw.Stop();
            times[i] = sw.Elapsed.TotalMilliseconds;
        }
        var threadAllocPerFrame = (GC.GetAllocatedBytesForCurrentThread() - threadAllocBefore) / SteadyFrames;
        var totalAllocPerFrame = (GC.GetTotalAllocatedBytes(precise: false) - totalAllocBefore) / SteadyFrames;

        Array.Sort(times);
        var median = times[SteadyFrames / 2];
        var p95 = times[(int)Math.Ceiling(SteadyFrames * 0.95) - 1];

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"| {resLabel} | {scenario} | {coldAvg:F2} | {median:F2} | {p95:F2} | {threadAllocPerFrame:N0} | {totalAllocPerFrame:N0} | {presenter.RasterPixelCount:N0} |"));

        Assert.True(presenter.RasterPixelCount > 0);
    }

    private static PooledImageFrame CreateFrame(int width, int height, ImagePixelFormat format)
    {
        var bpp = format == ImagePixelFormat.Mono8 ? 1 : 3;
        var stride = width * bpp;
        var length = stride * height;
        var owner = OwnedImageMemory.Allocate(length);
        var span = owner.Memory.Span;
        for (var i = 0; i < span.Length; i++)
            span[i] = (byte)(i * 37);
        return PooledImageFrame.Create(owner, width, height, stride, format, length);
    }

    private static SceneOverlayLoader.RegionLayer[] BuildMultiObjectLayers(int count, int width, int height)
    {
        var palette = OverlayPalette.RegionObjects;
        var cols = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(count * (double)width / height)));
        var rows = Math.Max(1, (count + cols - 1) / cols);
        var cellW = Math.Max(8, width / cols);
        var cellH = Math.Max(8, height / rows);
        var layers = new SceneOverlayLoader.RegionLayer[count];
        for (var i = 0; i < count; i++)
        {
            var r = i / cols;
            var c = i % cols;
            var x0 = Math.Min(width - 6, c * cellW + 2);
            var y0 = Math.Min(height - 6, r * cellH + 2);
            var x1 = Math.Min(width - 2, x0 + Math.Max(4, cellW - 4));
            var y1 = Math.Min(height - 2, y0 + Math.Max(4, cellH - 4));
            layers[i] = new SceneOverlayLoader.RegionLayer(
                IndexedImageRuns.Create(ImageRuns.Rectangle(y0, x0, y1, x1)),
                palette[i % palette.Count]);
        }

        return layers;
    }

    private static ImageRuns BuildStripedRuns(int width, int height, int step, int runWidth)
    {
        var runsPerRow = width / step;
        var total = runsPerRow * height;
        var rows = new int[total];
        var starts = new int[total];
        var ends = new int[total];
        var idx = 0;
        for (var r = 0; r < height; r++)
        {
            for (var k = 0; k < runsPerRow; k++)
            {
                var c = k * step;
                rows[idx] = r;
                starts[idx] = c;
                ends[idx] = c + runWidth - 1;
                idx++;
            }
        }

        return new ImageRuns(rows, starts, ends);
    }

    private static ReadOnlyMemory<byte> BuildEffectiveBits(int width, int height)
    {
        var packedStride = BinaryMaskBitmap.Stride(width);
        var bits = new byte[packedStride * height];
        for (var i = 0; i < bits.Length; i++)
            bits[i] = 0xAA;
        return bits;
    }

    private static void OnSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}

