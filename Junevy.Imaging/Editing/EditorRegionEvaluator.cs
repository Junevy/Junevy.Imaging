using Junevy.Imaging.Region;
using Junevy.Imaging.ROI;

namespace Junevy.Imaging.Editing;

/// <summary>笔刷掩膜与几何 ROI 组合求值时的合并方式。</summary>
public enum BrushCombineMode
{
    /// <summary>几何区域减去笔刷掩膜（常用于模板示教屏蔽干扰区域）。</summary>
    SubtractFromGeometry = 0,

    /// <summary>几何区域与笔刷掩膜取并集（常用于自由涂抹补全绘制区域）。</summary>
    UnionWithGeometry = 1,

    /// <summary>仅使用笔刷掩膜作为最终区域。</summary>
    BrushOnly = 2,
}

/// <summary>
/// 纯托管区域绘制求值器：将几何 ROI 集合（采用取并集、排除做差集）与二值笔刷掩膜合成为规范化
/// <see cref="ImageRuns"/> 或 <see cref="ManagedRegion"/>，可选按处理域裁剪。
/// </summary>
public static class EditorRegionEvaluator
{
    /// <summary>从编辑器对象集合提取启用的 ROI 几何并构造 <see cref="RoiSet"/>。</summary>
    public static RoiSet BuildRoiSet(
        IEnumerable<EditorObject> objects,
        Func<EditorObject, RoiPurpose>? purposeSelector = null)
    {
        ArgumentNullException.ThrowIfNull(objects);
        var list = new List<Roi>();
        foreach (var item in objects)
        {
            if (item.Geometry is not RoiGeometry roiGeometry) continue;
            var purpose = purposeSelector?.Invoke(item) ?? RoiPurpose.Adopt;
            list.Add(new Roi(item.Id, item.Name, roiGeometry, purpose, item.Enabled));
        }

        return list.Count == 0 ? RoiSet.Empty : new RoiSet(list);
    }

    /// <summary>将 ROI 集合与可选二值笔刷缓冲求值为规范化行程。</summary>
    public static ImageRuns EvaluateRuns(
        int width,
        int height,
        RoiSet? rois = null,
        ReadOnlySpan<byte> binaryBrushPixels = default,
        BrushCombineMode brushMode = BrushCombineMode.SubtractFromGeometry,
        ImageRuns? domain = null,
        bool emptyRoiMeansFullImage = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        cancellationToken.ThrowIfCancellationRequested();

        ImageRuns brushRuns = binaryBrushPixels.IsEmpty
            ? ImageRuns.Empty
            : ExtractBinaryRuns(binaryBrushPixels, width, height, cancellationToken);
        return Combine(width, height, rois, brushRuns, brushMode, domain, emptyRoiMeansFullImage, cancellationToken);
    }

    /// <summary>使用笔刷缓存游程求值，不读取未发生变化的掩膜像素。</summary>
    public static ImageRuns EvaluateBrush(MaskBrushEditor brush, RoiSet? rois, BrushCombineMode brushMode,
        ImageRuns? domain, bool emptyRoiMeansFullImage, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(brush);
        return Combine(brush.Width, brush.Height, rois, brush.GetRuns(cancellationToken), brushMode, domain,
            emptyRoiMeansFullImage, cancellationToken);
    }

    private static ImageRuns Combine(int width, int height, RoiSet? rois, ImageRuns brushRuns,
        BrushCombineMode brushMode, ImageRuns? domain, bool emptyRoiMeansFullImage, CancellationToken cancellationToken)
    {
        if (domain is not null && brushRuns.Count > 0)
            brushRuns = RegionRunsAlgebra.Intersect(brushRuns, domain);

        if (brushMode == BrushCombineMode.BrushOnly)
            return brushRuns;

        var roiSet = rois ?? RoiSet.Empty;
        ImageRuns baseRuns;
        if (roiSet.IsUnrestricted)
        {
            if (!emptyRoiMeansFullImage)
                baseRuns = ImageRuns.Empty;
            else
                baseRuns = domain is not null
                    ? RegionRunsAlgebra.ClipToImage(domain, width, height)
                    : ImageRuns.Rectangle(0, 0, height - 1, width - 1);
        }
        else
        {
            baseRuns = RegionRunsAlgebra.SearchArea(width, height, domain, roiSet, cancellationToken)
                ?? ImageRuns.Empty;
        }

        if (brushRuns.Count == 0)
            return baseRuns;

        return brushMode == BrushCombineMode.UnionWithGeometry
            ? RegionRunsAlgebra.Union(baseRuns, brushRuns)
            : RegionRunsAlgebra.Difference(baseRuns, brushRuns);
    }

    /// <summary>将 ROI 集合与可选二值笔刷缓冲求值为纯托管单对象 <see cref="ManagedRegion"/>。</summary>
    public static ManagedRegion EvaluateRegion(
        int width,
        int height,
        RoiSet? rois = null,
        ReadOnlySpan<byte> binaryBrushPixels = default,
        BrushCombineMode brushMode = BrushCombineMode.SubtractFromGeometry,
        ImageRuns? domain = null,
        bool emptyRoiMeansFullImage = true,
        CancellationToken cancellationToken = default)
    {
        var runs = EvaluateRuns(width, height, rois, binaryBrushPixels, brushMode, domain, emptyRoiMeansFullImage, cancellationToken);
        return runs.Count == 0 ? ManagedRegion.CreateEmpty() : ManagedRegion.FromRuns(runs);
    }

    private static ImageRuns ExtractBinaryRuns(ReadOnlySpan<byte> pixels, int width, int height, CancellationToken token)
    {
        if (pixels.Length < checked(width * height))
            throw new ArgumentException("二值笔刷缓冲长度不足。", nameof(pixels));

        var builder = new RunsBuilder(height);
        try
        {
            for (var y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                var row = pixels.Slice(y * width, width);
                var x = 0;
                while (x < width)
                {
                    while (x < width && row[x] == 0) x++;
                    if (x >= width) break;
                    var start = x;
                    while (x < width && row[x] != 0) x++;
                    builder.Add(y, start, x - 1);
                }
            }

            return builder.Build();
        }
        catch
        {
            builder.Release();
            throw;
        }
    }
}
