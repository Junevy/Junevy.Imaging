using PolygonGeometry = Junevy.Imaging.ROI.PolygonGeometry;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Junevy.Imaging.Annotation;
using Junevy.Imaging.Editing;
using Junevy.Imaging.Region;
using Junevy.Imaging.Wpf.Annotation;
using Junevy.Imaging.Wpf.Editing;
using Junevy.Imaging.Wpf.Rendering;
using Junevy.Imaging.Wpf.Scene;
using Junevy.Imaging.Wpf.Tools;

namespace Junevy.Imaging.Wpf.Views;

/// <summary>
/// 与视觉后端无关的统一图像显示与交互编辑控件（编辑器图像窗口与运行界面图像控件共用）。
/// <para>
/// 绘制次序（沿用迁移前 HALCON 窗口的次序）：
/// 1. 底图（Mono8 / Rgb24 / Bgr24）→ 2. 节点轮廓 → 3. 处理域（红色 2px 屏幕轮廓）→ 4. 结果区域（绿色 2px 轮廓或填充）
/// → 5. 图形叠加（填充与轮廓）→ 6. ROI → 7. 测量形状与卡尺预览 → 8. 矢量文字层（<see cref="AnnotationTextLayer"/>，永远在最上层）。
/// </para>
/// <para>
/// 处理域、结果区域与填充类图形叠加由 <see cref="SceneOverlayLoader"/> 在后台读成行程索引（D7）；
/// 图像与控件坐标的换算统一经 <see cref="SceneViewMapping"/>。
/// </para>
/// <para>
/// 离屏（Unloaded）即释放光栅位图与全部行程索引，只保留 <see cref="Scene"/> 这个值；重新上屏（Loaded）时按它重新装载。
/// </para>
/// </summary>
public sealed class ImageSceneView : Grid, IDisposable
{
    private const double MinZoomPartSize = 2.0;
    private const double MaxZoomFactor = 100.0;
    // 平移保护边比例（D3）：仅在同场景、同比例平移越界时四周各扩 25%，并受 MaxRasterSide 反算上限约束。
    private const double PanGuardMarginRatio = 0.25;
    private const double ScaleMatchRelativeTolerance = 1e-4;

    private readonly record struct RasterCacheState(
        ImageScene Scene,
        SceneOverlayLoader.Overlays Overlays,
        int EditorVersion,
        double ScreenScale,
        Rect ContentBounds,
        Rect DrawnBounds,
        bool IsEmptyDraw);

    // 低对比度棋盘格背景（浅色/深色各一份，冻结复用、零逐帧分配），用于衬托底图边界而不抢占视觉注意力。
    internal static readonly DrawingBrush LightCheckerboardBrush = CreateCheckerboardBrush(
        Color.FromRgb(0xFF, 0xFF, 0xFF),
        Color.FromRgb(0xF1, 0xF1, 0xF1));

    internal static readonly DrawingBrush DarkCheckerboardBrush = CreateCheckerboardBrush(
        Color.FromRgb(0x27, 0x27, 0x27),
        Color.FromRgb(0x1F, 0x1F, 0x1F));

    // 监听主题画布背景资源变化以自动切换浅色/深色棋盘格，不覆盖外部显式指定的 Background。
    private static readonly DependencyProperty ThemeBackgroundBrushProperty = DependencyProperty.Register(
        "ThemeBackgroundBrush", typeof(Brush), typeof(ImageSceneView),
        new PropertyMetadata(null, OnThemeBackgroundBrushChanged));

    public static readonly DependencyProperty SceneProperty = DependencyProperty.Register(
        nameof(Scene), typeof(ImageScene), typeof(ImageSceneView),
        new PropertyMetadata(null, OnScenePropertyChanged));

    public static readonly DependencyProperty ImagePartProperty = DependencyProperty.Register(
        nameof(ImagePart), typeof(Rect), typeof(ImageSceneView),
        new FrameworkPropertyMetadata(Rect.Empty, OnImagePartPropertyChanged));

    public static readonly DependencyProperty ContourBrushProperty = DependencyProperty.Register(
        nameof(ContourBrush), typeof(Brush), typeof(ImageSceneView),
        new PropertyMetadata(DefaultBrushes.Contour, OnThemeBrushChanged));

    public static readonly DependencyProperty RoiKeepBrushProperty = DependencyProperty.Register(
        nameof(RoiKeepBrush), typeof(Brush), typeof(ImageSceneView),
        new PropertyMetadata(DefaultBrushes.RoiKeep, OnThemeBrushChanged));

    public static readonly DependencyProperty RoiRejectBrushProperty = DependencyProperty.Register(
        nameof(RoiRejectBrush), typeof(Brush), typeof(ImageSceneView),
        new PropertyMetadata(DefaultBrushes.RoiReject, OnThemeBrushChanged));

    public static readonly DependencyProperty MeasureShapeBrushProperty = DependencyProperty.Register(
        nameof(MeasureShapeBrush), typeof(Brush), typeof(ImageSceneView),
        new PropertyMetadata(DefaultBrushes.MeasureShape, OnThemeBrushChanged));

    public static readonly DependencyProperty ShowCenterCrosshairProperty = DependencyProperty.Register(
        nameof(ShowCenterCrosshair), typeof(bool), typeof(ImageSceneView),
        new PropertyMetadata(false, OnCrosshairChanged));

    public static readonly DependencyProperty CrosshairBrushProperty = DependencyProperty.Register(
        nameof(CrosshairBrush), typeof(Brush), typeof(ImageSceneView),
        new PropertyMetadata(DefaultBrushes.Crosshair, OnCrosshairChanged));

    public static readonly DependencyProperty UseDarkCheckerboardProperty = DependencyProperty.Register(
        nameof(UseDarkCheckerboard), typeof(bool?), typeof(ImageSceneView),
        new PropertyMetadata(null, OnThemeBackgroundBrushChanged));

    public static readonly DependencyProperty PixelProbeFormatterProperty = DependencyProperty.Register(
        nameof(PixelProbeFormatter), typeof(Func<PixelProbeSample, string>), typeof(ImageSceneView),
        new PropertyMetadata(null, (d, _) => ((ImageSceneView)d).pixelProbe?.Refresh()));

    public static readonly DependencyProperty ProbeBackgroundProperty = DependencyProperty.Register(
        nameof(ProbeBackground), typeof(Brush), typeof(ImageSceneView),
        new PropertyMetadata(DefaultBrushes.ProbeBackground));

    public static readonly DependencyProperty ProbeBorderBrushProperty = DependencyProperty.Register(
        nameof(ProbeBorderBrush), typeof(Brush), typeof(ImageSceneView),
        new PropertyMetadata(DefaultBrushes.ProbeBorder));

    public static readonly DependencyProperty ProbeForegroundProperty = DependencyProperty.Register(
        nameof(ProbeForeground), typeof(Brush), typeof(ImageSceneView),
        new PropertyMetadata(DefaultBrushes.ProbeForeground));

    /// <summary>进程级默认像素探针格式器；当实例未显式设置 <see cref="PixelProbeFormatter"/> 时生效，便于宿主一次注入本地化。</summary>
    public static Func<PixelProbeSample, string>? DefaultPixelProbeFormatter { get; set; }

    private readonly SceneRasterPresenter rasterPresenter = new();
    private readonly Image rasterImage;
    private readonly MatrixTransform rasterTransform = new();
    private EditorRaster? editorRaster;
    private readonly SceneVectorLayer vectorLayer;
    private readonly Canvas editCanvas;
    private readonly MatrixTransform editTransform = new();
    private readonly EditorCanvasPresenter editPresenter;
    public GeometryToolRegistry GeometryTools { get; } = new();
    private readonly AnnotationTextLayer textLayer;
    private PixelProbeLayer? pixelProbe;
    public static readonly DependencyProperty ShowPixelProbeProperty = DependencyProperty.Register(
        nameof(ShowPixelProbe), typeof(bool), typeof(ImageSceneView),
        new PropertyMetadata(false, (d, e) => ((ImageSceneView)d).SetPixelProbe((bool)e.NewValue)));

    /// <summary>按住 Ctrl 显示指针处的原图坐标和灰度或 RGB。默认关闭，仅 UI 线程访问。</summary>
    public bool ShowPixelProbe
    {
        get => (bool)GetValue(ShowPixelProbeProperty);
        set => SetValue(ShowPixelProbeProperty, value);
    }

    private void SetPixelProbe(bool enabled)
    {
        if (pixelProbe is not null)
        {
            pixelProbe.Detach();
            Children.Remove(pixelProbe);
            pixelProbe = null;
        }
        if (enabled && !disposed)
            Children.Add(pixelProbe = new PixelProbeLayer(this));
    }

    private readonly CenterCrosshairLayer crosshairLayer = new();

    private readonly SceneOverlayLoader overlayLoader = new();
    private DispatcherOperation? pendingRedraw;
    private RasterCacheState? rasterCache;
    private int editorRasterVersion;
    private int rasterRenderCount;
    private bool disposed;
    // 离屏时释放了光栅与索引；重新上屏时据此按当前场景重新装载。
    private bool released;

    // 交互手势状态：平移或拖动编辑对象手柄。
    private bool isPanning;
    private Point panStartDip;
    private Rect panStartPart;

    private EditorObject? activeEditObject;
    private bool isDraggingEdit;
    private string dragHandle = string.Empty;
    private ImagePoint dragStartImage;
    private EditorGeometry? dragOriginalGeometry;

    public ImageSceneView()
        : this(constructionResources: null)
    {
    }

    /// <summary>
    /// 构造实现。<paramref name="constructionResources"/> 只供测试使用：宿主的主题键由应用级字典提供
    /// （<c>Junevy.Controls</c> 的主题），测试进程没有应用对象，把字典挂在控件自身才能让构造期的
    /// <see cref="FrameworkElement.SetResourceReference"/> 立刻解析到值，从而复现"资源先于字段初始化被解析"的场景。
    /// </summary>
    internal ImageSceneView(ResourceDictionary? constructionResources)
    {
        if (constructionResources is not null) Resources = constructionResources;

        ClipToBounds = true;
        Focusable = true;

        rasterImage = new Image
        {
            Source = rasterPresenter.Image,
            Stretch = Stretch.None,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            RenderTransform = rasterTransform,
        };
        RenderOptions.SetBitmapScalingMode(rasterImage, BitmapScalingMode.NearestNeighbor);

        vectorLayer = new SceneVectorLayer();
        // 先按当前 DP 值同步一次；构造期资源若尚不可解析，之后解析成功时会再经回调同步。
        SyncVectorLayerBrushes();

        editCanvas = new Canvas
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            RenderTransform = editTransform,
        };
        editPresenter = new EditorCanvasPresenter(editCanvas, GeometryTools, OnEditObjectPressed);

        textLayer = new AnnotationTextLayer();

        // 光栅图挂在 Canvas 下：Canvas 以无限尺寸测量子元素、不按自身尺寸裁剪它们。若直接放进 Grid，
        // 内容区域（原图像素尺寸）大于控件时，布局系统会按控件尺寸在 Image 的本地坐标（即原图像素）里加布局裁剪，
        // 再经 RenderTransform 缩小后只剩左上角一小块可见，其余区域露出黑色背景。
        var rasterHost = new Canvas { IsHitTestVisible = false };
        rasterHost.Children.Add(rasterImage);

        Children.Add(rasterHost);
        Children.Add(vectorLayer);
        Children.Add(editCanvas);
        Children.Add(crosshairLayer);
        Children.Add(textLayer);
        SyncCrosshair();

        // 主题画刷必须放在子元素字段（尤其 vectorLayer）赋值之后再设置：SetResourceReference 在资源当场
        // 可解析时会立即触发 OnThemeBrushChanged → SyncVectorLayerBrushes，早于字段赋值就会访问到 null
        // （宿主的应用级主题字典一定可解析，因此这类顺序错误只在真实宿主里暴露，STA 单测看不到）。
        SetResourceReference(ThemeBackgroundBrushProperty, "Theme.Brush.Background.App");
        SyncBackground();
        SetResourceReference(ContourBrushProperty, "Theme.Brush.Accent.Primary");
        SetResourceReference(RoiKeepBrushProperty, "Theme.Brush.Status.Success");
        SetResourceReference(RoiRejectBrushProperty, "Theme.Brush.Status.Danger");
        SetResourceReference(MeasureShapeBrushProperty, "Theme.Brush.Accent.Secondary");
        SetResourceReference(CrosshairBrushProperty, "Theme.Brush.Accent.Primary");
        SetResourceReference(ProbeBackgroundProperty, "Theme.Brush.Surface.Overlay");
        SetResourceReference(ProbeBorderBrushProperty, "Theme.Brush.Border.Default");
        SetResourceReference(ProbeForegroundProperty, "Theme.Brush.Text.Secondary");

        FitToWindowCommand = new EditorCommand(FitToWindow);
        ZoomInCommand = new EditorCommand(() => ZoomAtCenter(120));
        ZoomOutCommand = new EditorCommand(() => ZoomAtCenter(-120));

        SizeChanged += OnViewSizeChanged;
        Loaded += OnViewLoaded;
        Unloaded += OnViewUnloaded;
        LostMouseCapture += (_, _) => FinishInteraction();
        MouseLeftButtonDown += OnMouseLeftDown;
        MouseMove += OnMouseMoved;
        MouseLeftButtonUp += OnMouseLeftUp;
        MouseWheel += OnMouseWheelZoom;
    }

    public ImageScene? Scene
    {
        get => (ImageScene?)GetValue(SceneProperty);
        set => SetValue(SceneProperty, value);
    }

    /// <summary>当前可见的图像范围（像素边缘坐标，与 <see cref="AnnotationTextLayer.ImagePart"/> 约定一致）。</summary>
    public Rect ImagePart
    {
        get => (Rect)GetValue(ImagePartProperty);
        set => SetValue(ImagePartProperty, value);
    }

    public Brush? ContourBrush
    {
        get => (Brush?)GetValue(ContourBrushProperty);
        set => SetValue(ContourBrushProperty, value);
    }

    public Brush? RoiKeepBrush
    {
        get => (Brush?)GetValue(RoiKeepBrushProperty);
        set => SetValue(RoiKeepBrushProperty, value);
    }

    public Brush? RoiRejectBrush
    {
        get => (Brush?)GetValue(RoiRejectBrushProperty);
        set => SetValue(RoiRejectBrushProperty, value);
    }

    public Brush? MeasureShapeBrush
    {
        get => (Brush?)GetValue(MeasureShapeBrushProperty);
        set => SetValue(MeasureShapeBrushProperty, value);
    }

    /// <summary>是否在控件中心显示固定的十字准心（屏幕坐标，不随平移缩放移动）。</summary>
    public bool ShowCenterCrosshair
    {
        get => (bool)GetValue(ShowCenterCrosshairProperty);
        set => SetValue(ShowCenterCrosshairProperty, value);
    }

    /// <summary>中心准心的画刷；默认取主题强调色，深浅主题切换自动生效。</summary>
    public Brush? CrosshairBrush
    {
        get => (Brush?)GetValue(CrosshairBrushProperty);
        set => SetValue(CrosshairBrushProperty, value);
    }

    /// <summary>是否强制使用深色棋盘格背景；null 表示根据宿主主题背景画刷亮度自动判断。</summary>
    public bool? UseDarkCheckerboard
    {
        get => (bool?)GetValue(UseDarkCheckerboardProperty);
        set => SetValue(UseDarkCheckerboardProperty, value);
    }

    /// <summary>自定义像素探针文案格式器；未设置时依次回退至 <see cref="DefaultPixelProbeFormatter"/> 与内置默认格式。</summary>
    public Func<PixelProbeSample, string>? PixelProbeFormatter
    {
        get => (Func<PixelProbeSample, string>?)GetValue(PixelProbeFormatterProperty) ?? DefaultPixelProbeFormatter;
        set => SetValue(PixelProbeFormatterProperty, value);
    }

    /// <summary>像素探针浮层背景画刷。</summary>
    public Brush? ProbeBackground
    {
        get => (Brush?)GetValue(ProbeBackgroundProperty);
        set => SetValue(ProbeBackgroundProperty, value);
    }

    /// <summary>像素探针浮层边框画刷。</summary>
    public Brush? ProbeBorderBrush
    {
        get => (Brush?)GetValue(ProbeBorderBrushProperty);
        set => SetValue(ProbeBorderBrushProperty, value);
    }

    /// <summary>像素探针浮层文字画刷。</summary>
    public Brush? ProbeForeground
    {
        get => (Brush?)GetValue(ProbeForegroundProperty);
        set => SetValue(ProbeForegroundProperty, value);
    }

    /// <summary>适配整幅内容到窗口命令，供外部工具栏直接绑定。</summary>
    public ICommand FitToWindowCommand { get; }

    /// <summary>以视口中心为锚点放大命令，供外部工具栏直接绑定。</summary>
    public ICommand ZoomInCommand { get; }

    /// <summary>以视口中心为锚点缩小命令，供外部工具栏直接绑定。</summary>
    public ICommand ZoomOutCommand { get; }

    /// <summary>中心准心层当前是否可见，供测试观测。</summary>
    internal bool IsCenterCrosshairVisible => crosshairLayer.Show;

    /// <summary>当前视野改变（平移、缩放、适应窗口、尺寸变化或外部写入 <see cref="ImagePart"/>）时触发。</summary>
    public event EventHandler? ViewportChanged;

    /// <summary>用户在交互编辑层拖动 ROI 或测量形状时在 UI 线程触发。</summary>
    public event Action<EditorGeometry>? DraftChanged;

    /// <summary>当前是否有活动的交互编辑对象。</summary>
    public bool IsEditingObject => activeEditObject is not null;

    /// <summary>内置文字层引用，供宿主与测试检查。</summary>
    public AnnotationTextLayer TextLayer => textLayer;

    /// <summary>最近一次场景切换启动的后台行程读取任务，供同步测试或调用方确定性等待叠加装载完成。</summary>
    public Task PendingRegionLoadTask => overlayLoader.PendingTask;

    /// <summary>当前光栅化器像素数。</summary>
    public int RasterPixelCount => rasterPresenter.RasterPixelCount;

    /// <summary>当前光栅后台位图（供单元测试校验像素）。</summary>
    internal System.Windows.Media.Imaging.WriteableBitmap? CurrentRasterBitmap => rasterPresenter.CurrentBitmap;

    /// <summary>实际执行光栅渲染的累计次数（供平移复用单元测试观测）。</summary>
    internal int RasterRenderCount => rasterRenderCount;

    // 笔刷连续变化只刷新当前视口，不重新装载处理域或重建矢量层。
    // MaskBrushEditor 原地修改像素数组，必须递增版本号以使光栅缓存失效。
    internal void SetEditorRaster(EditorRaster? value)
    {
        editorRaster = value;
        editorRasterVersion++;
        QueueRender();
    }

    /// <summary>是否启用内置鼠标交互（左键平移、双击复位、滚轮缩放）；嵌入 <see cref="ImageRegionEditor"/> 时关闭以由编辑器统一路由手势。</summary>
    internal bool BuiltInMouseInteractionEnabled { get; set; } = true;

    /// <summary>将当前场景底图（或独立区域外接矩形）按原比例整幅适配到控件窗口。</summary>
    public void FitToWindow()
    {
        var bounds = ComputeContentBounds(Scene);
        if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
        {
            ImagePart = Rect.Empty;
            return;
        }

        var aspect = ActualWidth > 0 && ActualHeight > 0 ? ActualWidth / ActualHeight : 1.0;
        ImagePart = ComputeFittedPart(bounds, aspect, paddingRatio: Scene?.Image is null ? 0.05 : 0.0);
    }

    /// <summary>控件 DIP 坐标 → 图像边缘坐标；视野无效时返回 false。</summary>
    public bool TryWindowToImage(Point controlPoint, out double imageX, out double imageY)
    {
        if (!TryGetMapping(out var mapping))
        {
            imageX = imageY = 0;
            return false;
        }

        var edge = mapping.ViewToEdge(controlPoint);
        (imageX, imageY) = (edge.X, edge.Y);
        return true;
    }

    /// <summary>图像边缘坐标 → 控件 DIP 坐标；视野无效时返回 false。</summary>
    public bool TryImageToWindow(double imageX, double imageY, out Point controlPoint)
    {
        if (!TryGetMapping(out var mapping))
        {
            controlPoint = default;
            return false;
        }

        controlPoint = mapping.EdgeToViewPoint(imageX, imageY);
        return true;
    }

    private bool TryGetMapping(out SceneViewMapping mapping)
        => SceneViewMapping.TryCreate(ImagePart, ActualWidth, ActualHeight, out mapping);

    // 交互编辑的几何是像素中心坐标（与 ROI、测量形状的存储约定一致）。
    internal bool TryWindowToPixelCenter(Point controlPoint, out ImagePoint point)
    {
        if (!TryGetMapping(out var mapping))
        {
            point = default;
            return false;
        }

        var center = mapping.ViewToPixelCenter(controlPoint);
        point = new ImagePoint(center.X, center.Y);
        return true;
    }

    /// <summary>开启单个交互编辑对象（ROI 或测量形状）。</summary>
    public void BeginEdit(EditorObject item)
    {
        ArgumentNullException.ThrowIfNull(item);
        Dispatcher.VerifyAccess();
        FinishInteraction();
        // 在进入编辑状态前验证注册，避免未注册的扩展图形使视图残留无效草稿。
        _ = GeometryTools.Get(item.Geometry);
        PresentDraft(item);
    }

    /// <summary>从外部表单同步更新当前活动草稿的同类型几何，换类型须重新调用 <see cref="BeginEdit"/>（不触发 <see cref="DraftChanged"/>）。</summary>
    public void UpdateDraft(EditorGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        Dispatcher.VerifyAccess();
        if (activeEditObject is null) return;
        // 表单同步不能绕过控制器切换形状。保留未注册工具的诊断，失败时不改变当前图元。
        if (geometry.GetType() != activeEditObject.Geometry.GetType())
        {
            _ = GeometryTools.Get(geometry);
            throw new InvalidOperationException("更新草稿时不能改变几何类型，请重新开始绘制。");
        }
        PresentDraft(activeEditObject with { Geometry = geometry });
    }

    /// <summary>读取当前活动编辑对象的几何。</summary>
    public EditorGeometry ReadDraft()
    {
        Dispatcher.VerifyAccess();
        return activeEditObject?.Geometry ?? throw new InvalidOperationException("没有活动的交互编辑草稿。");
    }

    /// <summary>结束并移除交互编辑对象。</summary>
    public void EndEdit()
    {
        Dispatcher.VerifyAccess();
        FinishInteraction();
        activeEditObject = null;
        editPresenter.Clear();
    }

    /// <summary>同步执行一次立即光栅化（不扩展保护边）。</summary>
    public void RenderNow()
    {
        if (disposed) return;
        pendingRedraw?.Abort();
        pendingRedraw = null;
        PerformRender(allowPanGuardMargin: false);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        SetPixelProbe(false);
        overlayLoader.Release();
        pendingRedraw?.Abort();
        pendingRedraw = null;
        rasterCache = null;
        editPresenter.Clear();
        rasterPresenter.Dispose();
    }

    private static void OnScenePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((ImageSceneView)d).ApplyScene((ImageScene?)e.NewValue);

    private static void OnImagePartPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (ImageSceneView)d;
        view.ApplyViewportTransform();
        if (!view.CanReuseRasterForCurrentViewport())
            view.QueueRender();
        view.ViewportChanged?.Invoke(view, EventArgs.Empty);
    }

    private static void OnThemeBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        // 主题画刷只用于矢量层（轮廓、ROI、测量形状）；光栅层只画数据色，换主题不必重新栅格化。
        ((ImageSceneView)d).SyncVectorLayerBrushes();
    }

    private static void OnThemeBackgroundBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((ImageSceneView)d).SyncBackground();

    private void SyncBackground()
    {
        var current = ReadLocalValue(BackgroundProperty);
        if (current != DependencyProperty.UnsetValue
            && !ReferenceEquals(current, LightCheckerboardBrush)
            && !ReferenceEquals(current, DarkCheckerboardBrush))
        {
            return;
        }

        var target = IsDarkTheme(UseDarkCheckerboard, GetValue(ThemeBackgroundBrushProperty) as Brush)
            ? DarkCheckerboardBrush
            : LightCheckerboardBrush;
        SetCurrentValue(BackgroundProperty, target);
    }

    private static bool IsDarkTheme(bool? explicitDark, Brush? themeBackground)
    {
        if (explicitDark.HasValue)
            return explicitDark.Value;

        if (themeBackground is SolidColorBrush solid)
        {
            var c = solid.Color;
            // 按感知亮度区分浅色/深色主题，不依赖任何第三方主题管理器。
            return (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) < 128.0;
        }

        return false;
    }

    private void ZoomAtCenter(int delta)
    {
        if (ActualWidth > 0 && ActualHeight > 0)
            ZoomAt(new Point(ActualWidth * 0.5, ActualHeight * 0.5), delta);
    }

    private static DrawingBrush CreateCheckerboardBrush(Color primary, Color secondary)
    {
        const double cell = 8.0;
        const double tile = cell * 2.0;

        var primaryBrush = new SolidColorBrush(primary);
        primaryBrush.Freeze();
        var secondaryBrush = new SolidColorBrush(secondary);
        secondaryBrush.Freeze();

        var fullRect = new RectangleGeometry(new Rect(0, 0, tile, tile));
        fullRect.Freeze();

        var altGeometry = new GeometryGroup();
        altGeometry.Children.Add(new RectangleGeometry(new Rect(0, 0, cell, cell)));
        altGeometry.Children.Add(new RectangleGeometry(new Rect(cell, cell, cell, cell)));
        altGeometry.Freeze();

        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(primaryBrush, null, fullRect));
        group.Children.Add(new GeometryDrawing(secondaryBrush, null, altGeometry));
        group.Freeze();

        var brush = new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, tile, tile),
            ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, tile, tile),
            ViewboxUnits = BrushMappingMode.Absolute,
        };
        brush.Freeze();
        return brush;
    }

    private static void OnCrosshairChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((ImageSceneView)d).SyncCrosshair();

    private void SyncCrosshair()
    {
        crosshairLayer.Show = ShowCenterCrosshair;
        crosshairLayer.Brush = CrosshairBrush;
    }

    private void SyncVectorLayerBrushes()
    {
        vectorLayer.DefaultContourBrush = ContourBrush;
        vectorLayer.RoiKeepBrush = RoiKeepBrush;
        vectorLayer.RoiRejectBrush = RoiRejectBrush;
        vectorLayer.MeasureShapeBrush = MeasureShapeBrush;
    }

    private void ApplyScene(ImageScene? scene)
    {
        pixelProbe?.Refresh();
        vectorLayer.Scene = scene;
        textLayer.Texts = CollectTexts(scene);
        if (scene is null)
        {
            rasterCache = null;
            rasterPresenter.Clear();
        }

        // 离屏期间只记下场景值，上屏时再装载。
        if (released) return;

        // 立即画出底图、轮廓与文字；光栅类叠加在后台装载后补画（D7）。
        overlayLoader.Load(scene, Dispatcher, QueueRender);
        QueueRender();
    }

    private void QueueRender()
    {
        if (disposed || released) return;
        pendingRedraw ??= Dispatcher.InvokeAsync(() =>
        {
            pendingRedraw = null;
            PerformRender(allowPanGuardMargin: true);
        }, DispatcherPriority.Render);
    }

    private bool CanReuseRasterForCurrentViewport()
    {
        if (disposed || released || pendingRedraw is not null || rasterCache is not { } cache)
            return false;

        var scene = Scene;
        var part = ImagePart;
        if (scene is null || !ReferenceEquals(scene, cache.Scene))
            return false;
        if (!ReferenceEquals(overlayLoader.Current, cache.Overlays) || editorRasterVersion != cache.EditorVersion)
            return false;
        if (part.IsEmpty || part.Width <= 0 || part.Height <= 0 || ActualWidth <= 0 || ActualHeight <= 0)
            return false;

        var bounds = ComputeContentBounds(scene);
        if (bounds != cache.ContentBounds)
            return false;

        var screenScale = (ActualWidth / part.Width) * VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (!IsSameScale(screenScale, cache.ScreenScale))
            return false;

        var clipped = Rect.Intersect(part, bounds);
        if (clipped.IsEmpty || clipped.Width <= 0 || clipped.Height <= 0)
            return cache.IsEmptyDraw;

        if (cache.IsEmptyDraw || cache.DrawnBounds.IsEmpty)
            return false;

        // 先与 contentBounds 求交再判包含：拖到图像边缘露出棋盘格背景时不会误判越界。
        const double eps = 1e-9;
        var drawn = cache.DrawnBounds;
        return clipped.Left >= drawn.Left - eps
            && clipped.Top >= drawn.Top - eps
            && clipped.Right <= drawn.Right + eps
            && clipped.Bottom <= drawn.Bottom + eps;
    }

    private static bool IsSameScale(double a, double b)
        => Math.Abs(a - b) <= Math.Max(1e-9, Math.Max(a, b) * ScaleMatchRelativeTolerance);

    private void PerformRender(bool allowPanGuardMargin)
    {
        if (disposed) return;
        if (allowPanGuardMargin && CanReuseRasterForCurrentViewport())
            return;

        var scene = Scene;
        var part = ImagePart;
        if (scene is null || part.IsEmpty || part.Width <= 0 || part.Height <= 0 || ActualWidth <= 0 || ActualHeight <= 0)
        {
            if (scene is null)
            {
                rasterCache = null;
                rasterPresenter.Clear();
            }
            return;
        }

        var bounds = ComputeContentBounds(scene);
        if (bounds.IsEmpty)
        {
            rasterCache = null;
            rasterPresenter.Clear();
            return;
        }

        var dpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var screenScale = (ActualWidth / part.Width) * dpiScale;
        var overlays = overlayLoader.Current;

        var renderPart = part;
        if (allowPanGuardMargin && ShouldExpandPanGuardMargin(scene, overlays, screenScale, bounds))
            renderPart = ExpandWithGuardMargin(part, bounds, screenScale, overlays, scene.FillRegions);

        // 处理域与结果区域是数据色（OverlayPalette），不取主题画刷：与烧入的效果图一致，也不随深浅主题翻转。
        var rendered = rasterPresenter.Render(scene.Image, bounds, renderPart, screenScale, overlays, scene.FillRegions, editorRaster);
        rasterRenderCount++;
        rasterCache = new RasterCacheState(
            scene,
            overlays,
            editorRasterVersion,
            screenScale,
            bounds,
            rendered ? rasterPresenter.DrawnBounds : Rect.Empty,
            IsEmptyDraw: !rendered);

        ApplyViewportTransform();
    }

    private bool ShouldExpandPanGuardMargin(
        ImageScene scene,
        SceneOverlayLoader.Overlays overlays,
        double screenScale,
        Rect bounds)
    {
        // 仅同场景、同叠加、非笔刷编辑且同比例平移越界时扩出保护边（D3）：
        // 新场景、滚轮缩放、后台叠加补画和笔刷涂抹不扩画，避免额外 2.25× 像素成本。
        return rasterCache is { } prev
            && ReferenceEquals(prev.Scene, scene)
            && ReferenceEquals(prev.Overlays, overlays)
            && prev.EditorVersion == editorRasterVersion
            && prev.ContentBounds == bounds
            && IsSameScale(prev.ScreenScale, screenScale);
    }

    private static Rect ExpandWithGuardMargin(
        Rect visible,
        Rect contentBounds,
        double screenScale,
        SceneOverlayLoader.Overlays overlays,
        bool fillRegions)
    {
        var clipped = Rect.Intersect(visible, contentBounds);
        if (clipped.IsEmpty || clipped.Width <= 0 || clipped.Height <= 0)
            return visible;

        var hasOutline = overlays.NeedsScreenOutline(fillRegions);
        var maxScale = hasOutline ? double.PositiveInfinity : 1.0;
        var effectiveScale = Math.Clamp(screenScale, 0.001, Math.Max(0.001, maxScale));

        // 按 MaxRasterSide 反算最大允许扩展量（预留 2px 整数取整余量），防止 4K 下硬截断降清晰度。
        var visAreaW = Math.Ceiling(clipped.Right) - Math.Floor(clipped.Left);
        var visAreaH = Math.Ceiling(clipped.Bottom) - Math.Floor(clipped.Top);
        var maxAllowedArea = (ViewportRasterizer.MaxRasterSide - 2) / effectiveScale;
        var maxMarginX = Math.Max(0.0, (maxAllowedArea - visAreaW) * 0.5);
        var maxMarginY = Math.Max(0.0, (maxAllowedArea - visAreaH) * 0.5);

        var marginX = Math.Min(visible.Width * PanGuardMarginRatio, maxMarginX);
        var marginY = Math.Min(visible.Height * PanGuardMarginRatio, maxMarginY);
        if (marginX <= 0 && marginY <= 0)
            return visible;

        var expanded = new Rect(
            clipped.Left - marginX,
            clipped.Top - marginY,
            clipped.Width + marginX * 2.0,
            clipped.Height + marginY * 2.0);
        expanded.Intersect(contentBounds);
        return expanded.IsEmpty ? visible : expanded;
    }

    private void ApplyViewportTransform()
    {
        var part = ImagePart;
        vectorLayer.ImagePart = part;
        textLayer.ImagePart = part;

        if (!TryGetMapping(out var mapping))
            return;

        // DrawingImage 的原点是 contentBounds 的左上角（边缘坐标）。
        var bounds = ComputeContentBounds(Scene);
        var mRaster = mapping.EdgeToView;
        if (!bounds.IsEmpty) mRaster.TranslatePrepend(bounds.Left, bounds.Top);
        rasterTransform.Matrix = mRaster;

        // 编辑对象按像素中心坐标摆放，与矢量层的 ROI、测量形状重合。
        editTransform.Matrix = mapping.PixelCenterToView;

        if (activeEditObject is not null)
            editPresenter.SetState(activeEditObject.Id, editable: true, Math.Max(0.01, mapping.ScaleX));
    }

    private void PresentDraft(EditorObject candidate)
    {
        // 适配器查找、创建和首次渲染全部成功后才能替换活动草稿。
        var part = ImagePart;
        var scale = !part.IsEmpty && part.Width > 0 && ActualWidth > 0 ? ActualWidth / part.Width : 1.0;
        // 单对象原地更新，复用保留式图元与手柄，避免拖动期间逐帧清空重建视觉树。
        editPresenter.UpdateSingle(candidate, canEdit: true, Math.Max(0.01, scale));
        activeEditObject = candidate;
    }

    private void OnViewSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;

        var part = ImagePart;
        if (!part.IsEmpty && part.Width > 0 && part.Height > 0 && e.PreviousSize.Width > 0 && e.PreviousSize.Height > 0)
        {
            // 保持原图像素纵横比：以当前视野中心为锚点，按新窗口宽高比调整视野。
            var newAspect = ActualWidth / ActualHeight;
            var cx = part.X + part.Width * 0.5;
            var cy = part.Y + part.Height * 0.5;
            var prevScale = e.PreviousSize.Height / part.Height;
            var newHeight = ActualHeight / prevScale;
            var newWidth = newHeight * newAspect;
            ImagePart = new Rect(cx - newWidth * 0.5, cy - newHeight * 0.5, newWidth, newHeight);
        }
        else if (Scene is not null)
        {
            FitToWindow();
        }
    }

    private void OnViewLoaded(object sender, RoutedEventArgs e)
    {
        if (!released || disposed) return;
        released = false;
        ApplyScene(Scene);
    }

    // 离屏即释放光栅位图（最大 4096² × 4 B）与行程索引；场景值保留，上屏时重新装载。
    private void OnViewUnloaded(object sender, RoutedEventArgs e)
    {
        FinishInteraction();
        if (disposed) return;
        released = true;
        overlayLoader.Release();
        pendingRedraw?.Abort();
        pendingRedraw = null;
        rasterCache = null;
        rasterPresenter.Clear();
    }

    private void OnEditObjectPressed(EditorObject item, string handle, MouseButtonEventArgs args)
    {
        if (activeEditObject is null || item.Id != activeEditObject.Id) return;
        if (!TryWindowToPixelCenter(args.GetPosition(this), out var start)) return;

        Focus();
        FinishInteraction();
        isDraggingEdit = true;
        dragHandle = ImageRegionEditor.ResolveHandle(handle, item.Geometry, Keyboard.Modifiers);
        dragStartImage = start;
        dragOriginalGeometry = item.Geometry;
        CaptureMouse();
        args.Handled = true;
    }

    private void OnMouseLeftDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || !BuiltInMouseInteractionEnabled) return;

        if (e.ClickCount == 2)
        {
            FitToWindow();
            e.Handled = true;
            return;
        }

        if (ImagePart.IsEmpty || ActualWidth <= 0 || ActualHeight <= 0) return;
        Focus();
        isPanning = true;
        panStartDip = e.GetPosition(this);
        panStartPart = ImagePart;
        CaptureMouse();
        e.Handled = true;
    }

    private void OnMouseMoved(object sender, MouseEventArgs e)
    {
        if (isDraggingEdit && e.LeftButton == MouseButtonState.Pressed && activeEditObject is not null && dragOriginalGeometry is not null)
        {
            if (!TryWindowToPixelCenter(e.GetPosition(this), out var current)) return;
            var adapter = GeometryTools.Get(dragOriginalGeometry);
            var updated = adapter.Drag(dragOriginalGeometry, dragHandle, dragStartImage, current);
            if (!Equals(updated, activeEditObject.Geometry))
            {
                PresentDraft(activeEditObject with { Geometry = updated });
                DraftChanged?.Invoke(updated);
            }
            return;
        }

        if (isPanning && e.LeftButton == MouseButtonState.Pressed && ActualWidth > 0 && ActualHeight > 0)
        {
            var current = e.GetPosition(this);
            var dxImg = (current.X - panStartDip.X) * panStartPart.Width / ActualWidth;
            var dyImg = (current.Y - panStartDip.Y) * panStartPart.Height / ActualHeight;
            ImagePart = new Rect(panStartPart.X - dxImg, panStartPart.Y - dyImg, panStartPart.Width, panStartPart.Height);
        }
    }

    private void OnMouseLeftUp(object sender, MouseButtonEventArgs e)
    {
        if (!isPanning && !isDraggingEdit) return;
        FinishInteraction();
        e.Handled = true;
    }

    private void OnMouseWheelZoom(object sender, MouseWheelEventArgs e)
    {
        if (!BuiltInMouseInteractionEnabled) return;
        if (ZoomAt(e.GetPosition(this), e.Delta))
            e.Handled = true;
    }

    /// <summary>以控件坐标 <paramref name="pointer"/> 为锚点按滚轮增量缩放视野；视野未就绪或超出缩放范围时返回 false。</summary>
    internal bool ZoomAt(Point pointer, int delta)
    {
        var part = ImagePart;
        if (part.IsEmpty || part.Width <= 0 || part.Height <= 0 || ActualWidth <= 0 || ActualHeight <= 0)
            return false;

        var factor = delta > 0 ? 1.0 / 1.15 : 1.15;
        var bounds = ComputeContentBounds(Scene);
        var maxSpan = bounds.IsEmpty ? 1e6 : Math.Max(bounds.Width, bounds.Height) * MaxZoomFactor;

        var newWidth = part.Width * factor;
        var newHeight = part.Height * factor;
        if (newWidth < MinZoomPartSize || newHeight < MinZoomPartSize || newWidth > maxSpan || newHeight > maxSpan)
            return false;

        var relX = pointer.X / ActualWidth;
        var relY = pointer.Y / ActualHeight;
        var anchorX = part.X + relX * part.Width;
        var anchorY = part.Y + relY * part.Height;

        ImagePart = new Rect(anchorX - relX * newWidth, anchorY - relY * newHeight, newWidth, newHeight);
        return true;
    }

    private void FinishInteraction()
    {
        isPanning = false;
        isDraggingEdit = false;
        dragOriginalGeometry = null;
        if (activeEditObject?.Geometry is PolygonGeometry { Vertices: PolygonGeometry.VertexOffset } polygon)
            PresentDraft(activeEditObject with { Geometry = polygon.Materialize() });
        if (IsMouseCaptured) ReleaseMouseCapture();
    }

    /// <summary>计算场景内容边界：有底图取整幅图像，无底图（独立区域浏览）取全部非空区域总外接矩形。</summary>
    public static Rect ComputeContentBounds(ImageScene? scene)
    {
        if (scene is null) return Rect.Empty;
        if (scene.Image is { Width: > 0, Height: > 0 } img)
            return new Rect(0, 0, img.Width, img.Height);

        var left = int.MaxValue;
        var top = int.MaxValue;
        var right = int.MinValue;
        var bottom = int.MinValue;
        for (var i = 0; i < scene.Regions.Count; i++)
        {
            var b = scene.Regions[i].Bounds;
            if (b.IsEmpty) continue;
            if (b.Left < left) left = b.Left;
            if (b.Top < top) top = b.Top;
            if (b.Right > right) right = b.Right;
            if (b.Bottom > bottom) bottom = b.Bottom;
        }

        if (right < left || bottom < top)
            return new Rect(0, 0, 1, 1);

        return new Rect(left, top, right - left + 1, bottom - top + 1);
    }

    /// <summary>按给定窗口宽高比计算保持原比例的适配视野。</summary>
    public static Rect ComputeFittedPart(Rect bounds, double windowAspect, double paddingRatio = 0.0)
    {
        if (!double.IsFinite(windowAspect) || windowAspect <= 0)
            windowAspect = 1.0;

        var width = Math.Max(1.0, bounds.Width);
        var height = Math.Max(1.0, bounds.Height);
        if (paddingRatio > 0)
        {
            var padding = Math.Max(2.0, Math.Max(width, height) * paddingRatio);
            width += padding * 2;
            height += padding * 2;
        }

        var cx = bounds.X + bounds.Width * 0.5;
        var cy = bounds.Y + bounds.Height * 0.5;
        if (width / height < windowAspect)
            width = height * windowAspect;
        else
            height = width / windowAspect;

        return new Rect(cx - width * 0.5, cy - height * 0.5, width, height);
    }

    private static IReadOnlyList<TextAnnotation> CollectTexts(ImageScene? scene)
        => scene is null ? [] : ImageAnnotationSet.CollectTexts(scene.Annotations);
}
