using Junevy.Imaging.Backend;
using Junevy.Imaging.Mask;
using Junevy.Imaging.ROI;

namespace Junevy.Imaging.Region;

/// <summary>
/// 纯托管不可变区域实现：无需任何视觉后端（HALCON / OpenCV）即可直接构造单对象或多对象 <see cref="IRegion"/>，
/// 供 <c>ImageSceneView</c> 区域显示、处理域压暗以及纯托管区域算法消费。
/// </summary>
public sealed class ManagedRegion : IRegion
{
    private readonly ImageRuns[] objects;
    private readonly IReadOnlyList<RegionObjectSummary> summaries;
    private ImageRuns? unionCache;
    private volatile bool disposed;

    private ManagedRegion(ImageRuns[] normalizedObjects)
    {
        this.objects = normalizedObjects;
        var summaryArray = new RegionObjectSummary[normalizedObjects.Length];
        double totalArea = 0;
        double sumX = 0;
        double sumY = 0;
        var bounds = RegionBounds.Empty;

        for (var i = 0; i < normalizedObjects.Length; i++)
        {
            var runs = normalizedObjects[i];
            var summary = ComputeSummary(runs);
            summaryArray[i] = summary;
            if (summary.Area > 0)
            {
                totalArea += summary.Area;
                sumX += summary.CenterX * summary.Area;
                sumY += summary.CenterY * summary.Area;
                bounds = MergeBounds(bounds, RegionRunsAlgebra.ComputeBounds(runs));
            }
        }

        summaries = Array.AsReadOnly(summaryArray);
        Area = totalArea;
        CenterX = totalArea > 0 ? sumX / totalArea : 0;
        CenterY = totalArea > 0 ? sumY / totalArea : 0;
        Bounds = bounds;
        IsEmpty = totalArea == 0;
        if (normalizedObjects.Length == 1)
            unionCache = normalizedObjects[0];
        else if (normalizedObjects.Length == 0)
            unionCache = ImageRuns.Empty;
    }

    public int ObjectCount => objects.Length;
    public IReadOnlyList<RegionObjectSummary> Objects => summaries;
    public double Area { get; }
    public double CenterX { get; }
    public double CenterY { get; }
    public RegionBounds Bounds { get; }
    public bool IsEmpty { get; }
    public bool IsDisposed => disposed;

    /// <summary>创建一个空的单对象区域（满足处理域 <c>ObjectCount == 1</c> 约束）。</summary>
    public static ManagedRegion CreateEmpty() => new([ImageRuns.Empty]);

    /// <summary>从单份行程构造单对象区域（内部自动规范化）。</summary>
    public static ManagedRegion FromRuns(ImageRuns runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        return new([RegionRunsAlgebra.Normalize(runs)]);
    }

    /// <summary>从多份行程构造多对象区域（每份行程分别规范化）。</summary>
    public static ManagedRegion FromObjects(IReadOnlyList<ImageRuns> objectRuns)
    {
        ArgumentNullException.ThrowIfNull(objectRuns);
        var normalized = new ImageRuns[objectRuns.Count];
        for (var i = 0; i < objectRuns.Count; i++)
        {
            var item = objectRuns[i] ?? throw new ArgumentException($"第 {i} 个对象的行程为 null。", nameof(objectRuns));
            normalized[i] = RegionRunsAlgebra.Normalize(item);
        }

        return new(normalized);
    }

    /// <summary>按采用取并集、排除做差集的规则将 <see cref="RoiSet"/> 光栅化为单对象区域。</summary>
    public static ManagedRegion FromRoiSet(
        int width,
        int height,
        RoiSet rois,
        ImageRuns? domain = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentNullException.ThrowIfNull(rois);
        var runs = RegionRunsAlgebra.SearchArea(width, height, domain, rois, cancellationToken)
            ?? ImageRuns.Rectangle(0, 0, height - 1, width - 1);
        return FromRuns(runs);
    }

    /// <summary>将二值掩膜（非零即前景）转换为单对象区域。</summary>
    public static ManagedRegion FromMask(IImageMask mask, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mask);
        using var lease = mask.AcquireLease();
        return FromBinaryBuffer(lease.Memory.Span, mask.Width, mask.Height, mask.Stride, cancellationToken);
    }

    /// <summary>将逐字节二值缓冲（例如 <see cref="Editing.MaskBrushEditor.Memory"/>，非零即前景）转换为单对象区域。</summary>
    public static ManagedRegion FromBinaryBuffer(
        ReadOnlySpan<byte> pixels,
        int width,
        int height,
        int stride = -1,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var actualStride = stride < 0 ? width : stride;
        if (actualStride < width)
            throw new ArgumentOutOfRangeException(nameof(stride), "行步长不能小于图像宽度。");
        if (pixels.Length < checked((long)actualStride * (height - 1) + width))
            throw new ArgumentException("像素缓冲长度不足。", nameof(pixels));

        var builder = new RunsBuilder(height);
        try
        {
            for (var y = 0; y < height; y++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var row = pixels.Slice(y * actualStride, width);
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

            return new([builder.Build()]);
        }
        catch
        {
            builder.Release();
            throw;
        }
    }

    /// <summary>共享不可变行程但生成独立可释放的区域实例。</summary>
    public ManagedRegion Share()
    {
        ThrowIfDisposed();
        return new(objects);
    }

    public ValueTask<ImageRuns> ReadRunsAsync(int objectIndex, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if ((uint)objectIndex >= (uint)objects.Length)
            throw new ArgumentOutOfRangeException(nameof(objectIndex));
        return ValueTask.FromResult(objects[objectIndex]);
    }

    public ValueTask<ImageRuns> ReadUnionRunsAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        var cached = Volatile.Read(ref unionCache);
        if (cached is null)
        {
            cached = RegionRunsAlgebra.Union(objects);
            Volatile.Write(ref unionCache, cached);
        }

        return ValueTask.FromResult(cached);
    }

    public void Dispose() => disposed = true;

    private void ThrowIfDisposed()
    {
        if (disposed) throw new ObjectDisposedException(nameof(ManagedRegion));
    }

    private static RegionObjectSummary ComputeSummary(ImageRuns runs)
    {
        if (runs.Count == 0)
            return new RegionObjectSummary(0, 0, 0);

        var rows = runs.Rows;
        var starts = runs.ColumnStarts;
        var ends = runs.ColumnEnds;
        double area = 0;
        double sumX = 0;
        double sumY = 0;
        for (var i = 0; i < runs.Count; i++)
        {
            var len = (double)(ends[i] - starts[i] + 1);
            area += len;
            sumX += len * (starts[i] + ends[i]) * 0.5;
            sumY += len * rows[i];
        }

        return new RegionObjectSummary(area, sumX / area, sumY / area);
    }

    private static RegionBounds MergeBounds(RegionBounds a, RegionBounds b)
    {
        if (a.IsEmpty) return b;
        if (b.IsEmpty) return a;
        var left = Math.Min(a.Left, b.Left);
        var top = Math.Min(a.Top, b.Top);
        var right = Math.Max(a.Right, b.Right);
        var bottom = Math.Max(a.Bottom, b.Bottom);
        return new RegionBounds(left, top, right - left + 1, bottom - top + 1);
    }
}

/// <summary>
/// 纯托管默认域工厂：不依赖 HALCON / OpenCV 时可直接用于创建与共享单对象处理域。
/// </summary>
public sealed class ManagedImageDomainFactory : IImageDomainFactory
{
    public static ManagedImageDomainFactory Instance { get; } = new();

    public ValueTask<IRegion> CreateDomainAsync(ImageRuns runs, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IRegion region = runs is null || runs.Count == 0
            ? ManagedRegion.CreateEmpty()
            : ManagedRegion.FromRuns(runs);
        return ValueTask.FromResult(region);
    }

    public IRegion ShareDomain(IRegion domain)
    {
        ArgumentNullException.ThrowIfNull(domain);
        if (domain is ManagedRegion managed)
            return managed.Share();

        var union = domain.ReadUnionRunsAsync().AsTask().GetAwaiter().GetResult();
        return union.Count == 0 ? ManagedRegion.CreateEmpty() : ManagedRegion.FromRuns(union);
    }
}
