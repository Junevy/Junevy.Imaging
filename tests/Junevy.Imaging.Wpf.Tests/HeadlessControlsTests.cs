using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Junevy.Imaging;
using Junevy.Imaging.Annotation;
using Junevy.Imaging.Editing;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Region;
using Junevy.Imaging.ROI;
using Junevy.Imaging.Text.Gdi;
using Junevy.Imaging.Wpf.Editing;
using Junevy.Imaging.Wpf.Rendering;
using Junevy.Imaging.Wpf.Scene;
using Junevy.Imaging.Wpf.Tools;
using Junevy.Imaging.Wpf.Views;
using Xunit;
using RectangleGeometry = Junevy.Imaging.ROI.RectangleGeometry;

namespace Junevy.Imaging.Wpf.Tests;

/// <summary>
/// 验证无外壳、零第三方 UI 依赖的独立运行契约：
/// 程序集纯净、无主题字典默认兜底渲染、View 命令、SceneRoiDraftController 与 ROI/区域绘制显示全闭环。
/// </summary>
public sealed class HeadlessControlsTests
{
    [Fact]
    public void Assemblies_HaveZeroHostOrThirdPartyUiDependencies()
    {
        var coreRefs = typeof(ManagedRegion).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Serilog", coreRefs);
        Assert.DoesNotContain("Resources", coreRefs);
        Assert.DoesNotContain("Junevy.Controls", coreRefs);

        var wpfRefs = typeof(ImageSceneView).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Junevy.Imaging", wpfRefs);
        Assert.DoesNotContain("Junevy.Controls", wpfRefs);
        Assert.DoesNotContain("Resources", wpfRefs);
        Assert.DoesNotContain("Serilog", wpfRefs);
        Assert.DoesNotContain("System.Drawing.Common", wpfRefs);
        Assert.DoesNotContain("Prism", wpfRefs);
    }

    [Fact]
    public void ImageSceneView_WithoutAnyThemeDictionary_UsesDefaultBrushesAndCommands() => OnSta(() =>
    {
        using var frame = CreateMono8Frame(300, 200, 120);
        using var region = ManagedRegion.FromRoiSet(300, 200,
            new RoiSet([new Roi(Guid.NewGuid(), "R", new RectangleGeometry(50, 40, 200, 150), RoiPurpose.Adopt)]));

        using var view = new ImageSceneView
        {
            Width = 300,
            Height = 200,
            UseDarkCheckerboard = true,
            ShowPixelProbe = true,
            PixelProbeFormatter = s => $"[{s.Column},{s.Row}]={s.GrayOrRed}",
        };
        MeasureArrange(view, 300, 200);

        Assert.NotNull(view.ContourBrush);
        Assert.NotNull(view.RoiKeepBrush);
        Assert.NotNull(view.RoiRejectBrush);
        Assert.NotNull(view.MeasureShapeBrush);
        Assert.NotNull(view.CrosshairBrush);
        Assert.NotNull(view.ProbeBackground);
        Assert.Same(ImageSceneView.DarkCheckerboardBrush, view.Background);

        view.Scene = new ImageScene
        {
            Image = frame,
            Regions = [region],
            Rois = new RoiSet([new Roi(Guid.NewGuid(), "Box", new RectangleGeometry(20, 20, 100, 100), RoiPurpose.Adopt)]),
            FillRois = true,
        };
        view.FitToWindowCommand.Execute(null);
        view.PendingRegionLoadTask.GetAwaiter().GetResult();
        DrainDispatcher();
        view.RenderNow();

        Assert.True(view.RasterPixelCount > 0);
        var beforeZoomW = view.ImagePart.Width;
        view.ZoomInCommand.Execute(null);
        Assert.True(view.ImagePart.Width < beforeZoomW);
        view.ZoomOutCommand.Execute(null);
        Assert.Equal(beforeZoomW, view.ImagePart.Width, 3);
    });

    [Fact]
    public void SceneRoiDraftController_DrawsConfirmsAndProducesManagedRegion() => OnSta(() =>
    {
        using var frame = CreateMono8Frame(200, 200, 100);
        using var view = new ImageSceneView { Width = 200, Height = 200 };
        MeasureArrange(view, 200, 200);
        view.Scene = new ImageScene { Image = frame };
        view.FitToWindow();

        using var controller = new SceneRoiDraftController { FillDraft = true };
        controller.Attach(view);

        RoiGeometry? committed = null;
        controller.DraftCommitted += g => committed = g;

        Assert.True(controller.BeginRectangleCommand.CanExecute(null));
        controller.BeginRectangleCommand.Execute(null);
        Assert.True(controller.IsEditing);
        Assert.Equal(RoiShape.Rectangle1, controller.ActiveShape);
        Assert.True(view.IsEditingObject);

        Assert.True(controller.ConfirmCommand.CanExecute(null));
        controller.ConfirmCommand.Execute(null);
        Assert.False(controller.IsEditing);
        Assert.False(view.IsEditingObject);
        var rect = Assert.IsType<RectangleGeometry>(committed);

        using var region = ManagedRegion.FromRoiSet(200, 200, new RoiSet([new Roi(Guid.NewGuid(), "Drawn", rect, RoiPurpose.Adopt)]));
        Assert.True(region.Area > 0);
    });

    [Fact]
    public void RotatedRectangleDraft_WithoutThemeDictionary_RendersHittableHandlesAndRotateArc_AndReusesVisualsOnUpdate() => OnSta(() =>
    {
        using var frame = CreateMono8Frame(400, 300, 120);
        using var view = new ImageSceneView { Width = 400, Height = 300 };
        MeasureArrange(view, 400, 300);
        view.Scene = new ImageScene { Image = frame };
        view.FitToWindow();
        view.UpdateLayout();

        using var controller = new SceneRoiDraftController { FillDraft = true };
        controller.Attach(view);
        controller.BeginRotatedRectangleCommand.Execute(null);
        view.UpdateLayout();

        // 校验编辑层所有缩放手柄与旋转弧具备非空画刷，且命中测试可点中右下角手柄与旋转弧。
        var editCanvas = view.Children.OfType<Canvas>().Last();
        var visualCanvas = Assert.IsAssignableFrom<Canvas>(Assert.Single(editCanvas.Children));
        Assert.Equal(11, visualCanvas.Children.Count);
        var visibleArc = Assert.IsType<System.Windows.Shapes.Path>(visualCanvas.Children[10]);
        Assert.Same(Junevy.Imaging.Wpf.Rendering.DefaultBrushes.RotateArc, visibleArc.Stroke);
        foreach (var handle in visualCanvas.Children.OfType<System.Windows.Shapes.Rectangle>().Skip(1))
        {
            Assert.Same(Junevy.Imaging.Wpf.Rendering.DefaultBrushes.HandleFill, handle.Fill);
            Assert.Same(Junevy.Imaging.Wpf.Rendering.DefaultBrushes.HandleStroke, handle.Stroke);
        }

        var geom = Assert.IsType<RotatedRectangleGeometry>(controller.ReadGeometry());
        Assert.True(view.TryImageToWindow(geom.CenterX + geom.HalfWidth + 0.5, geom.CenterY + geom.HalfHeight + 0.5, out var brWin));
        Assert.IsType<System.Windows.Shapes.Rectangle>(VisualTreeHelper.HitTest(view, brWin)?.VisualHit);

        var scale = view.ActualWidth / view.ImagePart.Width;
        var arcRadius = 22.0 / scale;
        var midX = geom.CenterX + geom.HalfWidth + arcRadius * Math.Cos(Math.PI / 4);
        var midY = geom.CenterY + geom.HalfHeight + arcRadius * Math.Sin(Math.PI / 4);
        Assert.True(view.TryImageToWindow(midX + 0.5, midY + 0.5, out var arcWin));
        Assert.IsType<System.Windows.Shapes.Path>(VisualTreeHelper.HitTest(view, arcWin)?.VisualHit);

        // 原地更新草稿应复用同一套保留式图元，而非清空重建。
        view.UpdateDraft(new RotatedRectangleGeometry(geom.CenterX, geom.CenterY, 0.35, geom.HalfWidth, geom.HalfHeight));
        Assert.Same(visualCanvas, Assert.Single(editCanvas.Children));
        Assert.Same(visibleArc, visualCanvas.Children[10]);
    });

    [Fact]
    public void MeasureShapeAdapter_WithoutThemeDictionary_UsesDefaultBrushesForOutlineAndHandles() => OnSta(() =>
    {
        var adapter = new MeasureShapeGeometryAdapter();
        var visual = Assert.IsAssignableFrom<Canvas>(adapter.CreateVisual((_, _) => { }));
        var item = new EditorObject(Guid.NewGuid(), "M", new MeasureCircleGeometry(50, 50, 20));
        adapter.UpdateVisual(visual, item, selected: true, canEdit: true, scale: 1.0);

        var circle = Assert.IsType<System.Windows.Shapes.Ellipse>(visual.Children[0]);
        var handle = Assert.IsType<System.Windows.Shapes.Rectangle>(visual.Children[1]);
        Assert.Same(Junevy.Imaging.Wpf.Rendering.DefaultBrushes.MeasureShape, circle.Stroke);
        Assert.Same(Junevy.Imaging.Wpf.Rendering.DefaultBrushes.HandleFill, handle.Fill);
        Assert.Same(Junevy.Imaging.Wpf.Rendering.DefaultBrushes.HandleStroke, handle.Stroke);
    });

    [Fact]
    public void CommittedRois_FillOnlyWhenRequested() => OnSta(() =>
    {
        var rois = new RoiSet([
            new Roi(Guid.NewGuid(), "矩形", new RectangleGeometry(6, 6, 26, 26), RoiPurpose.Adopt),
            new Roi(Guid.NewGuid(), "旋转矩形", new RotatedRectangleGeometry(48, 16, 0.4, 10, 8), RoiPurpose.Adopt),
            new Roi(Guid.NewGuid(), "圆", new CircleGeometry(80, 16, 10), RoiPurpose.Adopt),
        ]);
        var layer = new SceneVectorLayer { ImagePart = new Rect(0, 0, 96, 32), RoiKeepBrush = Brushes.Green };
        foreach (var fill in new[] { true, false })
        {
            layer.Scene = new ImageScene { Rois = rois, FillRois = fill };
            MeasureArrange(layer, 96, 32);
            // 直接读取透明矢量层的中心像素，避免底图颜色干扰透明度判断。
            var bitmap = new RenderTargetBitmap(96, 32, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(layer);
            var pixel = new byte[4];
            foreach (var x in new[] { 16, 48, 80 })
            {
                bitmap.CopyPixels(new Int32Rect(x, 16, 1, 1), pixel, 4, 0);
                Assert.Equal(fill ? 0x48 : 0, pixel[3]);
            }
        }
    });

    [Fact]
    public void ImageRegionEditor_OverlayInheritsHostAndHonorsIndividualCommands() => OnSta(() =>
    {
        using var session = new Junevy.Imaging.Wpf.Editing.ImageEditorSession { CanEdit = true };
        var add = new Button();
        var reset = new Button();
        add.SetBinding(Button.CommandProperty, nameof(session.AddRotatedRectangleCommand));
        reset.SetBinding(Button.CommandProperty, nameof(session.ResetViewCommand));
        var toolbar = new StackPanel { Children = { add, reset } };
        toolbar.SetBinding(FrameworkElement.DataContextProperty, "EditorSession");
        var editor = new ImageRegionEditor { OverlayContent = toolbar };
        editor.SetBinding(ImageRegionEditor.SessionProperty, "EditorSession");
        // 模拟 Showcase：先创建未选中页的内容，再由宿主设置上下文，最后切换到编辑页。
        var tabs = new TabControl
        {
            Items = { new TabItem(), new TabItem { Content = editor } },
            SelectedIndex = 0,
            DataContext = new { EditorSession = session },
        };
        MeasureArrange(tabs, 400, 240);
        DrainDispatcher();
        tabs.SelectedIndex = 1;
        MeasureArrange(tabs, 400, 240);
        DrainDispatcher();

        Assert.Same(session, editor.Session);
        Assert.Same(session, toolbar.DataContext);
        Assert.Same(session.AddRotatedRectangleCommand, add.Command);
        Assert.True(add.IsEnabled);
        add.Command.Execute(null);
        Assert.Single(session.Objects);

        session.CanEdit = false;
        Assert.False(add.IsEnabled);
        Assert.Same(session.ResetViewCommand, reset.Command);
        Assert.True(reset.IsEnabled);
    });

    [Fact]
    public void ImageRegionEditor_HeadlessCanvas_SupportsOverlaySlotAndEvaluatesRegion() => OnSta(() =>
    {
        using var frame = CreateMono8Frame(200, 160, 110);
        using var session = new Junevy.Imaging.Wpf.Editing.ImageEditorSession();
        session.SetImageAsync(frame).GetAwaiter().GetResult();
        session.SetBrushMask();
        session.CanEdit = true;

        var customHud = new Button { Content = "Custom" };
        var editor = new ImageRegionEditor
        {
            Width = 200,
            Height = 160,
            Session = session,
            OverlayContent = customHud,
        };
        MeasureArrange(editor, 200, 160);

        session.AddRectangleCommand.Execute(null);
        Assert.Single(session.Objects);
        session.BrushEditor!.BeginStroke(100, 80, 9, BrushMode.Paint);
        session.BrushEditor.EndStroke();

        using var region = session.EvaluateManagedRegion(BrushCombineMode.SubtractFromGeometry);
        Assert.False(region.IsEmpty);
        Assert.True(region.Area > 0);
    });

    [Fact]
    public void TextRasterizer_InSeparateGdiPackage_BurnsTextAnnotation()
    {
        using var frame = CreateMono8Frame(160, 80, 50);
        using var rasterizer = new TextRasterizer();
        var (w, h) = rasterizer.Measure("OK", 18);
        Assert.True(w > 0 && h > 0);

        var annotations = new ImageAnnotationSet([new TextAnnotation("OK", 10, 10, 18, new AnnotationColor(0, 255, 0))]);
        using var burned = ImageAnnotationBurner.Burn(frame, annotations, rasterizer);
        Assert.Equal(ImagePixelFormat.Bgr24, burned.PixelFormat);
    }

    [Fact]
    public void PolygonDraft_CommitsAndEditsThroughSessionHistory() => OnSta(() =>
    {
        using var frame = CreateMono8Frame(100, 100, 0);
        using var view = new ImageSceneView { Scene = new ImageScene { Image = frame } };
        MeasureArrange(view, 100, 100);
        view.FitToWindow();
        using var draft = new SceneRoiDraftController();
        draft.Attach(view);
        var star = PolygonGeometry.Regular(50, 50, 30, 5, innerRadius: 14);
        Assert.Equal("Move", ImageRegionEditor.ResolveHandle("Move", star, System.Windows.Input.ModifierKeys.Shift));
        draft.Begin(RoiShape.Polygon, star, true);
        Assert.Same(star, draft.Confirm());
        using var session = new Junevy.Imaging.Wpf.Editing.ImageEditorSession();
        session.SetImageAsync(frame).GetAwaiter().GetResult();
        session.CanEdit = true;
        var item = new EditorObject(Guid.NewGuid(), "星形", star);
        session.LoadObjects([item]);
        session.BeginGeometryEdit(item);
        session.DragGeometry(item, "Move", default, new ImagePoint(5, 1));
        session.DragGeometry(item, "Move", default, default);
        session.EndGeometryEdit();
        Assert.False(session.History.CanUndo);
        Assert.Same(star, session.Objects[0].Geometry);
        session.BeginGeometryEdit(item);
        session.DragGeometry(item, "0", new ImagePoint(50,20), new ImagePoint(50,10));
        session.EndGeometryEdit();
        Assert.Equal(10, Assert.IsType<PolygonGeometry>(session.Objects[0].Geometry).Vertices[0].Y, 6);
        Assert.True(session.EvaluateRegionRuns().Count > 0);
        session.UndoCommand.Execute(null);
        Assert.Same(star, session.Objects[0].Geometry);
    });

    [Fact]
    public void StyledScene_UsesIndependentPolygonFillAndAdjacentRegionColors() => OnSta(() =>
    {
        var roi = new Roi(Guid.NewGuid(), "三角", new PolygonGeometry([(1,1),(21,1),(1,21)]));
        using var region = ManagedRegion.FromObjects([ImageRuns.Rectangle(0,0,6,6), ImageRuns.Rectangle(0,7,6,13)]);
        var scene = new ImageScene
        {
            Rois = new RoiSet([roi]), Regions = [region],
            Styles = new OverlayStyles
            {
                RoiObjects = new Dictionary<Guid, OverlayStyle> { [roi.Id] = new(new(255,0,0), new(0,0,255), FillOpacity: 90) },
                Region = new OverlayStyle(FillOpacity: 75)
            }
        };
        var layer = new SceneVectorLayer { Scene = scene, ImagePart = new Rect(0,0,24,24) };
        MeasureArrange(layer, 24, 24);
        var bitmap = new RenderTargetBitmap(24, 24, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(layer);
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(5, 5, 1, 1), pixel, 4, 0);
        Assert.Equal(new byte[] { 90, 0, 0, 90 }, pixel);

        var loader = new SceneOverlayLoader();
        loader.Load(scene, Dispatcher.CurrentDispatcher, () => { });
        loader.PendingTask.GetAwaiter().GetResult();
        DrainDispatcher();
        var layers = loader.Current.Regions;
        Assert.Equal(4, layers.Count);
        Assert.NotEqual(layers[0].Color, layers[2].Color);
        Assert.Equal(layers[0].Color, layers[1].Color);
        using var renderer = new SceneRasterPresenter();
        var bounds = new Rect(0, 0, 14, 7);
        Assert.True(renderer.Render(null, bounds, bounds, 1, loader.Current, false));
        renderer.CurrentBitmap!.CopyPixels(new Int32Rect(3, 3, 1, 1), pixel, 4, 0);
        Assert.Equal(75, pixel[3]);
        using var frame = CreateMono8Frame(14, 7, 0);
        Assert.True(renderer.Render(frame, bounds, bounds, 1, loader.Current, false));
        var data = new byte[14 * 7 * 4];
        renderer.CurrentBitmap!.CopyPixels(data, 14 * 4, 0);
        var annotations = (scene with { Image = frame, Rois = null }).BuildOverlayAnnotationsAsync().AsTask().GetAwaiter().GetResult();
        using var burn = ImageAnnotationBurner.Burn(frame, annotations);
        using var lease = burn.AcquireLease();
        for (int i = 0; i < 14 * 7; i++)
            Assert.True(lease.Memory.Span.Slice(i * 3, 3).SequenceEqual(data.AsSpan(i * 4, 3)));
        var next = scene with { Styles = new OverlayStyles { Region = new OverlayStyle(Stroke: new(255,0,0)) } };
        loader.Load(next, Dispatcher.CurrentDispatcher, () => { });
        Assert.Same(layers[1].Runs, loader.Current.Regions.FirstOrDefault().Runs);
        Assert.Equal(new AnnotationColor(255,0,0), loader.Current.Regions[0].Color);
        loader.Release();
    });

    [Fact]
    public void EditorAndDraft_UseSamePixelCenters() => OnSta(() =>
    {
        using var frame = CreateMono8Frame(100, 100, 0);
        using var session = new Junevy.Imaging.Wpf.Editing.ImageEditorSession();
        session.SetImageAsync(frame).GetAwaiter().GetResult();
        var editor = new ImageRegionEditor { Session = session };
        MeasureArrange(editor, 400, 400);
        var view = (ImageSceneView)editor.FindName("SceneView");
        view.FitToWindow();
        Assert.True(view.TryImageToWindow(10.5, 10.5, out var center));
        var canvas = (Canvas)editor.FindName("RoiCanvas");
        Assert.Equal(center, canvas.RenderTransform.Transform(new Point(10,10)));
    });

    private static PooledImageFrame CreateMono8Frame(int width, int height, byte fill)
    {
        var length = width * height;
        var owner = OwnedImageMemory.Allocate(length);
        owner.Memory.Span.Fill(fill);
        return PooledImageFrame.Create(owner, width, height, width, ImagePixelFormat.Mono8, length);
    }

    private static void MeasureArrange(FrameworkElement element, double width, double height)
    {
        var size = new Size(width, height);
        element.Measure(size);
        element.Arrange(new Rect(size));
        element.UpdateLayout();
    }

    private static void DrainDispatcher()
        => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private sealed record MissingTool : CustomRoiGeometry
    {
        public override IReadOnlyList<(double X, double Y)> Outline => [(0, 0), (15, 0), (0, 15)];
        public override ImageRuns Rasterize(int width, int height, CancellationToken token = default)
            => new PolygonGeometry(Outline).Rasterize(width, height, token);
    }

    private sealed class FailingAdapter : IEditorGeometryAdapter
    {
        public Border? LastVisual { get; private set; }
        public FrameworkElement CreateVisual(Action<string, System.Windows.Input.MouseButtonEventArgs> press)
            => LastVisual = new Border();
        public void UpdateVisual(FrameworkElement visual, EditorObject item, bool selected, bool canEdit, double scale)
        {
            visual.Width = item.Geometry is MissingTool ? 20 : 10;
            if (item.Geometry is MissingTool) throw new InvalidOperationException("模拟绘制失败");
        }
        public EditorGeometry Drag(EditorGeometry original, string handle, ImagePoint start, ImagePoint current)
            => original;
    }

    [Fact]
    public void ThrowingAdapter_RollsBackModelAndVisual() => OnSta(() =>
    {
        using var view = new ImageSceneView();
        var tool = new FailingAdapter();
        view.GeometryTools.Register<PolygonGeometry>(tool);
        view.GeometryTools.Register<MissingTool>(tool);
        var polygon = PolygonGeometry.Regular(16, 16, 12, 6);
        var item = new EditorObject(Guid.NewGuid(), "测试", polygon);
        view.BeginEdit(item);
        var original = tool.LastVisual!;
        // 跨类型切换走 BeginEdit，确保仍实际触发适配器的绘制异常。
        Assert.Throws<InvalidOperationException>(() => view.BeginEdit(item with { Geometry = new MissingTool() }));
        Assert.Same(polygon, view.ReadDraft());
        Assert.NotNull(original.Parent);
        Assert.Null(tool.LastVisual!.Parent);
        Assert.Equal(10, original.Width);
    });

    [Fact]
    public void CrossTypeDraftUpdate_RejectsChangeUntilExplicitBegin() => OnSta(() =>
    {
        using var view = new ImageSceneView();
        using var draft = new SceneRoiDraftController();
        draft.Attach(view);
        var polygon = PolygonGeometry.Regular(16, 16, 12, 6);
        var circle = new CircleGeometry(5, 5, 2);
        draft.Begin(RoiShape.Polygon, polygon);
        Assert.Throws<InvalidOperationException>(() => view.UpdateDraft(circle));
        Assert.Same(polygon, draft.Confirm());
        draft.Begin(RoiShape.Polygon, polygon);
        draft.Begin(RoiShape.Circle, circle);
        Assert.Same(circle, draft.Confirm());
    });

    [Fact]
    public void FailedDraftReplacement_PreservesPreviousGeometry() => OnSta(() =>
    {
        using var view = new ImageSceneView();
        using var draft = new SceneRoiDraftController();
        draft.Attach(view);
        var polygon = PolygonGeometry.Regular(16, 16, 12, 6);
        draft.Begin(RoiShape.Polygon, polygon);
        Assert.Throws<NotSupportedException>(() => view.UpdateDraft(new MissingTool()));
        Assert.Same(polygon, draft.ReadGeometry());
        Assert.Throws<NotSupportedException>(() => draft.Begin(RoiShape.Custom, new MissingTool()));
        Assert.Same(polygon, draft.Confirm());
    });

    [Fact]
    public void AdjacentAutomaticColor_AvoidsPinnedNeighbor()
    {
        var styles = new OverlayStyles { Region = new(FillOpacity: 100), RegionObjects =
            new Dictionary<int, OverlayStyle> { [0] = new(Stroke: OverlayPalette.RegionObjects[1], FillOpacity: 100) } };
        var items = new List<ImageAnnotation>();
        styles.AppendRegions([ImageRuns.Rectangle(4,4,12,12), ImageRuns.Rectangle(4,13,12,20)], items);
        Assert.NotEqual(items[1].Color, items[3].Color);
        Assert.NotEqual(items[0].Color, items[2].Color);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RegionScreenAndBurn_MatchAtOneToOne(bool styled, bool concave)
        => AssertScreenMatchesBurn(styled, concave
            ? new PolygonGeometry([(3, 5), (28, 6), (25, 23), (15, 12), (4, 24)]).Rasterize(32, 32)
            : ImageRuns.Rectangle(4, 4, 12, 12));

    [Theory]
    [InlineData(-1, 2, -1, 12)]
    [InlineData(0, -1, 12, -1)]
    [InlineData(-2, -2, 12, 12)]
    [InlineData(-10, -10, 50, 50)]
    public void OutsideOutline_OnlyVisibleEdgesThicken(int top, int left, int bottom, int right)
        => AssertScreenMatchesBurn(false, ImageRuns.Rectangle(top, left, bottom, right));

    private static void AssertScreenMatchesBurn(bool styled, ImageRuns runs) => OnSta(() =>
    {
        const int n = 32;
        var memory = OwnedImageMemory.Allocate(n * n);
        memory.Memory.Span.Clear();
        using var frame = PooledImageFrame.Create(memory, n, n, n, ImagePixelFormat.Mono8, n * n);
        using var region = ManagedRegion.FromRuns(runs);
        var loader = new SceneOverlayLoader();
        var scene = new ImageScene { Image = frame, Regions = [region],
            Styles = styled ? new OverlayStyles { Region = new(FillOpacity: 80, LineWidth: 3) } : null };
        loader.Load(scene, Dispatcher.CurrentDispatcher, () => { });
        loader.PendingTask.GetAwaiter().GetResult();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        using var presenter = new SceneRasterPresenter();
        var bounds = new Rect(0, 0, n, n);
        presenter.Render(frame, bounds, bounds, 1, loader.Current, false);
        var data = new byte[n * n * 4];
        presenter.CurrentBitmap!.CopyPixels(data, n * 4, 0);
        using var result = ImageAnnotationBurner.Burn(frame, scene.BuildOverlayAnnotationsAsync().Result);
        using var lease = result.AcquireLease();
        for (int i = 0; i < n * n; i++)
            Assert.True(data.AsSpan(4 * i, 3).SequenceEqual(lease.Memory.Span.Slice(3 * i, 3)), $"pixel {i}");
    });

    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(200)]
    [InlineData(254)]
    public void TranslucentRegionSimd_MatchesBurnerAcrossFullMixedAndTailBlocks(byte opacity) => OnSta(() =>
    {
        // 宽度 113 覆盖 3 个 32 像素 SIMD 块（含全空、全满、混合块）及 17 像素标量尾巴。
        const int w = 113, h = 16;
        var memory = OwnedImageMemory.Allocate(w * h);
        for (int i = 0; i < w * h; i++) memory.Memory.Span[i] = (byte)((i * 73 + 17) & 255);
        using var frame = PooledImageFrame.Create(memory, w, h, w, ImagePixelFormat.Mono8, w * h);
        // 混合左空、连续满块、中间空隙、尾巴半覆盖。
        var runs = RegionRunsAlgebra.Union(
            ImageRuns.Rectangle(2, 5, 13, 84),
            ImageRuns.Rectangle(2, 92, 13, 110));
        using var region = ManagedRegion.FromRuns(runs);
        var scene = new ImageScene
        {
            Image = frame,
            Regions = [region],
            Styles = new OverlayStyles
            {
                Region = new OverlayStyle(Stroke: new(230, 80, 40), Fill: new(35, 175, 245),
                    StrokeOpacity: 0, FillOpacity: opacity)
            }
        };
        var loader = new SceneOverlayLoader();
        loader.Load(scene, Dispatcher.CurrentDispatcher, () => { });
        loader.PendingTask.GetAwaiter().GetResult();
        DrainDispatcher();
        using var presenter = new SceneRasterPresenter();
        var bounds = new Rect(0, 0, w, h);
        Assert.True(presenter.Render(frame, bounds, bounds, 1, loader.Current, false));
        var data = new byte[w * h * 4];
        presenter.CurrentBitmap!.CopyPixels(data, w * 4, 0);
        using var burned = ImageAnnotationBurner.Burn(frame, scene.BuildOverlayAnnotationsAsync().Result);
        using var lease = burned.AcquireLease();
        for (int i = 0; i < w * h; i++)
        {
            Assert.Equal(255, data[4 * i + 3]);
            Assert.True(data.AsSpan(4 * i, 3).SequenceEqual(lease.Memory.Span.Slice(3 * i, 3)), $"pixel {i}");
        }
    });

    [Fact]
    public void SceneOverlayLoader_ReusesColorsWithoutStylesAndRecolorsOnSceneRegionPinChange() => OnSta(() =>
    {
        using var region = ManagedRegion.FromObjects([ImageRuns.Rectangle(0, 0, 6, 6), ImageRuns.Rectangle(0, 7, 6, 13)]);
        var loader = new SceneOverlayLoader();
        var plain = new ImageScene { Regions = [region] };
        loader.Load(plain, Dispatcher.CurrentDispatcher, () => { });
        loader.PendingTask.GetAwaiter().GetResult();
        DrainDispatcher();
        var baseColors = loader.Current.Regions.Select(r => r.Color).ToArray();
        Assert.Equal(2, baseColors.Length);
        Assert.NotEqual(baseColors[0], baseColors[1]);

        // 无样式场景再次切换（如开启 FillRegions）同步命中缓存并保持同色。
        loader.Load(plain with { FillRegions = true }, Dispatcher.CurrentDispatcher, () => { });
        Assert.Equal(baseColors, loader.Current.Regions.Select(r => r.Color).ToArray());

        // 切换到场景级固定描边色 0 + 自动填充，应重算分色避开调色板 0 号色。
        var pinned = plain with
        {
            Styles = new OverlayStyles
            {
                Region = new OverlayStyle(Stroke: OverlayPalette.RegionObjects[0], FillOpacity: 90)
            }
        };
        loader.Load(pinned, Dispatcher.CurrentDispatcher, () => { });
        loader.PendingTask.GetAwaiter().GetResult();
        DrainDispatcher();
        Assert.Equal(4, loader.Current.Regions.Count);
        Assert.NotEqual(OverlayPalette.RegionObjects[0], loader.Current.Regions[0].Color);
        Assert.NotEqual(OverlayPalette.RegionObjects[0], loader.Current.Regions[2].Color);
        Assert.NotEqual(loader.Current.Regions[0].Color, loader.Current.Regions[2].Color);
        loader.Release();
    });

    [Fact]
    public void SceneVectorLayer_SkipsZeroOpacityContours() => OnSta(() =>
    {
        var contours = new ImageContourSet([new ImageContour([(2, 2), (20, 20)])], [0, 1]);
        var layer = new SceneVectorLayer
        {
            ImagePart = new Rect(0, 0, 24, 24),
            Scene = new ImageScene
            {
                Annotations = [new ImageAnnotationSet([new ContourAnnotation(contours, new(255, 0, 0), 3, 0)])]
            }
        };
        MeasureArrange(layer, 24, 24);
        var bitmap = new RenderTargetBitmap(24, 24, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(layer);
        var bytes = new byte[24 * 24 * 4];
        bitmap.CopyPixels(bytes, 24 * 4, 0);
        Assert.All(bytes, b => Assert.Equal((byte)0, b));
    });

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
