namespace Junevy.Imaging.Region;

/// <summary>
/// 不可变区域结果。不依赖具体视觉后端，也不保留输入像素。
/// <para>
/// 摘要属性（<see cref="ObjectCount"/>、<see cref="Objects"/>、<see cref="Area"/>、
/// <see cref="CenterX"/>、<see cref="CenterY"/>、<see cref="Bounds"/>、<see cref="IsEmpty"/>）在构造时一次算好，
/// 可在任意线程无锁读取，不触碰原生资源。
/// </para>
/// <para>
/// 像素行程经 <see cref="ReadRunsAsync"/> 与 <see cref="ReadUnionRunsAsync"/> 读取：
/// 返回的 <see cref="ImageRuns"/> 是纯托管不可变值，寿命与本区域完全解耦，区域可照常随运行结果退休；
/// 具体在哪个线程访问原生资源由后端实现决定，调用方无需关心线程约束。
/// 区域已释放（<see cref="IsDisposed"/> 为 true）时读取必须抛出 <see cref="ObjectDisposedException"/>。
/// </para>
/// </summary>
public interface IRegion : IDisposable
{
    int ObjectCount { get; }

    /// <summary>按区域元组顺序的逐对象摘要，Count 等于 <see cref="ObjectCount"/>；构造时一次算好，读取不触碰原生区域。</summary>
    IReadOnlyList<RegionObjectSummary> Objects { get; }

    /// <summary>多对象按各对象面积求和；重叠部分重复计数，不隐式执行 Union。</summary>
    double Area { get; }

    double CenterX { get; }

    double CenterY { get; }

    /// <summary>全部非空对象的总外接矩形；空区域返回 <see cref="RegionBounds.Empty"/>。构造时一次算好。</summary>
    RegionBounds Bounds { get; }

    bool IsEmpty { get; }

    bool IsDisposed { get; }

    /// <summary>
    /// 读取第 <paramref name="objectIndex"/>（从 0 开始）个区域对象的规范化行程（按行升序、同行内按列升序且互不重叠/相邻）。
    /// 区域已释放时抛 <see cref="ObjectDisposedException"/>；索引越界抛 <see cref="ArgumentOutOfRangeException"/>。
    /// </summary>
    ValueTask<ImageRuns> ReadRunsAsync(int objectIndex, CancellationToken cancellationToken = default);

    /// <summary>
    /// 读取全部区域对象合并（并集）后的规范化行程；空区域返回 <see cref="ImageRuns.Empty"/>。
    /// 区域已释放时抛 <see cref="ObjectDisposedException"/>。
    /// </summary>
    ValueTask<ImageRuns> ReadUnionRunsAsync(CancellationToken cancellationToken = default);
}
