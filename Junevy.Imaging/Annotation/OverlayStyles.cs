using System.Collections.Frozen;
using Junevy.Imaging.Editing;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Region;
using Junevy.Imaging.ROI;

namespace Junevy.Imaging.Annotation;

/// <summary>颜色留空时采用 ROI 角色色或区域相邻分色。透明度为 0 时关闭对应通道。</summary>
public sealed record OverlayStyle(AnnotationColor? Stroke = null, AnnotationColor? Fill = null,
    byte StrokeOpacity = 255, byte FillOpacity = 0, int LineWidth = 1)
{
    private readonly int lineWidth = ValidateWidth(LineWidth);
    public int LineWidth { get => lineWidth; init => lineWidth = ValidateWidth(value); }

    private static int ValidateWidth(int value) => value is >= 1 and <= ContourAnnotation.MaxLineWidth
        ? value : throw new ArgumentOutOfRangeException(nameof(LineWidth));

    public OverlayStyle Resolve(AnnotationColor automatic)
        => Stroke.HasValue && Fill.HasValue ? this : this with { Stroke = Stroke ?? automatic, Fill = Fill ?? automatic };
}

/// <summary>场景级样式及逐对象替换。区域索引按所有输入中非空对象的读取顺序从零编号。</summary>
public sealed record OverlayStyles
{
    public OverlayStyle? Roi { get; init; }
    public OverlayStyle? Region { get; init; }
    // 场景装载可在后台执行，复制宿主传来的可变映射，避免换色与绘制竞争。
    private readonly FrozenDictionary<Guid, OverlayStyle>? roiObjects;
    private readonly FrozenDictionary<int, OverlayStyle>? regionObjects;
    public IReadOnlyDictionary<Guid, OverlayStyle>? RoiObjects
    {
        get => roiObjects;
        init => roiObjects = value?.ToFrozenDictionary();
    }
    public IReadOnlyDictionary<int, OverlayStyle>? RegionObjects
    {
        get => regionObjects;
        init => regionObjects = value?.ToFrozenDictionary();
    }
    public bool HasRegionStyles => Region != null || RegionObjects is { Count: > 0 };

    /// <summary>按稳定 ID 捕获样式。几何与样式分别传递，拖动、求值无需重建调色板。</summary>
    public static OverlayStyles FromEditorObjects(IEnumerable<EditorObject> objects)
        => new() { RoiObjects = objects.Where(o => o.Geometry is RoiGeometry && o.Style != null)
            .ToFrozenDictionary(o => o.Id, o => o.Style!) };

    public OverlayStyle? ForRoi(Roi roi)
    {
        var style = RoiObjects?.GetValueOrDefault(roi.Id) ?? Roi;
        return style?.Resolve(roi.Purpose == RoiPurpose.Reject
            ? OverlayPalette.RoiReject : OverlayPalette.RoiKeep);
    }

    public OverlayStyle? ForRegion(int index) => RegionObjects?.GetValueOrDefault(index) ?? Region;

    // 两个可见通道均已显式指定（或透明度为 0）时，本对象无需自动色，邻居也不必避让其未使用的自动色。
    private static RegionObjectColoring.ColorConstraint BuildConstraint(OverlayStyle style, IReadOnlyList<AnnotationColor> palette)
    {
        bool fixedOnly = (style.StrokeOpacity == 0 || style.Stroke.HasValue) &&
            (style.FillOpacity == 0 || style.Fill.HasValue);
        uint mask = 0;
        for (int k = 0; k < palette.Count; k++)
            if ((style.StrokeOpacity != 0 && style.Stroke == palette[k]) ||
                (style.FillOpacity != 0 && style.Fill == palette[k]))
                mask |= 1u << k;
        return new(mask, fixedOnly);
    }

    /// <summary>按邻接关系为未指定颜色的通道选色，显式色始终优先。输入须按非空对象顺序排列。</summary>
    public int[] AssignRegionColors(IReadOnlyList<ImageRuns> objects, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(objects);
        token.ThrowIfCancellationRequested();
        if (objects.Count == 0) return [];
        var palette = OverlayPalette.RegionObjects;
        var defaultConstraint = Region is { } defaultStyle ? BuildConstraint(defaultStyle, palette) : default;

        // 无逐对象覆盖时按场景级约束早退：全固定色 O(N) 返回，无固定色约束走无约束路径。
        if (RegionObjects is not { Count: > 0 })
        {
            if (defaultConstraint.FullySpecified) return new int[objects.Count];
            if (defaultConstraint.FixedColors == 0 || objects.Count > RegionObjectColoring.MaxNeighborGraphObjects)
                return RegionObjectColoring.AssignConstrained(objects, palette.Count, default, token);
            Span<RegionObjectColoring.ColorConstraint> uniform = stackalloc RegionObjectColoring.ColorConstraint[objects.Count];
            uniform.Fill(defaultConstraint);
            return RegionObjectColoring.AssignConstrained(objects, palette.Count, uniform, token);
        }

        if (objects.Count > RegionObjectColoring.MaxNeighborGraphObjects)
            return RegionObjectColoring.AssignConstrained(objects, palette.Count, default, token);

        Span<RegionObjectColoring.ColorConstraint> pinned = stackalloc RegionObjectColoring.ColorConstraint[objects.Count];
        bool anyAutomatic = false;
        for (int i = 0; i < objects.Count; i++)
        {
            var constraint = RegionObjects.TryGetValue(i, out var objStyle)
                ? BuildConstraint(objStyle, palette)
                : defaultConstraint;
            pinned[i] = constraint;
            if (!constraint.FullySpecified) anyAutomatic = true;
        }
        // 所有对象的可见通道均已显式指定时跳过邻接图构造。
        if (!anyAutomatic) return new int[objects.Count];
        return RegionObjectColoring.AssignConstrained(objects, palette.Count, pinned, token);
    }

    /// <summary>统一解析区域通道。没有显式样式时保留屏幕定宽或整块填充语义。</summary>
    public (AnnotationColor Stroke, AnnotationColor Fill, byte StrokeOpacity, byte FillOpacity, int Width)
        ResolveRegion(int index, int automatic, bool fillRegions)
    {
        var color = OverlayPalette.RegionObjects[automatic];
        if (ForRegion(index) is { } style)
            return (style.Stroke ?? color, style.Fill ?? color, style.StrokeOpacity, style.FillOpacity, style.LineWidth);
        return (color, color, fillRegions ? (byte)0 : (byte)255, fillRegions ? (byte)255 : (byte)0, 0);
    }

    public void AppendRegions(IReadOnlyList<ImageRuns> objects, ICollection<ImageAnnotation> target,
        bool fillRegions = false, CancellationToken token = default)
    {
        var colors = AssignRegionColors(objects, token);
        for (var i = 0; i < objects.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var style = ResolveRegion(i, colors[i], fillRegions);
            if (style.FillOpacity > 0)
                target.Add(new FilledAnnotation(objects[i], style.Fill, style.FillOpacity));
            if (style.StrokeOpacity > 0)
                target.Add(new FilledAnnotation(style.Width == 0 ? RegionOutline.ScreenOutline(objects[i], token)
                    : RegionOutline.Outline(objects[i], style.Width, token), style.Stroke, style.StrokeOpacity));
        }
    }

    /// <summary>生成独立的标注快照，可直接传给 ImageAnnotationBurner.Burn。只借用输入区域。</summary>
    public async ValueTask<ImageAnnotationSet> BuildAnnotationsAsync(int width, int height, RoiSet? rois,
        IReadOnlyList<IRegion> regions, bool fillRois = false, bool fillRegions = false, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        token.ThrowIfCancellationRequested();
        var items = new List<ImageAnnotation>();
        var objects = new List<ImageRuns>();
        foreach (var region in regions.ToArray())
            objects.AddRange(await RegionObjectColoring.ReadObjectsAsync(region, token).ConfigureAwait(false));
        if (objects.Count > 0) AppendRegions(objects, items, fillRegions, token);
        foreach (var roi in rois ?? RoiSet.Empty)
        {
            token.ThrowIfCancellationRequested();
            if (!roi.Enabled) continue;
            var defaultColor = roi.Purpose == RoiPurpose.Reject ? OverlayPalette.RoiReject : OverlayPalette.RoiKeep;
            var style = ForRoi(roi) ?? new OverlayStyle(defaultColor, defaultColor, FillOpacity: fillRois ? (byte)0x48 : (byte)0);
            // 排除对象在叠加图中仍绘制自身，而非它相对于整图的补集。
            if (style.FillOpacity > 0)
            {
                var runs = RegionRunsAlgebra.Rasterize(roi.Geometry, width, height, token);
                items.Add(new FilledAnnotation(runs, style.Fill!.Value, style.FillOpacity));
            }
            if (style.StrokeOpacity > 0 && RoiAnnotationBuilder.SampleContour(roi.Geometry) is { } contour)
                items.Add(new ContourAnnotation(new ImageContourSet([contour], [0, 1]),
                    style.Stroke!.Value, style.LineWidth, style.StrokeOpacity));
        }
        return new ImageAnnotationSet(items);
    }
}
