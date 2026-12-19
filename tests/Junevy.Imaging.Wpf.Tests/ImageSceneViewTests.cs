using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Junevy.Imaging.Annotation;
using Junevy.Imaging.Editing;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Geometry;
using Junevy.Imaging.Region;
using IRegion = Junevy.Imaging.Region.IRegion;
using Junevy.Imaging.ROI;
using Junevy.Imaging.Wpf.Scene;
using Junevy.Imaging.Wpf.Rendering;
using Junevy.Imaging.Wpf.Tools;
using Junevy.Imaging.Wpf.Views;
using Xunit;

namespace Junevy.Imaging.Wpf.Tests;

/// <summary>
/// <see cref="ImageSceneView"/>（P1 任务二）STA 单元测试：
/// 覆盖绘制次序、已退休区域跳过、场景替换取消后台读取、坐标转换往返、适应窗口保持比例、
/// 与测量形状交互编辑（独立性能探针见 <see cref="SceneRasterPerfProbeTests"/>）。
/// </summary>
public sealed class ImageSceneViewTests
{
    [Fact]
    public void CrosshairSpansTheViewportAndProbeIsOptional() => OnSta(() =>
    {
        using var view = new ImageSceneView { ShowCenterCrosshair = true, CrosshairBrush = Brushes.Red };
        Assert.False(view.ShowPixelProbe);
        view.ShowPixelProbe = true;
        MeasureArrange(view, 320, 180);
        Assert.Single(view.Children.OfType<PixelProbeLayer>());
        var layer = Assert.Single(view.Children.OfType<CenterCrosshairLayer>());
        var drawing = VisualTreeHelper.GetDrawing(layer);
        var lines = drawing.Children.OfType<GeometryDrawing>().Select(item => (LineGeometry)item.Geometry).ToArray();
        Assert.Contains(lines, line => line.StartPoint == new Point(0, 90) && line.EndPoint == new Point(320, 90));
        Assert.Contains(lines, line => line.StartPoint == new Point(160, 0) && line.EndPoint == new Point(160, 180));
        view.ShowPixelProbe = false;
        Assert.Empty(view.Children.OfType<PixelProbeLayer>());
    });

    [Fact]
    public void FitToWindow_PreservesAspectRatio_AndCoordinateRoundTripMatches() => OnSta(() =>
    {
        using var frame = CreateMono8Frame(200, 100, 128);
        using var view = new ImageSceneView { Width = 200, Height = 400 };
        MeasureArrange(view, 200, 400);

        view.Scene = new ImageScene { Image = frame };
        view.FitToWindow();

        // 200x400 (aspect 0.5) displaying 200x100 image: width=200, height=400 centered on y=50 -> top=-150.
        Assert.Equal(200.0, view.ImagePart.Width, 3);
        Assert.Equal(400.0, view.ImagePart.Height, 3);
        Assert.Equal(0.0, view.ImagePart.X, 3);
        Assert.Equal(-150.0, view.ImagePart.Y, 3);

        // Window <-> Image coordinate round-trip
        Assert.True(view.TryImageToWindow(123.5, 45.25, out var pt));
        Assert.True(view.TryWindowToImage(pt, out var rx, out var ry));
        Assert.Equal(123.5, rx, 6);
        Assert.Equal(45.25, ry, 6);
    });

    [Fact]
    public void ImageLargerThanView_RasterIsNotLayoutClipped() => OnSta(() =>
    {
        // 原图（边缘坐标即光栅 Image 的本地坐标）远大于控件：光栅 Image 不能被按控件尺寸做布局裁剪，
        // 否则缩小后只剩左上角一小块可见，其余区域为黑色背景。
        using var frame = CreateMono8Frame(2000, 1500, 128);
        using var view = new ImageSceneView { Width = 400, Height = 300 };
        MeasureArrange(view, 400, 300);

        view.Scene = new ImageScene { Image = frame };
        view.FitToWindow();
        view.RenderNow();
        MeasureArrange(view, 400, 300);

        var image = FindDescendant<System.Windows.Controls.Image>(view);
        Assert.NotNull(image);
        Assert.Null(System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(image!));
        Assert.True(image!.DesiredSize.Width >= 2000 && image.DesiredSize.Height >= 1500);
    });

    [Fact]
    public void RetiredRegion_IsSkippedCleanlyDuringBackgroundLoad() => OnSta(() =>
    {
        using var frame = CreateMono8Frame(64, 64, 100);
        using var retired = new StubRegion(ImageRuns.Rectangle(10, 10, 20, 20));
        using var live = new StubRegion(ImageRuns.Rectangle(30, 30, 40, 40));
        retired.Dispose(); // 已退休，读取时抛 ObjectDisposedException

        using var view = new ImageSceneView { Width = 128, Height = 128 };
        MeasureArrange(view, 128, 128);

        view.Scene = new ImageScene
        {
            Image = frame,
            Domain = retired,
            Regions = [retired, live],
        };
        view.FitToWindow();
        view.PendingRegionLoadTask.GetAwaiter().GetResult();
        DrainDispatcher();
        view.RenderNow();

        Assert.True(view.RasterPixelCount > 0);
    });

    [Fact]
    public void SceneReplacement_CancelsInFlightBackgroundRead() => OnSta(() =>
    {
        using var frame1 = CreateMono8Frame(64, 64, 80);
        using var frame2 = CreateMono8Frame(64, 64, 180);
        var started = new ManualResetEventSlim(false);
        var cancelled = new ManualResetEventSlim(false);
        using var slowRegion = new BlockingRegion(started, cancelled);

        using var view = new ImageSceneView { Width = 128, Height = 128 };
        MeasureArrange(view, 128, 128);

        view.Scene = new ImageScene { Image = frame1, Regions = [slowRegion] };
        Assert.True(started.Wait(TimeSpan.FromSeconds(5)), "后台行程读取应当启动");

        // 立即替换场景：前一次读取的 CancellationToken 必须被取消。
        view.Scene = new ImageScene { Image = frame2 };
        Assert.True(cancelled.Wait(TimeSpan.FromSeconds(5)), "替换场景后未完成的后台读取必须被取消");
    });

    [Fact]
    public void SceneDrawOrder_UpdatesTextLayerWithAnnotations_AndClearsOnNullScene() => OnSta(() =>
    {
        using var frame = CreateMono8Frame(100, 100, 50);
        var text = new TextAnnotation("OK", 10, 12, 14, new AnnotationColor(0, 255, 0));
        var filled = new FilledAnnotation(ImageRuns.Rectangle(5, 5, 15, 15), new AnnotationColor(255, 0, 0), 128);
        var contour = new ContourAnnotation(new ImageContourSet([new ImageContour([(0.0, 0.0), (50.0, 50.0)])], [0, 1]), new AnnotationColor(0, 0, 255), 2);
        var annotations = new ImageAnnotationSet([filled, contour, text]);

        using var view = new ImageSceneView { Width = 200, Height = 200 };
        MeasureArrange(view, 200, 200);

        view.Scene = new ImageScene
        {
            Image = frame,
            Annotations = [annotations],
        };
        view.FitToWindow();
        view.RenderNow();

        Assert.Same(text, Assert.Single(view.TextLayer.Texts!));
        Assert.Equal(view.ImagePart, view.TextLayer.ImagePart);

        view.Scene = null;
        Assert.Empty(view.TextLayer.Texts!);
    });

    [Fact]
    public void MeasureShapeAdapters_EditAndGuardDegenerateDrag() => OnSta(() =>
    {
        var registry = new GeometryToolRegistry();

        // 1. Circle
        var circle = new MeasureCircleGeometry(50, 50, 20);
        var circleAdapter = registry.Get(circle);
        var resizedCircle = Assert.IsType<MeasureCircleGeometry>(
            circleAdapter.Drag(circle, "Radius", new ImagePoint(70, 50), new ImagePoint(90, 50)));
        Assert.Equal(40.0, resizedCircle.Radius, 4);

        // 2. Arc
        var arc = new MeasureArcGeometry(50, 50, 20, 0, Math.PI / 2);
        var arcAdapter = registry.Get(arc);
        var movedArc = Assert.IsType<MeasureArcGeometry>(
            arcAdapter.Drag(arc, "Move", new ImagePoint(50, 50), new ImagePoint(60, 70)));
        Assert.Equal(60.0, movedArc.CenterX, 4);
        Assert.Equal(70.0, movedArc.CenterY, 4);

        // 3. Segment: valid drag preserves polarity; degenerate zero-length drag keeps previous valid shape
        var seg = new MeasureSegmentGeometry(10, 20, 60, 20);
        var segAdapter = registry.Get(seg);
        var validDrag = Assert.IsType<MeasureSegmentGeometry>(
            segAdapter.Drag(seg, "EndPoint", new ImagePoint(60, 20), new ImagePoint(80, 40)));
        Assert.Equal(80.0, validDrag.EndX, 4);
        Assert.Equal(40.0, validDrag.EndY, 4);

        var degenerate = Assert.IsType<MeasureSegmentGeometry>(
            segAdapter.Drag(seg, "EndPoint", new ImagePoint(60, 20), new ImagePoint(10, 20)));
        Assert.Equal(seg, degenerate);
    });

    [Theory]
    [InlineData(ImagePixelFormat.Rgb24)]
    [InlineData(ImagePixelFormat.Bgr24)]
    public void FrameDomain_DimsOnlyOutsideInColorAndDistinguishesEmptyFromMissing(ImagePixelFormat format) => OnSta(() =>
    {
        const int size = 48;
        var bytes = new byte[size * size * 3];
        for (int i = 0; i < bytes.Length; i += 3)
        {
            bytes[i] = 180;
            bytes[i + 1] = 90;
            bytes[i + 2] = 30;
        }
        var original = bytes.ToArray();
        using var raw = PooledImageFrame.Create(new ArrayMemoryOwner(bytes), size, size, size * 3, format, bytes.Length);
        using var limited = ImageFrameSharing.Share(raw, new StubRegion(ImageRuns.Rectangle(8, 8, 39, 39)));
        using var empty = ImageFrameSharing.Share(raw, ManagedRegion.FromRuns(ImageRuns.Empty));
        using var view = new ImageSceneView { Width = size, Height = size };
        MeasureArrange(view, size, size);
        view.ImagePart = new Rect(0, 0, size, size);
        void Show(IImageFrame frame)
        {
            view.Scene = new ImageScene { Image = frame };
            view.PendingRegionLoadTask.GetAwaiter().GetResult();
            DrainDispatcher();
            view.RenderNow();
        }
        byte[] Sample(int x)
        {
            var bitmap = view.CurrentRasterBitmap!;
            var row = ReadRow(bitmap, bitmap.PixelHeight / 2);
            return row.AsSpan(x * bitmap.PixelWidth / size * 4, 4).ToArray();
        }
        byte[] normal = format == ImagePixelFormat.Rgb24 ? [30, 90, 180, 255] : [180, 90, 30, 255];
        byte[] dimmed = format == ImagePixelFormat.Rgb24 ? [10, 30, 60, 255] : [60, 30, 10, 255];
        Show(limited);
        Assert.Equal(normal, Sample(24));
        Assert.Equal(dimmed, Sample(2));
        Show(empty);
        Assert.Equal(dimmed, Sample(24));
        Show(raw);
        Assert.Equal(normal, Sample(2));
        Assert.Equal(original, bytes);
    });

    [Fact]
    public void ZoomedInsideSolidRegion_DrawsZeroOutlinePixelsAtViewportEdges() => OnSta(() =>
    {
        const byte baseGray = 120;
        using var frame = CreateMono8Frame(100, 100, baseGray);
        // 实心区域覆盖 [5..95, 5..95]；放大进入其内部 [20..80, 20..80] 时，视口四边完全在区域内部，不应出现假轮廓线。
        using var solidRegion = new StubRegion(ImageRuns.Rectangle(5, 5, 95, 95));

        using var view = new ImageSceneView
        {
            Width = 120,
            Height = 120,
        };
        MeasureArrange(view, 120, 120);

        view.Scene = new ImageScene
        {
            Image = frame,
            Domain = solidRegion,
            Regions = [solidRegion],
        };
        view.ImagePart = new Rect(20, 20, 60, 60);
        view.PendingRegionLoadTask.GetAwaiter().GetResult();
        DrainDispatcher();
        view.RenderNow();

        Assert.NotNull(view.CurrentRasterBitmap);
        var bmp = view.CurrentRasterBitmap!;
        var stride = bmp.PixelWidth * 4;
        var pixels = new byte[stride * bmp.PixelHeight];
        bmp.CopyPixels(pixels, stride, 0);

        for (var i = 0; i < pixels.Length; i += 4)
        {
            Assert.Equal(baseGray, pixels[i]);     // B
            Assert.Equal(baseGray, pixels[i + 1]); // G
            Assert.Equal(baseGray, pixels[i + 2]); // R
        }
    });

    [Fact]
    public void ZoomedIn_RegionOutline_IsRasterizedAtScreenResolution_AndStaysTwoScreenPixelsWide() => OnSta(() =>
    {
        const byte baseGray = 120;
        using var frame = CreateMono8Frame(100, 100, baseGray);
        using var region = new StubRegion(ImageRuns.Rectangle(40, 40, 59, 59));
        using var view = new ImageSceneView { Width = 200, Height = 200 };
        MeasureArrange(view, 200, 200);

        // 10 倍放大：可见 [30, 50) × [30, 50)，区域左上角落在屏幕 (100, 100)。
        view.Scene = new ImageScene { Image = frame, Regions = [region] };
        view.ImagePart = new Rect(30, 30, 20, 20);
        view.PendingRegionLoadTask.GetAwaiter().GetResult();
        DrainDispatcher();
        view.RenderNow();

        // 光栅是设备像素：200 DIP × 系统 DPI 缩放（125% 时 250 像素）。
        var bitmap = view.CurrentRasterBitmap!;
        var device = (int)Math.Ceiling(200 * VisualTreeHelper.GetDpi(view).DpiScaleX);
        Assert.Equal((device, device), (bitmap.PixelWidth, bitmap.PixelHeight));

        // 区域左边界（第 40 列）落在可见范围正中：第一个采样到第 40 列的设备像素。
        var edge = (int)Math.Ceiling(device / 2.0 - 0.5);
        var row = ReadRow(bitmap, device * 3 / 4);
        Assert.Equal(baseGray, row[(edge - 1) * 4 + 2]);                                   // 区域外
        Assert.Equal((0, 255, 0), (row[edge * 4 + 2], row[edge * 4 + 1], row[edge * 4])); // 轮廓第 1 个屏幕像素
        Assert.Equal((0, 255, 0), (row[(edge + 1) * 4 + 2], row[(edge + 1) * 4 + 1], row[(edge + 1) * 4])); // 第 2 个
        Assert.Equal(baseGray, row[(edge + 2) * 4 + 2]);                                   // 区域内部，不随放大变粗

        // 没有轮廓要画时只画原图像素：放大时按原图分辨率栅格化，像素最少。
        view.Scene = new ImageScene { Image = frame };
        view.ImagePart = new Rect(30, 30, 20, 20);
        view.RenderNow();
        Assert.Equal(20 * 20, view.RasterPixelCount);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ZoomedOut_ThinBarcodeRegionsRemainVisibleBetweenSampleCenters(bool fill) => OnSta(() =>
    {
        // 5472×3648 实图的 Code 128 落在 1731..1734 行；1:16 显示时相邻中心仅采到 1720、1736 行。
        var first = IndexedImageRuns.Create(ImageRuns.Rectangle(1731, 2208, 1734, 3803));
        var second = IndexedImageRuns.Create(ImageRuns.Rectangle(2019, 2444, 2069, 3237));
        // 另测中间有空隙的单像素竖线，避免按外接矩形补画整块区域。
        var vertical = IndexedImageRuns.Create(RegionRunsAlgebra.Union(
            ImageRuns.Rectangle(32, 97, 47, 97), ImageRuns.Rectangle(160, 97, 175, 97)));
        var overlays = new SceneOverlayLoader.Overlays([], [
            new(first, new AnnotationColor(255, 0, 0)), new(second, new AnnotationColor(0, 255, 0)),
            new(vertical, new AnnotationColor(0, 0, 255))], []);
        using var presenter = new SceneRasterPresenter();
        var bounds = new Rect(0, 0, 5472, 3648);
        Assert.True(presenter.Render(null, bounds, bounds, 1d / 16, overlays, fill));
        var bitmap = presenter.CurrentBitmap!;
        Assert.Equal((342, 228), (bitmap.PixelWidth, bitmap.PixelHeight));
        Assert.Equal(255, ReadRow(bitmap, 108)[180 * 4 + 2]);
        Assert.Equal(255, ReadRow(bitmap, 126)[180 * 4 + 1]);
        Assert.Equal(255, ReadRow(bitmap, 2)[6 * 4]);
        Assert.Equal(0, ReadRow(bitmap, 6)[6 * 4 + 3]);
    });

    [Fact]
    public void ZoomedOut_ViewportInsideSolidRegionHasNoFalseOutline() => OnSta(() =>
    {
        var solid = IndexedImageRuns.Create(ImageRuns.Rectangle(-100, -100, 1000, 1000));
        var overlays = new SceneOverlayLoader.Overlays([solid], [], []);
        using var presenter = new SceneRasterPresenter();
        Assert.True(presenter.Render(null, new Rect(0, 0, 1100, 1100), new Rect(101, 103, 301, 207), 0.13, overlays, false));
        var bitmap = presenter.CurrentBitmap!;
        for (int y = 0; y < bitmap.PixelHeight; y++)
            Assert.All(ReadRow(bitmap, y), value => Assert.Equal(0, value));
    });

    [Fact]
    public void MultiObjectRegion_TouchingObjectsAreOutlinedInDifferentPaletteColors() => OnSta(() =>
    {
        const byte baseGray = 120;
        using var frame = CreateMono8Frame(100, 100, baseGray);
        // 两个紧贴的对象：并集只有一条外轮廓，逐对象绘制时各画各的轮廓、颜色不同。
        using var region = new MultiObjectRegion(ImageRuns.Rectangle(20, 10, 79, 49), ImageRuns.Rectangle(20, 50, 79, 89));
        using var view = new ImageSceneView { Width = 100, Height = 100 };
        MeasureArrange(view, 100, 100);

        view.Scene = new ImageScene { Image = frame, Regions = [region] };
        view.ImagePart = new Rect(0, 0, 100, 100);
        view.PendingRegionLoadTask.GetAwaiter().GetResult();
        DrainDispatcher();
        view.RenderNow();

        var bitmap = view.CurrentRasterBitmap!;
        var scale = bitmap.PixelWidth / 100.0;
        var row = ReadRow(bitmap, (int)(50 * scale));
        (byte R, byte G, byte B) At(int column)
        {
            var x = (int)((column + 0.5) * scale) * 4;
            return (row[x + 2], row[x + 1], row[x]);
        }

        var palette = OverlayPalette.RegionObjects;
        Assert.Equal((palette[0].Red, palette[0].Green, palette[0].Blue), At(10));  // 第一个对象左边界
        Assert.Equal((palette[1].Red, palette[1].Green, palette[1].Blue), At(89));  // 第二个对象右边界
        Assert.Equal((palette[1].Red, palette[1].Green, palette[1].Blue), At(50));  // 两对象交界处：第二个对象的左边界
        Assert.Equal(baseGray, At(30).R);                                            // 对象内部
        Assert.Equal(2, region.ObjectReads);
        Assert.Equal(0, region.UnionReads);
    });

    [Fact]
    public void Offscreen_ReleasesRasterAndIndexes_AndReloadsSceneWhenShownAgain() => OnSta(() =>
    {
        using var frame = CreateMono8Frame(64, 64, 90);
        using var region = new StubRegion(ImageRuns.Rectangle(10, 10, 30, 30));
        using var view = new ImageSceneView { Width = 128, Height = 128 };
        MeasureArrange(view, 128, 128);

        var scene = new ImageScene { Image = frame, Regions = [region] };
        view.Scene = scene;
        view.FitToWindow();
        view.PendingRegionLoadTask.GetAwaiter().GetResult();
        DrainDispatcher();
        view.RenderNow();
        Assert.True(view.RasterPixelCount > 0);
        Assert.Equal(1, region.Reads);

        view.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        Assert.Equal(0, view.RasterPixelCount);
        Assert.Same(scene, view.Scene);

        view.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
        view.PendingRegionLoadTask.GetAwaiter().GetResult();
        DrainDispatcher();
        view.RenderNow();
        Assert.True(view.RasterPixelCount > 0);
        Assert.Equal(2, region.Reads); // 离屏释放了索引，重新上屏须再读一次
    });

    [Fact]
    public void SameRegionInstance_InConsecutiveScenes_IsReadOnlyOnce() => OnSta(() =>
    {
        using var frame = CreateMono8Frame(64, 64, 90);
        using var region = new StubRegion(ImageRuns.Rectangle(10, 10, 30, 30));
        using var view = new ImageSceneView { Width = 128, Height = 128 };
        MeasureArrange(view, 128, 128);

        view.Scene = new ImageScene { Image = frame, Regions = [region] };
        view.PendingRegionLoadTask.GetAwaiter().GetResult();
        DrainDispatcher();

        // 切换叠加（加一组轮廓）重建场景：区域实例未变，复用上次的索引。
        var contours = new ImageContourSet([new ImageContour([(0.0, 0.0), (5.0, 5.0)])], [0, 1]);
        view.Scene = new ImageScene { Image = frame, Regions = [region], Contours = [contours] };
        view.PendingRegionLoadTask.GetAwaiter().GetResult();
        DrainDispatcher();

        Assert.Equal(1, region.Reads);
    });

    [Fact]
    public void ViewMapping_PlacesPixelCentersHalfAPixelInsideEdgeCoordinates()
    {
        Assert.True(Junevy.Imaging.Wpf.Rendering.SceneViewMapping.TryCreate(new Rect(10, 20, 50, 25), 500, 250, out var mapping));

        // 像素 (10, 20) 的边缘在控件 (0, 0)，中心在 (5, 5)：ROI、轮廓与交互编辑都按中心摆放，与导出烧入一致。
        Assert.Equal(new Point(0, 0), mapping.EdgeToView.Transform(new Point(10, 20)));
        Assert.Equal(new Point(5, 5), mapping.PixelCenterToView.Transform(new Point(10, 20)));
        Assert.Equal(new Point(10, 20), mapping.ViewToPixelCenter(new Point(5, 5)));
        Assert.False(Junevy.Imaging.Wpf.Rendering.SceneViewMapping.TryCreate(Rect.Empty, 500, 250, out _));
    }

    /// <summary>
    /// 回归（导航到 WorkflowView 时曾在 ImageSceneView 第 329 行抛空引用）：宿主的应用级主题字典在构造期即可解析，
    /// <c>SetResourceReference</c> 会立刻触发画刷同步回调，回调不得早于 <c>vectorLayer</c> 等子元素字段的赋值。
    /// 这里把主题键挂在控件自身的 <see cref="FrameworkElement.Resources"/> 上，等价于"构造期即可解析"。
    /// </summary>
    [Fact]
    public void Construction_WithImmediatelyResolvableThemeResources_AppliesThemToVectorLayer() => OnSta(() =>
    {
        var contour = new SolidColorBrush(Colors.Crimson);
        var roiKeep = new SolidColorBrush(Colors.ForestGreen);
        var roiReject = new SolidColorBrush(Colors.OrangeRed);
        var measure = new SolidColorBrush(Colors.Goldenrod);
        var resources = new ResourceDictionary
        {
            ["Theme.Brush.Background.App"] = new SolidColorBrush(Colors.Black),
            ["Theme.Brush.Accent.Primary"] = contour,
            ["Theme.Brush.Status.Success"] = roiKeep,
            ["Theme.Brush.Status.Danger"] = roiReject,
            ["Theme.Brush.Accent.Secondary"] = measure,
        };

        using var view = new ImageSceneView(resources);

        Assert.Same(contour, view.ContourBrush);
        var layer = Assert.IsType<SceneVectorLayer>(view.Children.OfType<SceneVectorLayer>().Single());
        Assert.Same(contour, layer.DefaultContourBrush);
        Assert.Same(roiKeep, layer.RoiKeepBrush);
        Assert.Same(roiReject, layer.RoiRejectBrush);
        Assert.Same(measure, layer.MeasureShapeBrush);
        Assert.Same(ImageSceneView.DarkCheckerboardBrush, view.Background);
    });

    [Fact]
    public void Background_FollowsThemeAndSwitchesDynamicallyBetweenLightAndDarkCheckerboard() => OnSta(() =>
    {
        var resources = new ResourceDictionary
        {
            ["Theme.Brush.Background.App"] = new SolidColorBrush(Colors.White),
        };

        using var view = new ImageSceneView(resources);
        Assert.Same(ImageSceneView.LightCheckerboardBrush, view.Background);

        // 模拟运行时切换深色主题：替换 Theme.Brush.Background.App 资源后自动切到深色棋盘格。
        resources["Theme.Brush.Background.App"] = new SolidColorBrush(Color.FromRgb(0x23, 0x23, 0x23));
        Assert.Same(ImageSceneView.DarkCheckerboardBrush, view.Background);

        // 切回浅色主题后恢复浅色棋盘格。
        resources["Theme.Brush.Background.App"] = new SolidColorBrush(Colors.White);
        Assert.Same(ImageSceneView.LightCheckerboardBrush, view.Background);
    });

    [Fact]
    public void Background_ExplicitLocalBackgroundIsPreservedAcrossThemeSwitch() => OnSta(() =>
    {
        var resources = new ResourceDictionary
        {
            ["Theme.Brush.Background.App"] = new SolidColorBrush(Colors.White),
        };

        using var view = new ImageSceneView(resources) { Background = Brushes.Transparent };
        Assert.Same(Brushes.Transparent, view.Background);

        resources["Theme.Brush.Background.App"] = new SolidColorBrush(Color.FromRgb(0x23, 0x23, 0x23));
        Assert.Same(Brushes.Transparent, view.Background);
    });

    private static byte[] ReadRow(System.Windows.Media.Imaging.WriteableBitmap bitmap, int y)
    {
        var row = new byte[bitmap.PixelWidth * 4];
        bitmap.CopyPixels(new Int32Rect(0, y, bitmap.PixelWidth, 1), row, row.Length, 0);
        return row;
    }

    private static IImageFrame CreateMono8Frame(int width, int height, byte fill)
    {
        var length = checked(width * height);
        var bytes = new byte[length];
        bytes.AsSpan().Fill(fill);
        return PooledImageFrame.Create(new ArrayMemoryOwner(bytes), width, height, width, ImagePixelFormat.Mono8, length);
    }

    private sealed class ArrayMemoryOwner(byte[] buffer) : System.Buffers.IMemoryOwner<byte>
    {
        public Memory<byte> Memory => buffer;
        public void Dispose() { }
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }

        return null;
    }

    [Fact]
    public void CenterCrosshair_TogglesWithDependencyProperty() => OnSta(() =>
    {
        using var view = new ImageSceneView { Width = 120, Height = 80, CrosshairBrush = Brushes.Red };
        Assert.False(view.IsCenterCrosshairVisible);

        view.ShowCenterCrosshair = true;
        Assert.True(view.IsCenterCrosshairVisible);

        view.ShowCenterCrosshair = false;
        Assert.False(view.IsCenterCrosshairVisible);
    });

    [Fact]
    public void PixelProbe_ReadsDisplayedFrameOnlyInsideImage() => OnSta(() =>
    {
        using var frame = CreateMono8Frame(4, 3, 42);
        (bool Found, string Text) Probe(double row, double column)
        {
            var found = PixelProbeLayer.TryDescribePixel(frame, row, column, null, out var text);
            return (found, text);
        }

        var inside = Probe(1.4, 2.9);
        Assert.True(inside.Found);
        Assert.Contains("42", inside.Text, StringComparison.Ordinal);

        Assert.False(Probe(1, 4).Found);
        Assert.False(Probe(3.2, 1).Found);
        Assert.False(Probe(1, -0.2).Found);

        frame.Dispose();
        Assert.False(Probe(1, 1).Found);
    });

    [Fact]
    public void EditorViewport_UsesBoundedRasterAndOriginalPixelsWhenZoomed() => OnSta(() =>
    {
        var owner = Junevy.Imaging.OwnedImageMemory.Allocate(4000 * 3000);
        owner.Memory.Span.Fill(60);
        owner.Memory.Span[1600 * 4000 + 2500] = 220;
        using var frame = PooledImageFrame.Create(owner, 4000, 3000, 4000, ImagePixelFormat.Mono8, 4000 * 3000);
        using var presenter = new SceneRasterPresenter();
        presenter.Render(frame, new Rect(0, 0, frame.Width, frame.Height), new Rect(0, 0, 4000, 3000), .2,
            SceneOverlayLoader.Overlays.Empty, false, new EditorRaster(null, default));
        Assert.Equal(800 * 600, presenter.RasterPixelCount);
        presenter.Render(frame, new Rect(0, 0, frame.Width, frame.Height), new Rect(2500, 1600, 2, 2), 1,
            SceneOverlayLoader.Overlays.Empty, false, new EditorRaster(null, default));
        var group = Assert.IsType<DrawingGroup>(presenter.Image.Drawing);
        var drawing = Assert.IsType<ImageDrawing>(group.Children[1]);
        var bitmap = Assert.IsType<System.Windows.Media.Imaging.WriteableBitmap>(drawing.ImageSource);
        var pixels = new byte[16]; bitmap.CopyPixels(pixels, 8, 0);
        Assert.Equal(220, pixels[0]); Assert.Equal(60, pixels[4]);
        Assert.Equal(new Rect(2500, 1600, 2, 2), drawing.Rect);
    });

    private static void MeasureArrange(FrameworkElement element, double width, double height)
    {
        var size = new Size(width, height);
        element.Measure(size);
        element.Arrange(new Rect(size));
        element.UpdateLayout();
    }

    private static void DrainDispatcher()
        => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static void OnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new AggregateException(failure);
    }

    private sealed class StubRegion(ImageRuns runs) : IRegion
    {
        private bool disposed;
        private int reads;
        public int Reads => Volatile.Read(ref reads);
        public int ObjectCount => runs.Count == 0 ? 0 : 1;
        public IReadOnlyList<RegionObjectSummary> Objects => [];
        public double Area => runs.Count;
        public double CenterX => 0;
        public double CenterY => 0;
        public RegionBounds Bounds => RegionRunsAlgebra.ComputeBounds(runs);
        public bool IsEmpty => runs.Count == 0;
        public bool IsDisposed => disposed;
        public ValueTask<ImageRuns> ReadRunsAsync(int objectIndex, CancellationToken cancellationToken = default)
            => ReadUnionRunsAsync(cancellationToken);
        public ValueTask<ImageRuns> ReadUnionRunsAsync(CancellationToken cancellationToken = default)
        {
            if (disposed) throw new ObjectDisposedException(nameof(StubRegion));
            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref reads);
            return ValueTask.FromResult(runs);
        }
        public void Dispose() => disposed = true;
    }

    private sealed class MultiObjectRegion(params ImageRuns[] objects) : IRegion
    {
        private int objectReads;
        private int unionReads;
        public int ObjectReads => Volatile.Read(ref objectReads);
        public int UnionReads => Volatile.Read(ref unionReads);
        public int ObjectCount => objects.Length;
        public IReadOnlyList<RegionObjectSummary> Objects { get; } =
            objects.Select(o => new RegionObjectSummary(o.Count, 0, 0)).ToArray();
        public double Area => objects.Sum(o => o.Count);
        public double CenterX => 0;
        public double CenterY => 0;
        public RegionBounds Bounds => RegionRunsAlgebra.ComputeBounds(RegionRunsAlgebra.Union(objects));
        public bool IsEmpty => objects.Length == 0;
        public bool IsDisposed => false;
        public ValueTask<ImageRuns> ReadRunsAsync(int objectIndex, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref objectReads);
            return ValueTask.FromResult(objects[objectIndex]);
        }
        public ValueTask<ImageRuns> ReadUnionRunsAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref unionReads);
            return ValueTask.FromResult(RegionRunsAlgebra.Union(objects));
        }
        public void Dispose() { }
    }

    private sealed class BlockingRegion(ManualResetEventSlim started, ManualResetEventSlim cancelled) : IRegion
    {
        public int ObjectCount => 1;
        public IReadOnlyList<RegionObjectSummary> Objects => [];
        public double Area => 10;
        public double CenterX => 5;
        public double CenterY => 5;
        public RegionBounds Bounds => new(0, 0, 10, 10);
        public bool IsEmpty => false;
        public bool IsDisposed => false;
        public ValueTask<ImageRuns> ReadRunsAsync(int objectIndex, CancellationToken cancellationToken = default)
            => ReadUnionRunsAsync(cancellationToken);
        public async ValueTask<ImageRuns> ReadUnionRunsAsync(CancellationToken cancellationToken = default)
        {
            started.Set();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                return ImageRuns.Empty;
            }
            catch (OperationCanceledException)
            {
                cancelled.Set();
                throw;
            }
        }
        public void Dispose() { }
    }
}
