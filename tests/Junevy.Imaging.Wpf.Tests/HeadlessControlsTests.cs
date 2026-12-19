using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Junevy.Imaging;
using Junevy.Imaging.Annotation;
using Junevy.Imaging.Editing;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Region;
using Junevy.Imaging.ROI;
using Junevy.Imaging.Text.Gdi;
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
