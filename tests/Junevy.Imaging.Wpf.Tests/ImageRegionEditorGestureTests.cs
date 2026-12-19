using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Windows.Threading;
using Junevy.Imaging;
using Junevy.Imaging.Editing;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Wpf.Editing;
using Junevy.Imaging.Wpf.Tools;
using Junevy.Imaging.Wpf.Views;
using Xunit;

namespace Junevy.Imaging.Wpf.Tests;

/// <summary>
/// 编辑视图的鼠标手势路由：按下开始哪种手势、松开提交什么、哪些事件被标记为已处理。
/// 无窗口环境下鼠标位置不可控，所以断言不依赖具体坐标（笔刷大到覆盖整幅 64×64 图）。
/// </summary>
public sealed class ImageRegionEditorGestureTests
{
    [Fact]
    public Task LeftPressWithBrushTool_StartsAStrokeAndReleaseCommitsOneUndoStep() => Sta(() =>
    {
        using var frame = Frame(); using var session = Session(frame);
        var view = new ImageRegionEditor { Session = session };
        session.UsePaintCommand.Execute();
        session.BrushSize = 255;

        var press = Raise(view, UIElement.MouseLeftButtonDownEvent, MouseButton.Left);

        Assert.True(press.Handled);
        Assert.True(session.MaskTarget!.IsStrokeActive);
        Assert.Contains((byte)255, session.BrushEditor!.Memory.ToArray());

        var release = Raise(view, UIElement.MouseLeftButtonUpEvent, MouseButton.Left);

        Assert.True(release.Handled);
        Assert.False(session.MaskTarget.IsStrokeActive);
        Assert.True(session.History.CanUndo);
        Assert.False(Raise(view, UIElement.MouseLeftButtonUpEvent, MouseButton.Left).Handled);
    });

    [Fact]
    public Task LeftPress_IsIgnoredWithTheSelectionToolOrWhenEditingIsOff() => Sta(() =>
    {
        using var frame = Frame(); using var session = Session(frame);
        var view = new ImageRegionEditor { Session = session };

        Assert.False(Raise(view, UIElement.MouseLeftButtonDownEvent, MouseButton.Left).Handled);

        session.UsePaintCommand.Execute();
        session.CanEdit = false;
        Assert.False(Raise(view, UIElement.MouseLeftButtonDownEvent, MouseButton.Left).Handled);
        Assert.False(session.MaskTarget!.IsStrokeActive);
        Assert.False(session.History.CanUndo);
    });

    [Fact]
    public Task TurningEditingOffOrDetaching_EndsTheStrokeInProgress() => Sta(() =>
    {
        using var frame = Frame(); using var session = Session(frame);
        var view = new ImageRegionEditor { Session = session };
        session.UsePaintCommand.Execute();
        session.BrushSize = 255;

        Raise(view, UIElement.MouseLeftButtonDownEvent, MouseButton.Left);
        session.CanEdit = false;
        Assert.False(session.MaskTarget!.IsStrokeActive);
        Assert.True(session.History.CanUndo);

        session.CanEdit = true;
        session.UseEraseCommand.Execute();
        Raise(view, UIElement.MouseLeftButtonDownEvent, MouseButton.Left);
        Assert.True(session.MaskTarget.IsStrokeActive);
        view.Session = null;
        Assert.False(session.MaskTarget.IsStrokeActive);
        Assert.DoesNotContain((byte)255, session.BrushEditor!.Memory.ToArray());
    });

    [Fact]
    public Task RightPress_PansOnlyWhileEditableAndIsEndedByRightReleaseNotLeft() => Sta(() =>
    {
        using var frame = Frame(); using var session = Session(frame);
        var view = new ImageRegionEditor { Session = session };

        Assert.False(Raise(view, UIElement.MouseRightButtonUpEvent, MouseButton.Right).Handled);
        Assert.True(Raise(view, UIElement.MouseRightButtonDownEvent, MouseButton.Right).Handled);
        Assert.False(Raise(view, UIElement.MouseLeftButtonUpEvent, MouseButton.Left).Handled);
        Assert.True(Raise(view, UIElement.MouseRightButtonUpEvent, MouseButton.Right).Handled);
        Assert.False(Raise(view, UIElement.MouseRightButtonUpEvent, MouseButton.Right).Handled);

        session.CanEdit = false;
        Assert.False(Raise(view, UIElement.MouseRightButtonDownEvent, MouseButton.Right).Handled);
    });

    [Fact]
    public Task RightPressDuringAStroke_CommitsTheStrokeBeforePanning() => Sta(() =>
    {
        using var frame = Frame(); using var session = Session(frame);
        var view = new ImageRegionEditor { Session = session };
        session.UsePaintCommand.Execute();
        session.BrushSize = 255;
        Raise(view, UIElement.MouseLeftButtonDownEvent, MouseButton.Left);

        Raise(view, UIElement.MouseRightButtonDownEvent, MouseButton.Right);

        Assert.False(session.MaskTarget!.IsStrokeActive);
        Assert.True(session.History.CanUndo);
        // 进入平移后，左键松开不再属于任何手势。
        Assert.False(Raise(view, UIElement.MouseLeftButtonUpEvent, MouseButton.Left).Handled);
    });

    [Fact]
    public Task PressingAnObject_SelectsItAndTheDragEndsOnRelease() => Sta(() =>
    {
        using var frame = Frame(); using var session = Session(frame);
        var view = new ImageRegionEditor { Session = session };
        session.AddRectangleCommand.Execute();
        session.AddCircleCommand.Execute();
        var rectangle = session.Objects[0];
        Assert.Same(session.Objects[1], session.SelectedObject);
        var canvas = (Canvas)view.FindName("RoiCanvas");
        var outline = ((Canvas)canvas.Children[0]).Children.OfType<Rectangle>().First();

        var press = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Mouse.MouseDownEvent };
        outline.RaiseEvent(press);

        Assert.True(press.Handled);
        Assert.Same(rectangle, session.SelectedObject);
        Assert.True(Raise(view, UIElement.MouseLeftButtonUpEvent, MouseButton.Left).Handled);
        Assert.False(Raise(view, UIElement.MouseLeftButtonUpEvent, MouseButton.Left).Handled);

        // 不可编辑时仍可选中，但不开始拖动。
        session.CanEdit = false;
        session.SelectedObject = null;
        var readOnlyPress = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Mouse.MouseDownEvent };
        outline.RaiseEvent(readOnlyPress);
        Assert.Same(rectangle, session.SelectedObject);
        Assert.False(Raise(view, UIElement.MouseLeftButtonUpEvent, MouseButton.Left).Handled);
    });

    [Fact]
    public Task CustomTool_ReceivesBeginAndCompleteAndOwnsTheLeftButton() => Sta(() =>
    {
        using var frame = Frame(); using var session = Session(frame);
        var view = new ImageRegionEditor { Session = session };
        var tool = new RecordingTool { AcceptBegin = true };
        session.UseCustomTool(tool);

        Assert.True(Raise(view, UIElement.MouseLeftButtonDownEvent, MouseButton.Left).Handled);
        Assert.Equal(["Begin"], tool.Calls);
        Assert.False(session.MaskTarget!.IsStrokeActive);
        Assert.True(Raise(view, UIElement.MouseLeftButtonUpEvent, MouseButton.Left).Handled);
        Assert.Equal(["Begin", "Complete"], tool.Calls);

        // 工具拒绝开始：按下仍被工具吃掉，但没有手势，松开不处理。
        tool.AcceptBegin = false;
        Assert.True(Raise(view, UIElement.MouseLeftButtonDownEvent, MouseButton.Left).Handled);
        Assert.False(Raise(view, UIElement.MouseLeftButtonUpEvent, MouseButton.Left).Handled);
        Assert.Equal(["Begin", "Complete", "Begin"], tool.Calls);
    });

    [Fact]
    public Task Wheel_ZoomsInAndOutByAFixedRatio_AndResetRestoresFit() => Sta(() =>
    {
        using var frame = Frame(); using var session = Session(frame);
        var view = new ImageRegionEditor { Session = session, Width = 256, Height = 256 };
        view.Measure(new Size(256, 256));
        view.Arrange(new Rect(0, 0, 256, 256));
        view.UpdateLayout();

        var sceneView = Assert.IsType<ImageSceneView>(view.FindName("SceneView"));
        var host = (UIElement)view.FindName("CanvasHost");
        var initialWidth = sceneView.ImagePart.Width;
        Assert.Equal(64.0, initialWidth, 6);

        host.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = UIElement.MouseWheelEvent });
        Assert.Equal(initialWidth / 1.15, sceneView.ImagePart.Width, 6);

        host.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120) { RoutedEvent = UIElement.MouseWheelEvent });
        Assert.Equal(initialWidth, sceneView.ImagePart.Width, 6);

        // 缩放后执行 ResetViewCommand，ImageSceneView 自动恢复适应窗口。
        host.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, 120) { RoutedEvent = UIElement.MouseWheelEvent });
        Assert.NotEqual(initialWidth, sceneView.ImagePart.Width);
        session.ResetViewCommand.Execute();
        Assert.Equal(initialWidth, sceneView.ImagePart.Width, 6);
    });

    [Fact]
    public void ModifierKeys_TurnDraggingTheBodyIntoRotateOrResize()
    {
        var rectangle = new Junevy.Imaging.ROI.RectangleGeometry(0, 0, 4, 4);
        var rotated = new Junevy.Imaging.ROI.RotatedRectangleGeometry(5, 5, 0, 2, 2);
        var circle = new Junevy.Imaging.ROI.CircleGeometry(5, 5, 2);
        static string Resolve(string handle, EditorGeometry geometry, ModifierKeys keys)
            => ImageRegionEditor.ResolveHandle(handle, geometry, keys);

        Assert.Equal("Move", Resolve("Move", rotated, ModifierKeys.None));
        Assert.Equal("Rotate", Resolve("Move", rotated, ModifierKeys.Alt));
        Assert.Equal("Rotate", Resolve("Move", rotated, ModifierKeys.Alt | ModifierKeys.Shift));
        Assert.Equal("Move", Resolve("Move", rectangle, ModifierKeys.Alt));
        Assert.Equal("BottomRight", Resolve("Move", rectangle, ModifierKeys.Shift));
        Assert.Equal("BottomRight", Resolve("Move", rotated, ModifierKeys.Shift));
        Assert.Equal("Radius", Resolve("Move", circle, ModifierKeys.Shift));
        // 已经按在手柄上时修饰键不起作用；自定义几何没有内置的缩放手柄。
        Assert.Equal("Left", Resolve("Left", rotated, ModifierKeys.Alt | ModifierKeys.Shift));
        Assert.Equal("Move", Resolve("Move", new CustomGeometry(), ModifierKeys.Shift));
    }

    [Fact]
    public Task Domain_OneViewportDarkensOutsideAndClipsContinuousPaintThroughHoles() => Sta(async () =>
    {
        using var source = Frame();
        using var frame = ImageFrameSharing.Share(source, Junevy.Imaging.Region.ManagedRegion.FromRuns(Junevy.Imaging.Region.RegionRunsAlgebra.Difference(Junevy.Imaging.Region.ImageRuns.Rectangle(6, 6, 57, 57), Junevy.Imaging.Region.ImageRuns.Rectangle(25, 25, 38, 38))));
        using var session = new ImageEditorSession();
        await session.SetImageAsync(frame);
        session.SetBrushMask();
        session.CanEdit = true;
        session.BrushSize = 5;
        var view = new ImageRegionEditor { Session = session };
        var scene = Assert.IsType<ImageSceneView>(view.FindName("SceneView"));
        scene.Measure(new Size(64, 64));
        scene.Arrange(new Rect(0, 0, 64, 64));
        scene.ImagePart = new Rect(0, 0, 64, 64);
        scene.RenderNow();
        var bitmap = scene.CurrentRasterBitmap!;
        Assert.True(bitmap.PixelWidth >= 64);
        byte[] Pixel(int x, int y)
        {
            var bytes = new byte[4];
            // 有处理域时边界按设备像素栅格化，125% 等缩放下不能把图像坐标当作栅格下标。
            bitmap.CopyPixels(new Int32Rect((int)((x + .5) * bitmap.PixelWidth / 64),
                (int)((y + .5) * bitmap.PixelHeight / 64), 1, 1), bytes, 4, 0);
            return bytes;
        }
        Assert.Equal(new byte[] { 26, 26, 26, 255 }, Pixel(1, 32));
        Assert.Equal(Pixel(1, 32), Pixel(30, 32));
        Assert.Equal(new byte[] { 80, 80, 80, 255 }, Pixel(12, 32));
        Assert.True(Pixel(6, 32)[2] > Pixel(6, 32)[1]);
        session.BeginStroke(0, 32);
        session.ContinueStroke(63, 32);
        session.EndStroke();
        scene.RenderNow();
        Assert.Same(bitmap, scene.CurrentRasterBitmap);
        Assert.True(Pixel(12, 32)[2] > 80);
        var mask = session.BrushEditor!.Memory;
        for (int x = 0; x < 64; x++)
            Assert.Equal(x is >= 6 and < 25 or > 38 and <= 57, mask.Span[32 * 64 + x] != 0);
        Assert.True(session.History.Undo());
        Assert.DoesNotContain((byte)255, mask.ToArray());
        Assert.True(session.History.Redo());
        Assert.Equal(255, mask.Span[32 * 64 + 12]);
        Assert.Equal(0, mask.Span[32 * 64 + 32]);
        using (var lease = source.AcquireLease()) Assert.Equal(80, lease.Memory.Span[32 * 64 + 1]);

        await session.SetImageAsync(source);
        scene.RenderNow();
        Assert.Null(scene.Scene!.Domain);
        Assert.Null(session.DomainIndex);
        bitmap = scene.CurrentRasterBitmap!;
        Assert.Equal(80, Pixel(1, 32)[0]);
        view.Session = null;
    });

    private sealed record CustomGeometry : EditorGeometry;

    private static MouseButtonEventArgs Raise(ImageRegionEditor view, RoutedEvent routedEvent, MouseButton button)
    {
        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, button) { RoutedEvent = routedEvent };
        ((UIElement)view.FindName("CanvasHost")).RaiseEvent(args);
        return args;
    }

    private static Task Sta(Action action) => Sta(() => { action(); return Task.CompletedTask; });

    private static ImageEditorSession Session(IImageFrame frame)
    {
        var session = new ImageEditorSession();
        session.SetImageAsync(frame).GetAwaiter().GetResult();
        session.SetBrushMask();
        session.CanEdit = true;
        return session;
    }

    private static IImageFrame Frame()
    {
        var owner = OwnedImageMemory.Allocate(64 * 64);
        owner.Memory.Span.Fill(80);
        return PooledImageFrame.Create(owner, 64, 64, 64, ImagePixelFormat.Mono8, 64 * 64);
    }

    private static async Task Sta(Func<Task> action)
    {
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            dispatcher.InvokeAsync(async () =>
            {
                try { await action(); result.TrySetResult(); }
                catch (Exception exception) { result.TrySetException(exception); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await result.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private sealed class RecordingTool : IImageEditorTool
    {
        public List<string> Calls { get; } = [];
        public bool AcceptBegin { get; set; }
        public string Name => "recording";
        public bool Begin(ImageEditorSession session, ImagePoint point) { Calls.Add("Begin"); return AcceptBegin; }
        public void Move(ImageEditorSession session, ImagePoint point) => Calls.Add("Move");
        public void Complete(ImageEditorSession session) => Calls.Add("Complete");
        public void Cancel(ImageEditorSession session) => Calls.Add("Cancel");
    }
}
