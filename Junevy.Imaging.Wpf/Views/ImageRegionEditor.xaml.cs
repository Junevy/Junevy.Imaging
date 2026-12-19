using Junevy.Imaging.Editing;
using Junevy.Imaging.Frame;
using Junevy.Imaging.ROI;
using Junevy.Imaging.Wpf.Editing;
using Junevy.Imaging.Wpf.Rendering;
using Junevy.Imaging.Wpf.Scene;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Junevy.Imaging.Wpf.Views;

/// <summary>
/// 通用图像编辑 View：基于统一的 <see cref="ImageSceneView"/> 视口承载背景、坐标映射与像素探针，
/// 在其上叠加只读/ROI 图层并路由画笔、几何拖动、自定义工具与右键平移手势。
/// 训练、推理、存储及 Prism 对话框生命周期由宿主负责。
/// </summary>
public partial class ImageRegionEditor : UserControl
{
    /// <summary>鼠标捕获期间正在进行的手势；同一时刻至多一个，开始新手势前先结束旧的。</summary>
    private enum Gesture { None, Paint, Pan, DragObject, CustomTool }

    private readonly MatrixTransform overlayTransform = new();
    private Gesture gesture;
    // DragObject：被拖对象在按下时的样子、被拖的手柄、按下点（原图坐标）。
    private EditorObject? dragObject;
    private string dragHandle = nameof(RoiDragHandle.Move);
    private ImagePoint dragStart;
    // Pan：右键按下时的视口坐标与起始视野，直接平移 ImageSceneView.ImagePart。
    private Point panStartDip;
    private Rect panStartPart;
    private EditorCanvasPresenter? roiPresenter, readOnlyPresenter;
    // 当前订阅了事件的会话；Session 属性变化时它仍是旧会话，直到 Attach 换掉。
    private ImageEditorSession? attached;
    private IImageFrame? boundImage;

    public ImageRegionEditor()
    {
        InitializeComponent();
        SceneView.BuiltInMouseInteractionEnabled = false;
        ReadOnlyCanvas.RenderTransform = overlayTransform;
        RoiCanvas.RenderTransform = overlayTransform;
        Loaded += (_, _) => Attach(Session);
        Unloaded += (_, _) => { FinishGesture(); Detach(); };
        CanvasHost.LostMouseCapture += (_, _) => FinishGesture();
        SceneView.ViewportChanged += (_, _) => SyncOverlayTransform();
        SceneView.SizeChanged += (_, _) => SyncOverlayTransform();
        PreviewKeyDown += OnPreviewKeyDown;
    }

    public static readonly DependencyProperty SessionProperty = DependencyProperty.Register(
        nameof(Session), typeof(ImageEditorSession), typeof(ImageRegionEditor),
        new PropertyMetadata(null, (d, e) => ((ImageRegionEditor)d).Attach((ImageEditorSession?)e.NewValue)));

    public static readonly DependencyProperty OverlayContentProperty = DependencyProperty.Register(
        nameof(OverlayContent), typeof(object), typeof(ImageRegionEditor),
        new PropertyMetadata(null));

    public static readonly DependencyProperty ShowPixelProbeProperty = DependencyProperty.Register(
        nameof(ShowPixelProbe), typeof(bool), typeof(ImageRegionEditor),
        new PropertyMetadata(true));

    public static readonly DependencyProperty ShowCenterCrosshairProperty = DependencyProperty.Register(
        nameof(ShowCenterCrosshair), typeof(bool), typeof(ImageRegionEditor),
        new PropertyMetadata(false));

    public static readonly DependencyProperty PixelProbeFormatterProperty = DependencyProperty.Register(
        nameof(PixelProbeFormatter), typeof(Func<PixelProbeSample, string>), typeof(ImageRegionEditor),
        new PropertyMetadata(null));

    public static readonly DependencyProperty UseDarkCheckerboardProperty = DependencyProperty.Register(
        nameof(UseDarkCheckerboard), typeof(bool?), typeof(ImageRegionEditor),
        new PropertyMetadata(null));

    public ImageEditorSession? Session
    {
        get => (ImageEditorSession?)GetValue(SessionProperty);
        set => SetValue(SessionProperty, value);
    }

    /// <summary>覆盖在画布之上的自定义 UI 元素默认继承宿主 DataContext，不随会话的 CanEdit 整体禁用。</summary>
    public object? OverlayContent
    {
        get => GetValue(OverlayContentProperty);
        set => SetValue(OverlayContentProperty, value);
    }

    /// <summary>是否启用按住 Ctrl 显示像素探针。</summary>
    public bool ShowPixelProbe
    {
        get => (bool)GetValue(ShowPixelProbeProperty);
        set => SetValue(ShowPixelProbeProperty, value);
    }

    /// <summary>是否显示窗口中心十字准心。</summary>
    public bool ShowCenterCrosshair
    {
        get => (bool)GetValue(ShowCenterCrosshairProperty);
        set => SetValue(ShowCenterCrosshairProperty, value);
    }

    /// <summary>自定义像素探针文本格式器。</summary>
    public Func<PixelProbeSample, string>? PixelProbeFormatter
    {
        get => (Func<PixelProbeSample, string>?)GetValue(PixelProbeFormatterProperty);
        set => SetValue(PixelProbeFormatterProperty, value);
    }

    /// <summary>是否强制使用深色棋盘格背景；null 表示自动。</summary>
    public bool? UseDarkCheckerboard
    {
        get => (bool?)GetValue(UseDarkCheckerboardProperty);
        set => SetValue(UseDarkCheckerboardProperty, value);
    }

    private void Attach(ImageEditorSession? session)
    {
        Detach();
        attached = session;
        EditorRoot.DataContext = session;
        roiPresenter?.Clear();
        roiPresenter = null;
        readOnlyPresenter?.Clear();
        readOnlyPresenter = null;
        if (session is null) return;
        session.Objects.CollectionChanged += OnObjectsChanged;
        session.ReadOnlyObjects.CollectionChanged += OnObjectsChanged;
        session.PropertyChanged += OnSessionPropertyChanged;
        session.DisplayInvalidated += OnDisplayInvalidated;
        session.ViewResetRequested += OnViewResetRequested;
        SyncScene(session, fitToWindow: true);
        RefreshObjects();
    }

    private void Detach()
    {
        if (attached is null) return;
        FinishGesture();
        attached.Objects.CollectionChanged -= OnObjectsChanged;
        attached.ReadOnlyObjects.CollectionChanged -= OnObjectsChanged;
        attached.PropertyChanged -= OnSessionPropertyChanged;
        attached.DisplayInvalidated -= OnDisplayInvalidated;
        attached.ViewResetRequested -= OnViewResetRequested;
        attached = null;
        boundImage = null;
        SceneView.SetEditorRaster(null);
        SceneView.Scene = null;
    }

    private void SyncScene(ImageEditorSession session, bool fitToWindow)
    {
        var imageChanged = !ReferenceEquals(boundImage, session.Image);
        boundImage = session.Image;
        if (imageChanged)
            SceneView.Scene = session.Image is { } frame ? new ImageScene { Image = frame, Domain = frame.Domain, PreparedDomain = session.DomainIndex } : null;

        SceneView.SetEditorRaster(session.Raster);

        if (fitToWindow || imageChanged)
            SceneView.FitToWindow();

        SyncOverlayTransform();
    }

    private void OnViewResetRequested(object? sender, EventArgs e)
    {
        SceneView.FitToWindow();
        SyncOverlayTransform();
    }

    // Esc：放弃进行中的任何手势并回到选择工具。
    private void OnPreviewKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape) return;
        Session?.CancelStroke();
        Session?.EndGeometryEdit(true);
        Session?.EndCustomTool(true);
        FinishGesture();
        Session?.UseSelectCommand.Execute();
        args.Handled = true;
    }

    private void OnObjectsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (Session is not { } session) return;
        if (roiPresenter is null || readOnlyPresenter is null) { RefreshObjects(); return; }
        if (ReferenceEquals(sender, session.Objects)) roiPresenter.ApplyChange(e, session.Objects);
        else readOnlyPresenter.ApplyChange(e, session.ReadOnlyObjects);
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (Session is not { } session) return;
        if (e.PropertyName == nameof(ImageEditorSession.Image))
            SyncScene(session, fitToWindow: false);
        if (e.PropertyName is nameof(ImageEditorSession.ImageWidth)
            or nameof(ImageEditorSession.ImageHeight)
            or nameof(ImageEditorSession.SelectedObject)
            or nameof(ImageEditorSession.IsSelectionTool)
            or nameof(ImageEditorSession.CanEdit))
            UpdateRoiState();
        if (e.PropertyName == nameof(ImageEditorSession.CanEdit)) FinishGesture();
    }

    private void OnDisplayInvalidated(object? sender, EventArgs e) => SceneView.SetEditorRaster(attached?.Raster);

    private void SyncOverlayTransform()
    {
        if (SceneViewMapping.TryCreate(SceneView.ImagePart, SceneView.ActualWidth, SceneView.ActualHeight, out var mapping))
            overlayTransform.Matrix = mapping.PixelCenterToView;
        else
            overlayTransform.Matrix = Matrix.Identity;

        UpdateRoiState();
    }

    // 屏幕像素与原图像素之比：手柄与线宽按它反向缩放，在屏幕上保持固定大小。
    private double ObjectScale()
        => SceneViewMapping.TryCreate(SceneView.ImagePart, SceneView.ActualWidth, SceneView.ActualHeight, out var mapping)
            ? Math.Max(0.01, mapping.ScaleX)
            : 1.0;

    private static bool CanEditObjects(ImageEditorSession session) => session.CanEdit && session.IsSelectionTool;

    private void UpdateRoiState()
    {
        if (Session is not { } session) return;
        var scale = ObjectScale();
        roiPresenter?.SetState(session.SelectedObject?.Id, CanEditObjects(session), scale);
        readOnlyPresenter?.SetState(null, false, scale);
    }

    private void RefreshObjects()
    {
        if (Session is not { } session) return;
        var scale = ObjectScale();
        roiPresenter ??= new EditorCanvasPresenter(RoiCanvas, session.GeometryTools, OnObjectPressed);
        readOnlyPresenter ??= new EditorCanvasPresenter(ReadOnlyCanvas, session.GeometryTools, (_, _, _) => { });
        readOnlyPresenter.Update(session.ReadOnlyObjects, null, false, scale);
        roiPresenter.Update(session.Objects, session.SelectedObject?.Id, CanEditObjects(session), scale);
    }

    // 在图形或其手柄上按下左键：选中，并在可编辑时开始拖动。
    private void OnObjectPressed(EditorObject item, string handle, MouseButtonEventArgs args)
    {
        if (Session is not { IsSelectionTool: true } session) return;
        session.SelectedObject = item;
        args.Handled = true;
        if (!session.CanEdit) return;
        CanvasHost.Focus();
        FinishGesture();
        gesture = Gesture.DragObject;
        dragObject = item;
        session.BeginGeometryEdit(item);
        dragHandle = ResolveHandle(handle, item.Geometry, Keyboard.Modifiers);
        SceneView.TryWindowToPixelCenter(args.GetPosition(SceneView), out dragStart);
        CanvasHost.CaptureMouse();
    }

    /// <summary>按住修饰键拖动图形本体的快捷方式：Alt 旋转（仅旋转矩形），Shift 调整大小。</summary>
    internal static string ResolveHandle(string handle, EditorGeometry geometry, ModifierKeys modifiers)
    {
        if (handle != nameof(RoiDragHandle.Move)) return handle;
        if (modifiers.HasFlag(ModifierKeys.Alt) && geometry is RotatedRectangleGeometry)
            return nameof(RoiDragHandle.Rotate);
        if (modifiers.HasFlag(ModifierKeys.Shift) && geometry is Junevy.Imaging.ROI.RectangleGeometry or RotatedRectangleGeometry or CircleGeometry)
            return geometry is CircleGeometry ? nameof(RoiDragHandle.Radius) : nameof(RoiDragHandle.BottomRight);
        return handle;
    }

    // 结束当前手势并提交其结果；没有手势时也可调用。释放捕获会再次进入这里，此时已无事可做。
    private void FinishGesture()
    {
        gesture = Gesture.None;
        dragObject = null;
        attached?.EndStroke();
        attached?.EndGeometryEdit();
        attached?.EndCustomTool();
        if (CanvasHost.IsMouseCaptured) CanvasHost.ReleaseMouseCapture();
    }

    private void CanvasHost_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Session is not { CanEdit: true } session) return;
        if (session.HasCustomTool)
        {
            FinishGesture();
            CanvasHost.Focus();
            // 未布局时沿用默认原点，仍把手势的接受权交给工具。
            SceneView.TryWindowToPixelCenter(e.GetPosition(SceneView), out var center);
            if (session.BeginCustomTool(center))
            {
                gesture = Gesture.CustomTool;
                CanvasHost.CaptureMouse();
            }
            e.Handled = true;
            return;
        }

        if (session.MaskTarget is null || session.IsSelectionTool) return;
        CanvasHost.Focus();
        FinishGesture();
        var point = ToImagePoint(e.GetPosition(SceneView));
        session.BeginStroke(point.X, point.Y);
        gesture = Gesture.Paint;
        CanvasHost.CaptureMouse();
        e.Handled = true;
    }

    private void CanvasHost_OnMouseMove(object sender, MouseEventArgs e)
    {
        if (Session is not { } session) return;
        if (!session.CanEdit) { FinishGesture(); return; }
        var leftPressed = e.LeftButton == MouseButtonState.Pressed;
        switch (gesture)
        {
            case Gesture.CustomTool when leftPressed:
                if (SceneView.TryWindowToPixelCenter(e.GetPosition(SceneView), out var toolCenter))
                    session.MoveCustomTool(toolCenter);
                break;
            case Gesture.DragObject when leftPressed && dragObject is not null:
                if (SceneView.TryWindowToPixelCenter(e.GetPosition(SceneView), out var currentCenter))
                    session.DragGeometry(dragObject, dragHandle, dragStart, currentCenter);
                break;
            case Gesture.Paint when leftPressed:
                var point = ToImagePoint(e.GetPosition(SceneView));
                session.ContinueStroke(point.X, point.Y);
                break;
            case Gesture.Pan when e.RightButton == MouseButtonState.Pressed
                && SceneView.ActualWidth > 0 && SceneView.ActualHeight > 0 && !panStartPart.IsEmpty:
                var current = e.GetPosition(SceneView);
                var dxImg = (current.X - panStartDip.X) * panStartPart.Width / SceneView.ActualWidth;
                var dyImg = (current.Y - panStartDip.Y) * panStartPart.Height / SceneView.ActualHeight;
                SceneView.ImagePart = new Rect(
                    panStartPart.X - dxImg,
                    panStartPart.Y - dyImg,
                    panStartPart.Width,
                    panStartPart.Height);
                break;
        }
    }

    private void CanvasHost_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (gesture is Gesture.None or Gesture.Pan) return;
        FinishGesture();
        e.Handled = true;
    }

    private void CanvasHost_OnMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (Session is not { CanEdit: true }) return;
        FinishGesture();
        gesture = Gesture.Pan;
        panStartDip = e.GetPosition(SceneView);
        panStartPart = SceneView.ImagePart;
        CanvasHost.CaptureMouse();
        e.Handled = true;
    }

    private void CanvasHost_OnMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (gesture != Gesture.Pan) return;
        FinishGesture();
        e.Handled = true;
    }

    private void CanvasHost_OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Session is null) return;
        if (SceneView.ZoomAt(e.GetPosition(SceneView), e.Delta))
            e.Handled = true;
    }

    private ImagePoint ToImagePoint(Point sceneViewPoint)
        => SceneView.TryWindowToImage(sceneViewPoint, out var x, out var y)
            ? new ImagePoint(x, y)
            : new ImagePoint(0, 0);
}
