using System.Windows.Threading;
using Junevy.Imaging.Annotation;
using Junevy.Imaging.Region;
using Junevy.Imaging.Wpf.Scene;

namespace Junevy.Imaging.Wpf.Rendering;

/// <summary>
/// 图像窗口光栅类叠加的后台装载器：处理域、结果区域与填充类图形叠加都在后台读成行程索引（D7），
/// 完成后回到 UI 线程交给 <see cref="Current"/>。从 <c>ImageSceneView</c> 拆出，控件只负责显示与交互。
/// <para>
/// 结果区域逐对象读取（<see cref="RegionObjectColoring.ReadObjectsAsync"/>，对象数超过上限时按并集一项），
/// 场景里全部区域的对象一起相邻分色，颜色取 <see cref="OverlayPalette.RegionObjects"/>，与保存效果图一致。
/// </para>
/// <para>
/// 线程：<see cref="Load"/>、<see cref="Release"/> 与完成回调都在 UI 线程；后台只读不可变的 <see cref="IRegion"/>、
/// 托管行程与上一次的索引表（装载开始后不再改动的字典，只读共享）。新的装载或释放会取消旧的，
/// 回调在 UI 线程按令牌丢弃过期结果，所以旧场景的索引不会覆盖新场景。
/// </para>
/// <para>
/// 内存：索引只为当前场景保留。同一个 <see cref="IRegion"/> 实例在相邻两次装载中都出现时（切换叠加、重建场景），
/// 直接复用上次的索引，不再读一遍；<see cref="IRegion"/> 不可变，复用安全。离屏时 <see cref="Release"/> 全部释放。
/// </para>
/// </summary>
internal sealed class SceneOverlayLoader
{
    /// <summary>结果区域里的一个对象（超过逐对象上限时是整块区域）及其分到的数据色。</summary>
    public readonly record struct RegionLayer(IndexedImageRuns Runs, AnnotationColor Color);

    /// <summary>一次装载的结果，全部为不可变索引。</summary>
    public sealed record Overlays(
        IReadOnlyList<IndexedImageRuns> Domain,
        IReadOnlyList<RegionLayer> Regions,
        IReadOnlyList<SceneRasterPresenter.FilledLayer> Filled)
    {
        public static Overlays Empty { get; } = new([], [], []);
    }

    private static readonly Dictionary<IRegion, IndexedImageRuns[]> NoIndexes = new(ReferenceEqualityComparer.Instance);

    private CancellationTokenSource? loadCts;
    // 上一次装载读出的各区域逐对象索引（按实例），供下一次复用；只在 UI 线程替换，后台只读。
    private Dictionary<IRegion, IndexedImageRuns[]> regionIndexes = NoIndexes;

    public Overlays Current { get; private set; } = Overlays.Empty;

    /// <summary>最近一次装载的后台任务，供 STA 单元测试确定性等待。</summary>
    public Task PendingTask { get; private set; } = Task.CompletedTask;

    /// <summary>取消未完成的装载并开始装载 <paramref name="scene"/>；完成后在 UI 线程更新 <see cref="Current"/> 并调用 <paramref name="loaded"/>。</summary>
    public void Load(ImageScene? scene, Dispatcher dispatcher, Action loaded)
    {
        Cancel();
        Current = Overlays.Empty;

        // 直接以帧建场景的窗口同样遵守处理域。空域与无域不同，前者要压暗整幅底图。
        var domain = scene?.Domain ?? scene?.Image?.Domain;
        var preparedDomain = scene?.PreparedDomain;
        if (domain is { IsDisposed: false, IsEmpty: true }) preparedDomain = IndexedImageRuns.Empty;
        var regions = scene is { Regions.Count: > 0 } ? scene.Regions.ToArray() : [];
        var filled = scene is null ? [] : CollectFilled(scene);
        if ((domain is null || preparedDomain is not null) && regions.Length == 0 && filled.Count == 0)
        {
            if (preparedDomain is { } prepared) Current = new([prepared], [], []);
            regionIndexes = NoIndexes;
            PendingTask = Task.CompletedTask;
            return;
        }

        var previous = regionIndexes;

        // 零风险快路径：所有待显示的处理域与区域均已命中上一场景缓存且无填充叠加（例如仅切换矢量叠加），
        // 直接在 UI 线程同步完成，免去后台线程切换与多余的第二次重绘。
        if (filled.Count == 0 && TryBuildCachedSync(domain, preparedDomain, regions, previous, out var cachedOverlays, out var cachedIndexes))
        {
            Current = cachedOverlays;
            regionIndexes = cachedIndexes;
            PendingTask = Task.CompletedTask;
            return;
        }

        var cts = new CancellationTokenSource();
        loadCts = cts;
        var token = cts.Token;
        // 等待后台装载时先沿用同一域的索引，首次装载按空域显示，避免域外原图闪现。
        if (preparedDomain is not null)
            Current = new([preparedDomain], [], []);
        else if (domain is { IsDisposed: false })
            Current = new(previous.TryGetValue(domain, out var cached) ? cached : [IndexedImageRuns.Empty], [], []);

        PendingTask = Task.Run(async () =>
        {
            var indexes = new Dictionary<IRegion, IndexedImageRuns[]>(ReferenceEqualityComparer.Instance);
            IReadOnlyList<IndexedImageRuns> loadedDomain = preparedDomain is { } ready ? [ready] : domain is null
                ? []
                : await LoadIndexesAsync(domain, previous, indexes, token).ConfigureAwait(false);

            var objects = new List<IndexedImageRuns>();
            foreach (var region in regions)
            {
                token.ThrowIfCancellationRequested();
                objects.AddRange(await LoadIndexesAsync(region, previous, indexes, token).ConfigureAwait(false));
            }

            var loadedRegions = ColorObjects(objects);

            var loadedFilled = new List<SceneRasterPresenter.FilledLayer>(filled.Count);
            foreach (var item in filled)
            {
                token.ThrowIfCancellationRequested();
                loadedFilled.Add(new SceneRasterPresenter.FilledLayer(IndexedImageRuns.Create(item.Runs), item.Color, item.Opacity));
            }

            var result = new Overlays(loadedDomain, loadedRegions, loadedFilled);
            _ = dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
            {
                // 取消与回调都在 UI 线程：令牌未取消就说明这仍是当前场景的装载。
                if (token.IsCancellationRequested) return;
                Current = result;
                regionIndexes = indexes;
                loaded();
            });
        }, token);
    }

    /// <summary>取消未完成的装载并释放全部索引（离屏或场景清空时）。</summary>
    public void Release()
    {
        Cancel();
        Current = Overlays.Empty;
        regionIndexes = NoIndexes;
    }

    // 只取消不 Dispose：后台可能仍持有令牌（读取区域时登记取消回调），Dispose 后登记会抛异常；
    // 未用 CancelAfter 或链接令牌的 CancellationTokenSource 不持有需要释放的资源。
    private void Cancel()
    {
        Interlocked.Exchange(ref loadCts, null)?.Cancel();
    }

    private static List<FilledAnnotation> CollectFilled(ImageScene scene)
    {
        var result = new List<FilledAnnotation>();
        for (var i = 0; i < scene.Annotations.Count; i++)
        {
            var items = scene.Annotations[i].Items;
            for (var j = 0; j < items.Count; j++)
            {
                if (items[j] is FilledAnnotation { Runs.Count: > 0, Opacity: > 0 } filled)
                    result.Add(filled);
            }
        }

        return result;
    }

    private static async Task<IndexedImageRuns[]> LoadIndexesAsync(
        IRegion region,
        IReadOnlyDictionary<IRegion, IndexedImageRuns[]> previous,
        Dictionary<IRegion, IndexedImageRuns[]> indexes,
        CancellationToken token)
    {
        if (region.IsDisposed || region.IsEmpty) return [];
        if (indexes.TryGetValue(region, out var loaded) || previous.TryGetValue(region, out loaded))
        {
            indexes[region] = loaded;
            return loaded;
        }

        try
        {
            var objects = await RegionObjectColoring.ReadObjectsAsync(region, token).ConfigureAwait(false);
            loaded = new IndexedImageRuns[objects.Count];
            for (var i = 0; i < loaded.Length; i++)
                loaded[i] = IndexedImageRuns.Create(objects[i]);
            indexes[region] = loaded;
            return loaded;
        }
        catch (ObjectDisposedException)
        {
            // 区域在后台读取前或读取中随结果退休：跳过它，不报错（D7）。
            return [];
        }
    }

    private static bool TryBuildCachedSync(
        IRegion? domain,
        IndexedImageRuns? preparedDomain,
        IRegion[] regions,
        Dictionary<IRegion, IndexedImageRuns[]> previous,
        out Overlays overlays,
        out Dictionary<IRegion, IndexedImageRuns[]> indexes)
    {
        overlays = Overlays.Empty;
        indexes = NoIndexes;

        IReadOnlyList<IndexedImageRuns> loadedDomain;
        var nextIndexes = new Dictionary<IRegion, IndexedImageRuns[]>(ReferenceEqualityComparer.Instance);
        if (preparedDomain is { } ready)
        {
            loadedDomain = [ready];
        }
        else if (domain is null || domain.IsDisposed || domain.IsEmpty)
        {
            loadedDomain = [];
        }
        else if (previous.TryGetValue(domain, out var cachedDomain))
        {
            nextIndexes[domain] = cachedDomain;
            loadedDomain = cachedDomain;
        }
        else
        {
            return false;
        }

        var objects = new List<IndexedImageRuns>();
        for (var i = 0; i < regions.Length; i++)
        {
            var region = regions[i];
            if (region.IsDisposed || region.IsEmpty) continue;
            if (!previous.TryGetValue(region, out var cached)) return false;
            nextIndexes[region] = cached;
            objects.AddRange(cached);
        }

        overlays = new Overlays(loadedDomain, ColorObjects(objects), []);
        indexes = nextIndexes.Count == 0 ? NoIndexes : nextIndexes;
        return true;
    }

    // 分色每次装载重算（只是外接矩形预筛加行程比较），不随索引缓存：同一区域与不同的区域同屏时，相邻关系不同。
    private static RegionLayer[] ColorObjects(List<IndexedImageRuns> objects)
    {
        var palette = OverlayPalette.RegionObjects;
        var runs = new ImageRuns[objects.Count];
        for (var i = 0; i < runs.Length; i++)
            runs[i] = objects[i].Runs;

        var colors = RegionObjectColoring.Assign(runs, palette.Count);
        var layers = new RegionLayer[objects.Count];
        for (var i = 0; i < layers.Length; i++)
            layers[i] = new RegionLayer(objects[i], palette[colors[i]]);
        return layers;
    }
}
