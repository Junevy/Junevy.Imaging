using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Junevy.Imaging;
using Junevy.Imaging.Editing;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Region;
using IRegion = Junevy.Imaging.Region.IRegion;
using Junevy.Imaging.Wpf.Rendering;
using Junevy.Imaging.Wpf.Scene;
using Junevy.Imaging.Wpf.Views;

using Xunit;

namespace Junevy.Imaging.Wpf.Tests;

/// <summary>
/// <see cref="ImageSceneView"/> 阶段 4 平移保护边光栅复用测试：
/// 验证同比例平移在保护边内 0 次重绘、拖出图像边界不误判越界、新场景/缩放/笔刷不扩画、
/// 4K 下不因保护边触发 <see cref="ViewportRasterizer.MaxRasterSide"/> 分辨率降级以及离屏清缓存。
/// </summary>
public sealed class ImageSceneViewPanCacheTests
{
    [Fact]
    public void PanWithinGuardMargin_PerformsZeroRedraws_AndReexpandsOnlyWhenExitingMargin() => OnSta(() =>
    {
        using var frame = CreateMono8Frame(2000, 1500, 128);
        using var view = new ImageSceneView { Width = 400, Height = 300 };
        MeasureArrange(view, 400, 300);

        // 首次场景绘制：不带保护边（D3）。
        view.Scene = new ImageScene { Image = frame };
        view.ImagePart = new Rect(600, 500, 400, 300);
        DrainRender();
        Assert.Equal(1, view.RasterRenderCount);
        Assert.Equal(400 * 300, view.RasterPixelCount);

        // 第一次平移越过初始已绘范围：触发带 25% 保护边的重绘（每侧 +100×75 → 600×450）。
        view.ImagePart = new Rect(620, 510, 400, 300);
        DrainRender();
        Assert.Equal(2, view.RasterRenderCount);
        var expandedBitmap = view.CurrentRasterBitmap!;
        Assert.Equal((600, 450), (expandedBitmap.PixelWidth, expandedBitmap.PixelHeight));

        // 连续多次小步平移，均落在 [520..1120] × [435..885] 保护边内：重绘次数必须为 0。
        for (var step = 1; step <= 8; step++)
        {
            view.ImagePart = new Rect(620 + step * 10, 510 + step * 8, 400, 300);
            DrainRender();
        }
        Assert.Equal(2, view.RasterRenderCount);

        // 拖出保护边外：触发下一次保护边重绘。
        view.ImagePart = new Rect(800, 510, 400, 300);
        DrainRender();
        Assert.Equal(3, view.RasterRenderCount);
    });

    [Fact]
    public void PanPastImageEdgeIntoCheckerboard_DoesNotCauseSpuriousRedraws() => OnSta(() =>
    {
        using var frame = CreateMono8Frame(1000, 800, 100);
        using var view = new ImageSceneView { Width = 400, Height = 300 };
        MeasureArrange(view, 400, 300);

        view.Scene = new ImageScene { Image = frame };
        view.ImagePart = new Rect(0, 0, 400, 300);
        DrainRender();
        Assert.Equal(1, view.RasterRenderCount);

        // 往左上方拖出图像边界露出棋盘格，交集仍在 [0..400] × [0..300] 内，不应触发任何重绘。
        view.ImagePart = new Rect(-50, -40, 400, 300);
        DrainRender();
        view.ImagePart = new Rect(-120, -90, 400, 300);
        DrainRender();
        Assert.Equal(1, view.RasterRenderCount);
    });

    [Fact]
    public void NewScene_Zoom_AndBrushEdit_DoNotExpandGuardMargin_AndBrushAlwaysInvalidates() => OnSta(() =>
    {
        using var frame = CreateMono8Frame(2000, 1500, 120);
        using var brush = new MaskBrushEditor(2000, 1500);
        using var view = new ImageSceneView { Width = 400, Height = 300 };
        MeasureArrange(view, 400, 300);

        view.Scene = new ImageScene { Image = frame };
        view.ImagePart = new Rect(600, 500, 400, 300);
        DrainRender();
        Assert.Equal(1, view.RasterRenderCount);
        Assert.Equal(400 * 300, view.RasterPixelCount);

        // 滚轮缩放（比例变化）：不带保护边。
        view.ImagePart = new Rect(650, 540, 300, 225);
        DrainRender();
        Assert.Equal(2, view.RasterRenderCount);
        Assert.Equal(300 * 225, view.RasterPixelCount);

        // 同一 MaskBrushEditor 原地落笔并通知 SetEditorRaster：必须重绘且不带保护边。
        brush.BeginStroke(750, 620, 15, BrushMode.Paint);
        view.SetEditorRaster(new EditorRaster(brush, default));
        DrainRender();
        Assert.Equal(3, view.RasterRenderCount);
        Assert.Equal(300 * 225, view.RasterPixelCount);

        brush.ContinueStroke(780, 640);
        brush.EndStroke();
        view.SetEditorRaster(new EditorRaster(brush, default));
        DrainRender();
        Assert.Equal(4, view.RasterRenderCount);
        Assert.Equal(300 * 225, view.RasterPixelCount);

        // 连续运行切换新场景：不带保护边。
        view.Scene = new ImageScene { Image = frame };
        DrainRender();
        Assert.Equal(5, view.RasterRenderCount);
        Assert.Equal(300 * 225, view.RasterPixelCount);
    });

    [Fact]
    public void HighResolution4KPan_ClampsGuardMarginToKeepNativeResolution() => OnSta(() =>
    {
        using var frame = CreateMono8Frame(5472, 3648, 128);
        using var view = new ImageSceneView { Width = 3840, Height = 2100 };
        MeasureArrange(view, 3840, 2100);
        var dpi = VisualTreeHelper.GetDpi(view).DpiScaleX;
        // 选使 1:1 采样接近 3840 设备像素的视野（无轮廓 maxScale = 1，所以光栅宽直接等于可见原图宽）。
        view.Scene = new ImageScene { Image = frame };
        view.ImagePart = new Rect(500, 500, 3840, 2100);
        DrainRender();
        Assert.Equal(1, view.RasterRenderCount);

        // 平移触发保护边：光栅宽度必须 <= MaxRasterSide，且不得把超出 4096 宽的原图硬压缩进 4096（保持 1:1）。
        view.ImagePart = new Rect(520, 500, 3840, 2100);
        DrainRender();
        Assert.Equal(2, view.RasterRenderCount);
        var bmp = view.CurrentRasterBitmap!;
        Assert.True(bmp.PixelWidth <= ViewportRasterizer.MaxRasterSide, $"PixelWidth={bmp.PixelWidth} exceeded MaxRasterSide");
        // 若 DPI >= 1，maxScale=1 限制有效缩放为 1.0，每侧最多扩到总宽 <= 4094，保持像素 1:1 清晰度。
        if (dpi >= 1.0)
            Assert.InRange(bmp.PixelWidth, 3840, ViewportRasterizer.MaxRasterSide);
    });

    [Fact]
    public void OffscreenUnloaded_ClearsRasterCache_AndRedrawsOnReload() => OnSta(() =>
    {
        using var frame = CreateMono8Frame(1000, 800, 128);
        using var view = new ImageSceneView { Width = 400, Height = 300 };
        MeasureArrange(view, 400, 300);

        view.Scene = new ImageScene { Image = frame };
        view.ImagePart = new Rect(100, 100, 400, 300);
        DrainRender();
        Assert.Equal(1, view.RasterRenderCount);

        view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        Assert.Equal(0, view.RasterPixelCount);

        view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        DrainRender();
        Assert.Equal(2, view.RasterRenderCount);
        Assert.True(view.RasterPixelCount > 0);
    });

    [Fact]
    public void CachedRegions_WhenSwitchingVectorOnlyOverlay_CompletesSynchronouslyWithSingleRender() => OnSta(() =>
    {
        using var frame = CreateMono8Frame(600, 400, 128);
        using var region = new SingleRegion(ImageRuns.Rectangle(50, 50, 200, 200));
        using var view = new ImageSceneView { Width = 300, Height = 200 };
        MeasureArrange(view, 300, 200);

        view.Scene = new ImageScene { Image = frame, Regions = [region] };
        view.ImagePart = new Rect(0, 0, 600, 400);
        view.PendingRegionLoadTask.GetAwaiter().GetResult();
        DrainRender();
        var rendersAfterInitial = view.RasterRenderCount;

        // 仅切换矢量轮廓，区域实例与之前完全一致：应命中同步快路径，只触发 1 次光栅渲染。
        var contour = new ImageContourSet([new ImageContour([(0.0, 0.0), (100.0, 100.0)])], [0, 1]);
        view.Scene = new ImageScene { Image = frame, Regions = [region], Contours = [contour] };
        Assert.True(view.PendingRegionLoadTask.IsCompleted);
        DrainRender();

        Assert.Equal(rendersAfterInitial + 1, view.RasterRenderCount);
        Assert.Equal(1, region.Reads);
    });

    private sealed class SingleRegion(ImageRuns runs) : IRegion
    {
        private int reads;
        public int Reads => Volatile.Read(ref reads);
        public int ObjectCount => 1;
        public IReadOnlyList<RegionObjectSummary> Objects => [];
        public double Area => runs.Count;
        public double CenterX => 0;
        public double CenterY => 0;
        public RegionBounds Bounds => RegionRunsAlgebra.ComputeBounds(runs);
        public bool IsEmpty => false;
        public bool IsDisposed => false;
        public ValueTask<ImageRuns> ReadRunsAsync(int objectIndex, CancellationToken cancellationToken = default)
            => ReadUnionRunsAsync(cancellationToken);
        public ValueTask<ImageRuns> ReadUnionRunsAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref reads);
            return ValueTask.FromResult(runs);
        }
        public void Dispose() { }
    }

    private static PooledImageFrame CreateMono8Frame(int width, int height, byte value)
    {
        var length = checked(width * height);
        var owner = OwnedImageMemory.Allocate(length);
        owner.Memory.Span.Fill(value);
        return PooledImageFrame.Create(owner, width, height, width, ImagePixelFormat.Mono8, length);
    }

    private static void MeasureArrange(FrameworkElement element, double width, double height)
    {
        var size = new Size(width, height);
        element.Measure(size);
        element.Arrange(new Rect(size));
        element.UpdateLayout();
    }

    private static void DrainRender()
        => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static void OnSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}

