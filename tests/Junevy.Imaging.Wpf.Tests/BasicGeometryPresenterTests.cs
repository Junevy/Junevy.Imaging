using System.Runtime.ExceptionServices;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Junevy.Imaging.Editing;
using Junevy.Imaging.ROI;
using Junevy.Imaging.Wpf.Rendering;
using RectangleGeometry = Junevy.Imaging.ROI.RectangleGeometry;
using Xunit;

namespace Junevy.Imaging.Wpf.Tests;

/// <summary>基本 ROI 图元的显示契约：轮廓与手柄的位置都用原图坐标，屏幕尺寸随缩放反向换算。</summary>
public sealed class BasicGeometryPresenterTests
{
    [Fact]
    public void Rectangle_OutlineAndEightHandlesSitOnItsEdges() => RunSta(() =>
    {
        var canvas = new Canvas();
        var presenter = new BasicGeometryPresenter(canvas, (_, _, _) => { });

        presenter.Update(Item(new RectangleGeometry(10, 20, 90, 60)), isSelected: true, canEdit: true, scale: .5);

        var outline = Assert.IsType<Rectangle>(canvas.Children[0]);
        Assert.Equal((10d, 20d, 80d, 40d), (Canvas.GetLeft(outline), Canvas.GetTop(outline), outline.Width, outline.Height));
        Assert.Same(Transform.Identity, outline.RenderTransform);
        Assert.Same(Cursors.SizeAll, outline.Cursor);
        // 顺序：左上、上、右上、右、右下、下、左下、左；8 屏幕像素在 0.5 倍缩放下是 16 原图像素。
        Assert.Equal(
            [(10, 20), (50, 20), (90, 20), (90, 40), (90, 60), (50, 60), (10, 60), (10, 40)],
            HandleCentres(canvas, 8));
        Assert.All(canvas.Children.OfType<Rectangle>().Skip(1), handle => Assert.Equal(16, handle.Width));
    });

    [Fact]
    public void RotatedRectangle_HandlesFollowItsOwnAxesAndOutlineRotatesAboutItsCentre() => RunSta(() =>
    {
        var canvas = new Canvas();
        var presenter = new BasicGeometryPresenter(canvas, (_, _, _) => { });

        // HALCON phi = π/2（逆时针）：局部 +x 指向图像上方，局部 +y 指向图像右方。
        presenter.Update(Item(new RotatedRectangleGeometry(50, 40, Math.PI / 2, 40, 20)), true, true, 1);

        var outline = Assert.IsType<Rectangle>(canvas.Children[0]);
        Assert.Equal((10d, 20d, 80d, 40d), (Canvas.GetLeft(outline), Canvas.GetTop(outline), outline.Width, outline.Height));
        var rotation = Assert.IsType<RotateTransform>(outline.RenderTransform);
        Assert.Equal((-90d, 40d, 20d), (Math.Round(rotation.Angle, 6), rotation.CenterX, rotation.CenterY));
        Assert.Equal(
            [(30, 80), (30, 40), (30, 0), (50, 0), (70, 0), (70, 40), (70, 80), (50, 80)],
            HandleCentres(canvas, 8));
        Assert.Equal(2, canvas.Children.OfType<Path>().Count());
    });

    [Fact]
    public void Circle_HasOneRadiusHandleOnItsRightEdge() => RunSta(() =>
    {
        var canvas = new Canvas();
        var presenter = new BasicGeometryPresenter(canvas, (_, _, _) => { });

        presenter.Update(Item(new CircleGeometry(50, 40, 20)), true, true, 2);

        var outline = Assert.IsType<Ellipse>(canvas.Children[0]);
        Assert.Equal((30d, 20d, 40d, 40d), (Canvas.GetLeft(outline), Canvas.GetTop(outline), outline.Width, outline.Height));
        Assert.Equal([(70, 40)], HandleCentres(canvas, 1));
        Assert.Equal(4, Assert.IsType<Rectangle>(canvas.Children[1]).Width);
    });

    [Fact]
    public void Handles_AppearOnlyWhenSelectedAndEditable_AndStyleFollowsTheObject() => RunSta(() =>
    {
        var canvas = new Canvas();
        var presenter = new BasicGeometryPresenter(canvas, (_, _, _) => { });
        var item = Item(new RectangleGeometry(10, 20, 90, 60)) with { Style = new(Stroke: new(0x11, 0x22, 0x33), StrokeOpacity: 0x80) };

        presenter.Update(item, isSelected: false, canEdit: true, scale: 1);
        var outline = Assert.IsType<Rectangle>(Assert.Single(canvas.Children));
        Assert.Equal(1.25, outline.StrokeThickness);
        Assert.Equal(Color.FromArgb(0x80, 0x11, 0x22, 0x33), Assert.IsType<SolidColorBrush>(outline.Stroke).Color);
        Assert.Equal(1, outline.Opacity);
        Assert.Null(outline.StrokeDashArray);

        presenter.Update(item, isSelected: true, canEdit: false, scale: 1);
        Assert.Single(canvas.Children);
        Assert.Equal(2, outline.StrokeThickness);
        Assert.Same(Cursors.Arrow, outline.Cursor);

        presenter.Update(item, isSelected: true, canEdit: true, scale: 1);
        Assert.Equal(9, canvas.Children.Count);

        presenter.Update(item with { Enabled = false }, isSelected: false, canEdit: true, scale: 1);
        Assert.Same(outline, Assert.Single(canvas.Children));
        Assert.Equal(.35, outline.Opacity);
        Assert.Equal([3d, 2d], outline.StrokeDashArray);
    });

    [Fact]
    public void Pressing_ReportsTheCurrentObjectAndTheHandleThatWasHit() => RunSta(() =>
    {
        var canvas = new Canvas();
        var pressed = new List<(EditorObject Item, RoiDragHandle Handle)>();
        var presenter = new BasicGeometryPresenter(canvas, (item, handle, _) => pressed.Add((item, handle)));
        var first = Item(new RectangleGeometry(10, 20, 90, 60));
        presenter.Update(first, true, true, 1);
        var moved = first with { Geometry = new RectangleGeometry(11, 21, 91, 61) };
        presenter.Update(moved, true, true, 1);

        Press(canvas.Children[0], MouseButton.Left);
        Press(canvas.Children[5], MouseButton.Left);
        Press(canvas.Children[5], MouseButton.Right);

        Assert.Equal([(moved, RoiDragHandle.Move), (moved, RoiDragHandle.BottomRight)], pressed);
    });

    [Fact]
    public void SelectedRoi_HasScreenSizedHandlesAndFollowingRotationArc() => RunSta(() =>
    {
        var canvas = new Canvas();
        var presenter = new BasicGeometryPresenter(canvas, (_, _, _) => { });
        var id = Guid.NewGuid();
        var roi = new EditorObject(id, "rect", new RectangleGeometry(10, 20, 90, 60));
        presenter.Update(roi, true, true, .5);
        Assert.Equal(9, canvas.Children.Count);
        var outline = Assert.IsType<Rectangle>(canvas.Children[0]);
        Assert.Equal(2, outline.StrokeThickness * .5);
        var point = Assert.IsType<Rectangle>(canvas.Children[1]);
        Assert.Equal(16, point.Width);
        var rotated = new EditorObject(id, "rotated", new RotatedRectangleGeometry(50, 40, Math.PI / 2, 40, 20));
        presenter.Update(rotated, true, true, 1);
        Assert.Same(outline, canvas.Children[0]);
        Assert.Equal(11, canvas.Children.Count);
        var arc = Assert.IsType<Path>(canvas.Children[10]);
        var path = Assert.IsType<PathGeometry>(arc.Data);
        Assert.Equal(70, path.Figures[0].StartPoint.X, 6);
        Assert.Equal(-22, path.Figures[0].StartPoint.Y, 6);
        // 无主题字典时手柄与旋转弧必须回落到 DefaultBrushes，不能因 SetResourceReference 未命中退化为 null。
        Assert.Same(DefaultBrushes.RotateArc, arc.Stroke);
        var cornerHandle = Assert.IsType<Rectangle>(canvas.Children[5]);
        Assert.Same(DefaultBrushes.HandleFill, cornerHandle.Fill);
        Assert.Same(DefaultBrushes.HandleStroke, cornerHandle.Stroke);
        presenter.Update(new EditorObject(id, "circle", new CircleGeometry(50, 40, 20)), true, true, 1);
        Assert.Equal(2, canvas.Children.Count);
        Assert.IsType<Ellipse>(canvas.Children[0]);
    });

    [Fact]
    public void HandlesAndRotateArc_FollowThemeResourcesDynamicallyAndFallbackWhenRemoved() => RunSta(() =>
    {
        var canvas = new Canvas();
        var presenter = new BasicGeometryPresenter(canvas, (_, _, _) => { });
        presenter.Update(Item(new RotatedRectangleGeometry(50, 40, 0, 40, 20)), isSelected: true, canEdit: true, scale: 1);

        var handle = Assert.IsType<Rectangle>(canvas.Children[1]);
        var visibleArc = Assert.IsType<Path>(canvas.Children[10]);
        Assert.Same(DefaultBrushes.HandleFill, handle.Fill);
        Assert.Same(DefaultBrushes.HandleStroke, handle.Stroke);
        Assert.Same(DefaultBrushes.RotateArc, visibleArc.Stroke);

        var themeBg = Brushes.Black;
        var themeAccent = Brushes.Lime;
        var themeWarning = Brushes.Red;
        canvas.Resources["Theme.Brush.Background.App"] = themeBg;
        canvas.Resources["Theme.Brush.Accent.Primary"] = themeAccent;
        canvas.Resources["Theme.Brush.Status.Warning"] = themeWarning;

        Assert.Same(themeBg, handle.Fill);
        Assert.Same(themeAccent, handle.Stroke);
        Assert.Same(themeWarning, visibleArc.Stroke);

        canvas.Resources.Remove("Theme.Brush.Background.App");
        canvas.Resources.Remove("Theme.Brush.Accent.Primary");
        canvas.Resources.Remove("Theme.Brush.Status.Warning");

        Assert.Same(DefaultBrushes.HandleFill, handle.Fill);
        Assert.Same(DefaultBrushes.HandleStroke, handle.Stroke);
        Assert.Same(DefaultBrushes.RotateArc, visibleArc.Stroke);
    });

    private static EditorObject Item(EditorGeometry geometry) => new(Guid.NewGuid(), "roi", geometry);

    // 手柄是轮廓之后的前 count 个方块；返回它们的中心（原图坐标，四舍五入到整数）。
    private static (int X, int Y)[] HandleCentres(Canvas canvas, int count)
        => canvas.Children.OfType<Rectangle>().Skip(canvas.Children[0] is Rectangle ? 1 : 0).Take(count)
            .Select(handle => ((int)Math.Round(Canvas.GetLeft(handle) + handle.Width / 2),
                (int)Math.Round(Canvas.GetTop(handle) + handle.Height / 2)))
            .ToArray();

    private static void Press(System.Windows.UIElement element, MouseButton button)
        => element.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, button) { RoutedEvent = Mouse.MouseDownEvent });

    private static void RunSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}
