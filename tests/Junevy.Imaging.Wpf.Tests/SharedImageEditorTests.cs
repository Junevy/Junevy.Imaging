using Junevy.Imaging;
using Junevy.Imaging.Editing;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Mask;
using Junevy.Imaging.ROI;
using Junevy.Imaging.Wpf.Editing;
using Junevy.Imaging.Wpf.Tools;
using Junevy.Imaging.Wpf.Views;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using RectGeometry = Junevy.Imaging.ROI.RectangleGeometry;

namespace Junevy.Imaging.Wpf.Tests;

public sealed class SharedImageEditorTests
{
    [Fact]
    public Task ReplacingSelectedObject_PreservesStableSelectionId() => Sta(() =>
    {
        using var frame = Frame(); using var session = Session(frame);
        session.AddRectangleCommand.Execute();
        var id = session.SelectedObjectId;
        Assert.NotNull(id);
        session.SelectedObjectName = "训练区";
        Assert.Equal(id, session.SelectedObjectId);
        Assert.Equal("训练区", session.SelectedObjectName);
        session.SelectedObjectEnabled = false;
        Assert.Equal(id, session.SelectedObjectId);
        Assert.False(session.SelectedObjectEnabled);
        return Task.CompletedTask;
    });

    [Fact]
    public Task GeometryFieldTheShapeLacks_RevertsInsteadOfKeepingTypedValue() => Sta(() =>
    {
        using var frame = Frame(); using var session = Session(frame);
        session.AddRectangleCommand.Execute();
        var before = session.Objects.Single();
        var raised = new List<string?>();
        session.PropertyChanged += (_, args) => raised.Add(args.PropertyName);

        // 矩形只有 4 个字段：第 5 个输入框必须被刷新回 0，而不是留着用户输入的值。
        session.GeometryE = 5;

        Assert.Contains(nameof(ImageEditorSession.GeometryE), raised);
        Assert.Equal(0, session.GeometryE);
        Assert.Same(before, session.Objects.Single());
        return Task.CompletedTask;
    });

    [Fact]
    public Task Reset_AfterCustomTool_ReturnsToSelectTool() => Sta(() =>
    {
        using var frame = Frame(); using var session = Session(frame);
        session.UseCustomTool(new PointCreationTool());
        var raised = new List<string?>();
        session.PropertyChanged += (_, args) => raised.Add(args.PropertyName);

        session.Reset();

        Assert.False(session.HasCustomTool);
        Assert.True(session.IsSelectionTool);
        Assert.Contains(nameof(ImageEditorSession.IsSelectionTool), raised);
        return Task.CompletedTask;
    });

    [Fact]
    public Task EveryObjectWriteValidatesAndFailedBulkLoadPreservesDocument() => Sta(() =>
    {
        using var frame = Frame(); using var session = Session(frame);
        session.AllowedShapes = RoiShape.Rectangle1;
        session.AddRectangleCommand.Execute(); var original = session.Objects.Single();
        var invalid = original with { Geometry = new CircleGeometry(3, 4, 2) };
        Assert.Throws<NotSupportedException>(() => session.ReplaceObject(invalid));
        Assert.Throws<NotSupportedException>(() => session.Objects[0] = invalid);
        Assert.Throws<ArgumentException>(() => session.Objects.Add(original));
        Assert.Throws<ArgumentException>(() => session.LoadObjects([original, original]));
        Assert.Same(original, session.Objects.Single()); Assert.True(session.History.CanUndo);
        Assert.Throws<ArgumentException>(() => session.Objects.Add(original with { Id = Guid.Empty }));
        session.LoadObjects([original with { Id = Guid.NewGuid() }]);
        Assert.Single(session.Objects); Assert.False(session.History.CanUndo);
        return Task.CompletedTask;
    });

    [Fact]
    public Task StandaloneControl_UsesExplicitSessionWithoutPrismOrWorkflow() => Sta(() =>
    {
        using var frame = Frame(); using var session = Session(frame);
        var unrelatedContext = new object();
        var view = new ImageRegionEditor { DataContext = unrelatedContext, Session = session };
        view.Measure(new Size(800, 600)); view.Arrange(new Rect(0, 0, 800, 600)); view.UpdateLayout();
        session.AddRectangleCommand.Execute();
        Assert.Same(unrelatedContext, view.DataContext);
        Assert.Same(session, ((FrameworkElement)view.FindName("EditorRoot")).DataContext);
        Assert.Single(((Canvas)view.FindName("RoiCanvas")).Children);
        Assert.DoesNotContain(typeof(ImageRegionEditor).Assembly.GetReferencedAssemblies(), a =>
            a.Name!.StartsWith("Prism") || a.Name.StartsWith("Node.") || a.Name.Contains("Halcon", StringComparison.OrdinalIgnoreCase));
        foreach (var button in Descendants(view).OfType<System.Windows.Controls.Primitives.ButtonBase>())
            Assert.False(button.GetBindingExpression(System.Windows.Controls.Primitives.ButtonBase.CommandProperty)?.HasError == true);
        view.Session = null;
        Assert.Empty(((Canvas)view.FindName("RoiCanvas")).Children);
        return Task.CompletedTask;
    });

    [Fact]
    public Task MixedHistory_GroupsDragAndRollsBackBrushGeometryAndMetadataInOrder() => Sta(() =>
    {
        using var frame = Frame(); using var session = Session(frame);
        session.AddRectangleCommand.Execute(); var original = session.Objects.Single();
        session.BeginStroke(8, 8); session.EndStroke();
        session.BeginGeometryEdit(original);
        session.DragGeometry(original, "Move", new(0, 0), new(2, 2));
        session.DragGeometry(original, "Move", new(0, 0), new(4, 5));
        session.EndGeometryEdit();
        var moved = session.Objects.Single();
        var classId = 3;
        session.History.Execute(new DelegateEditAction(() => classId = 3, () => classId = 300));
        session.UndoCommand.Execute(); Assert.Equal(3, classId); Assert.Equal(moved, session.Objects.Single());
        session.UndoCommand.Execute(); Assert.Equal(original, session.Objects.Single());
        Assert.Equal(255, session.BrushEditor!.Memory.Span[8 * 64 + 8]);
        session.UndoCommand.Execute(); Assert.True(session.BrushEditor.Memory.Span.IndexOfAnyExcept((byte)0) < 0);
        session.UndoCommand.Execute(); Assert.Empty(session.Objects); Assert.Null(session.SelectedObject);
        session.RedoCommand.Execute(); session.RedoCommand.Execute(); session.RedoCommand.Execute(); session.RedoCommand.Execute();
        Assert.Equal(moved, session.Objects.Single()); Assert.Equal(300, classId);
        session.BeginGeometryEdit(moved);
        session.DragGeometry(moved, "Move", new(0, 0), new(7, 9)); session.EndGeometryEdit(cancel: true);
        Assert.Equal(moved, session.Objects.Single());
        session.UndoCommand.Execute(); Assert.Equal(3, classId); // Cancel did not enter history.
        return Task.CompletedTask;
    });

    [Fact]
    public Task CustomGeometryAndCreationTool_WorkWithoutRoiShapeChanges() => Sta(() =>
    {
        using var frame = Frame(); using var session = Session(frame);
        session.GeometryTools.Register<LabelPoint>(new PointAdapter());
        var view = new ImageRegionEditor { Session = session };
        session.UseCustomTool(new PointCreationTool());
        Assert.True(session.BeginCustomTool(new(10, 20)));
        session.MoveCustomTool(new(12, 22)); session.EndCustomTool();
        var item = session.Objects.Single(); Assert.Equal(new LabelPoint(12, 22), item.Geometry);
        session.UseSelectCommand.Execute();
        session.BeginGeometryEdit(item); session.DragGeometry(item, "point", new(12, 22), new(30, 40)); session.EndGeometryEdit();
        Assert.Equal(new LabelPoint(30, 40), session.Objects.Single().Geometry);
        session.ReadOnlyObjects.Add(new(Guid.NewGuid(), "prediction", new LabelPoint(50, 50)));
        var overlay = (Canvas)view.FindName("ReadOnlyCanvas");
        Assert.False(overlay.IsHitTestVisible); Assert.Single(overlay.Children);
        session.UndoCommand.Execute(); Assert.Equal(new LabelPoint(12, 22), session.Objects.Single().Geometry);
        Assert.Single(session.ReadOnlyObjects); view.Session = null;
        return Task.CompletedTask;
    });

    [Fact]
    public Task MultiClassTarget_RendersLabelsBeyondByteAndJoinsHistory() => Sta(() =>
    {
        using var frame = Frame(); using var session = Session(frame);
        var target = new LabelTarget(session.History); session.SetMaskTarget(target);
        session.BeginStroke(2, 3); session.EndStroke(); Assert.Equal(300, target.Label);
        session.AddCircleCommand.Execute();
        session.UndoCommand.Execute(); Assert.Empty(session.Objects); Assert.Equal(300, target.Label);
        session.UndoCommand.Execute(); Assert.Equal(0, target.Label);
        session.RedoCommand.Execute();
        Assert.Equal(300, target.Label);
        Assert.Equal(0xFF0000FFu, target.GetDisplayColor(2, 3));
        Assert.Equal(80, frame.Pixels().Span[3 * 64 + 2]);
        session.SetImageAsync(frame).GetAwaiter().GetResult(); Assert.True(target.Disposed); Assert.False(session.History.CanUndo);
        return Task.CompletedTask;
    });

    [Fact]
    public Task SwitchingImages_InvalidatesPreviewAndReleasesOwnedTarget() => Sta(() =>
    {
        using var first = Frame(); using var second = Frame(); using var session = Session(first);
        var oldTarget = session.BrushEditor!; var oldMemory = oldTarget.Memory;
        var stamp = session.Stamp;
        var owner = OwnedImageMemory.Allocate(64 * 64); owner.Memory.Span.Fill(255);
        using var result = PooledImageMask.Create(owner, 64, 64, 64, 64 * 64);
        session.SetImageAsync(second).GetAwaiter().GetResult();
        Assert.False(session.IsCurrent(stamp)); Assert.False(session.SetEffectiveRegion(result, stamp));
        Assert.Throws<ObjectDisposedException>(() => { _ = oldMemory.Span.Length; });
        Assert.Equal(80, first.Pixels().Span[0]); // Source is borrowed, never disposed by the editor.
        Assert.Null(session.MaskTarget); Assert.Empty(session.Objects);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Revision_RejectsPreviewAfterMetadataUndo() => Sta(() =>
    {
        using var frame = Frame(); using var session = Session(frame);
        var label = 0; var before = session.Stamp;
        session.History.Execute(new DelegateEditAction(() => label = 0, () => label = 1));
        Assert.False(session.IsCurrent(before)); var applied = session.Stamp;
        session.History.Undo(); Assert.Equal(0, label); Assert.False(session.IsCurrent(applied));
        return Task.CompletedTask;
    });

    [Fact]
    public Task Snapshot_OwnsStableMaskAndSourceLeaseAcrossImageRetirement() => Sta(() =>
    {
        // 直接观察源存储：owner 释放后其 Memory 不可再读，证明最后一个租约结束才归还存储。
        var sourceOwner = OwnedImageMemory.Allocate(64 * 64); sourceOwner.Memory.Span.Fill(80);
        using var source = PooledImageFrame.Create(sourceOwner, 64, 64, 64, ImagePixelFormat.Mono8, 64 * 64);
        using var next = Frame(); using var session = Session(source);
        session.BeginStroke(8, 8); session.EndStroke();
        using var snapshot = session.CaptureSnapshot();
        var originalMemory = sourceOwner.Memory;
        source.Dispose(); session.SetImageAsync(next).GetAwaiter().GetResult();
        using var outstanding = snapshot.Image.AcquireLease();
        Assert.Equal(80, outstanding.Memory.Span[0]);
        Assert.Equal(255, ((BinaryMaskSnapshot)snapshot.Mask!).Mask.Pixels().Span[8 * 64 + 8]);
        snapshot.Dispose();
        Assert.Equal(80, outstanding.Memory.Span[0]);
        outstanding.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { _ = originalMemory.Span.Length; });
        return Task.CompletedTask;
    });

    private sealed record LabelPoint(double X, double Y) : EditorGeometry;

    [Fact]
    public Task OperationRunner_RejectsConcurrentWorkAndReleasesCanceledSnapshot() => Sta(async () =>
    {
        using var frame = Frame(); using var session = Session(frame);
        var runner = new EditorOperationRunner(session);
        IImageMask? capturedMask = null;
        Task<EditorOperationResult<int>>? reentrant = null;
        session.BeginStroke(8, 8);
        session.History.Changed += (_, _) =>
        {
            if (runner.IsBusy) reentrant = runner.RunAsync((_, _) => Task.FromResult(2));
        };
        var task = runner.RunAsync(async (snapshot, token) =>
        {
            capturedMask = ((BinaryMaskSnapshot)snapshot.Mask!).Mask;
            await Task.Delay(Timeout.Infinite, token); return 1;
        });
        Assert.True(runner.IsBusy); Assert.False(session.CanEdit);
        Assert.NotNull(reentrant);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reentrant!);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync((_, _) => Task.FromResult(2)));
        runner.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.False(runner.IsBusy); Assert.True(session.CanEdit);
        Assert.Throws<ObjectDisposedException>(() => capturedMask!.AcquireLease());
        session.Reset();
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync((_, _) => Task.FromResult(2)));
        Assert.False(runner.IsBusy); Assert.False(session.CanEdit);
    });

    [Fact]
    public Task OperationRunner_SupportsTypedNonShapeBackendAndMarksLateResult() => Sta(async () =>
    {
        using var source = Frame(); using var next = Frame(); using var session = Session(source);
        var runner = new EditorOperationRunner(session);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var parameters = new AnnotationOptions(300);
        async Task<LabelSnapshot> Preview(EditorSnapshot snapshot, AnnotationOptions options, CancellationToken token)
        {
            await release.Task.WaitAsync(token);
            using var lease = snapshot.Image.AcquireLease(); Assert.Equal(80, lease.Memory.Span[0]);
            return new(options.ClassId);
        }
        var task = runner.RunAsync((snapshot, token) => Preview(snapshot, parameters, token));
        source.Dispose(); session.SetImageAsync(next).GetAwaiter().GetResult(); release.SetResult();
        var result = await task;
        using (result.Value) Assert.Equal(300, result.Value.Label);
        Assert.False(result.IsCurrent); Assert.False(runner.IsBusy);
        Assert.False(session.CanEdit); // Must not restore the prior image's state onto a new image.
    });
    private sealed record AnnotationOptions(ushort ClassId);
    private sealed class PointAdapter : IEditorGeometryAdapter
    {
        public FrameworkElement CreateVisual(Action<string, MouseButtonEventArgs> beginDrag)
        {
            var point = new Ellipse { Width = 5, Height = 5, Fill = Brushes.Cyan };
            point.MouseDown += (_, args) => beginDrag("point", args); return point;
        }
        public void UpdateVisual(FrameworkElement visual, EditorObject item, bool selected, bool canEdit, double scale)
        { var p = (LabelPoint)item.Geometry; Canvas.SetLeft(visual, p.X); Canvas.SetTop(visual, p.Y); }
        public EditorGeometry Drag(EditorGeometry original, string handle, ImagePoint start, ImagePoint current)
            => new LabelPoint(current.X, current.Y);
    }
    private sealed class PointCreationTool : IImageEditorTool
    {
        private ImagePoint current;
        public string Name => "关键点";
        public bool Begin(ImageEditorSession session, ImagePoint point) { current = point; return true; }
        public void Move(ImageEditorSession session, ImagePoint point) => current = point;
        public void Complete(ImageEditorSession session) => session.AddObject(new(Guid.NewGuid(), "label", new LabelPoint(current.X, current.Y)));
        public void Cancel(ImageEditorSession session) { }
    }
    private sealed class LabelTarget(EditHistory history) : IMaskEditTarget
    {
        public int Width => 64;
        public int Height => 64;
        public EditHistory History => history;
        public bool IsStrokeActive { get; private set; }
        public bool Disposed { get; private set; }
        public ushort Label { get; private set; }
        public event EventHandler<MaskChangedEventArgs>? MaskChanged;
        public void BeginStroke(double x, double y, int size, BrushMode mode) => IsStrokeActive = true;
        public void ContinueStroke(double x, double y) { }
        public bool EndStroke()
        {
            IsStrokeActive = false; History.Execute(new DelegateEditAction(() => Set(0), () => Set(300))); return true;
        }
        private void Set(ushort value) { Label = value; MaskChanged?.Invoke(this, new(new(0, 0, 64, 64))); }
        public void CancelStroke() => IsStrokeActive = false;
        public bool Clear() { Set(0); return true; }
        public uint GetDisplayColor(int x, int y) => Label == 300 ? 0xFF0000FF : 0;
        public IEditorMaskSnapshot CreateEditSnapshot() => new LabelSnapshot(Label);
        public void Dispose() => Disposed = true;
    }
    private sealed record LabelSnapshot(ushort Label) : IEditorMaskSnapshot
    {
        public int Width => 64;
        public int Height => 64;
        public void Dispose() { }
    }
    private static ImageEditorSession Session(IImageFrame frame)
    {
        var session = new ImageEditorSession(); session.SetImageAsync(frame).GetAwaiter().GetResult();
        session.SetBrushMask(); session.CanEdit = true; return session;
    }
    private static IImageFrame Frame()
    {
        var owner = OwnedImageMemory.Allocate(64 * 64); owner.Memory.Span.Fill(80);
        return PooledImageFrame.Create(owner, 64, 64, 64, ImagePixelFormat.Mono8, 64 * 64);
    }
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i); yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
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
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        await result.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }
}
