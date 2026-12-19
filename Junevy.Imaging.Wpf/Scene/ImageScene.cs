using Junevy.Imaging.Annotation;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Region;
using Junevy.Imaging.ROI;

namespace Junevy.Imaging.Wpf.Scene;

/// <summary>场景矢量覆盖项的主题画刷语义角色。</summary>
public enum SceneBrushRole
{
    DefaultContour,
    MeasureShape,
    RoiKeep,
    RoiReject,
}

/// <summary>带样式的矢量轮廓覆盖项（用于测量形状、卡尺预览等），不依赖工作流或节点契约。</summary>
public sealed record SceneContourOverlay(
    ImageContourSet Contours,
    double LineWidth = 2.0,
    SceneBrushRole BrushRole = SceneBrushRole.MeasureShape,
    AnnotationColor? ExplicitColor = null);

/// <summary>
/// 不可变的图像显示场景：供编辑器图像窗口与运行界面图像控件共用。
/// 场景只借用底图与区域，组装方须保证在显示期间它们不被释放（与现行显示借用规则一致；
/// 若区域在后台读取前或读取中退休，显示控件会跳过它而不报错）。
/// </summary>
public sealed record ImageScene
{
    /// <summary>指定样式时以样式的透明度为准，未指定的对象仍使用原有显示开关。</summary>
    public OverlayStyles? Styles { get; init; }

    /// <summary>提取本场景的 ROI 和区域标注快照用于离屏烧入，不包含其它图层或编辑手柄。</summary>
    public ValueTask<ImageAnnotationSet> BuildOverlayAnnotationsAsync(CancellationToken token = default)
    {
        var image = Image ?? throw new InvalidOperationException("无底图时请用 OverlayStyles 显式传入画幅尺寸。");
        return (Styles ?? new OverlayStyles()).BuildAnnotationsAsync(image.Width, image.Height,
            Rois, Regions, FillRois, FillRegions, token);
    }

    public static ImageScene Empty { get; } = new();

    /// <summary>底图（紧密排列的 Mono8 / Rgb24 / Bgr24）；独立浏览区域时可为 null。</summary>
    public IImageFrame? Image { get; init; }

    /// <summary>底图的处理域（省略时取帧自身的域，域外亮度降至三分之一，绘制 2px 轮廓，数据色 <see cref="OverlayPalette.Domain"/>）。</summary>
    public IRegion? Domain { get; init; }

    // 示教需要在允许落笔前取得处理域；复用该不可变索引，避免再次向后端读同一份行程。
    internal Rendering.IndexedImageRuns? PreparedDomain { get; init; }

    private readonly IReadOnlyList<IRegion> regions = [];

    /// <summary>
    /// 结果区域列表：逐对象绘制 2px 轮廓（<see cref="FillRegions"/> 为 true 时实心填充），全部对象一起相邻分色
    /// （<see cref="RegionObjectColoring"/>、<see cref="OverlayPalette.RegionObjects"/>）。
    /// </summary>
    public IReadOnlyList<IRegion> Regions
    {
        get => regions;
        init => regions = value.Count == 0 ? [] : Array.AsReadOnly(value.ToArray());
    }

    /// <summary>是否将 <see cref="Regions"/> 以实心方式绘制（独立浏览区域输出时为 true）。</summary>
    public bool FillRegions { get; init; }

    /// <summary>待叠加的轮廓集列表。</summary>
    public IReadOnlyList<ImageContourSet> Contours { get; init; } = [];

    /// <summary>待叠加的图形叠加列表（填充、轮廓、文字项）。</summary>
    public IReadOnlyList<ImageAnnotationSet> Annotations { get; init; } = [];

    /// <summary>当前节点的 ROI 集合（仅显示已启用的项）。</summary>
    public RoiSet? Rois { get; init; }

    /// <summary>是否将 <see cref="Rois"/> 的边框内部以半透明填充（用于“绘制区域”节点，视觉上区别于仅边框的普通 ROI）。</summary>
    public bool FillRois { get; init; }

    /// <summary>额外矢量轮廓覆盖（如测量形状底线、卡尺与方向箭头）。</summary>
    public IReadOnlyList<SceneContourOverlay> OverlayContours { get; init; } = [];
}
