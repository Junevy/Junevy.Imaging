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
    public readonly record struct RegionLayer(IndexedImageRuns Runs, AnnotationColor Color, byte Opacity = 255, bool Solid = false);

    /// <summary>一次装载的结果，全部为不可变索引。</summary>
    public sealed record Overlays(
        IReadOnlyList<IndexedImageRuns> Domain,
        IReadOnlyList<RegionLayer> Regions,
        IReadOnlyList<SceneRasterPresenter.FilledLayer> Filled)
    {
        // 自定义轮廓已在图像空间生成，仅默认的屏幕定宽轮廓需要按设备分辨率放大。
        public bool NeedsScreenOutline(bool fillRegions)
        {
            if (Domain.Count > 0) return true;
            if (!fillRegions)
                for (var i = 0; i < Regions.Count; i++)
                    if (!Regions[i].Solid) return true;
            return false;
        }

        public static Overlays Empty { get; } = new([], [], []);
    }

    private static readonly Dictionary<IRegion, IndexedImageRuns[]> NoIndexes = new(ReferenceEqualityComparer.Instance);

    // 只保留本场景需要的轮廓。按游程索引和线宽复用，改色不重建边界。
    private sealed class Outlines : Dictionary<(IndexedImageRuns Source, int Width), IndexedImageRuns>;

    // 缓存当前场景的自动分色结果：索引序列一致且同为无约束（或同一不可变样式实例）时直接复用，免去重复构建邻接图。
    private sealed record ColorCache(List<IndexedImageRuns> Sources, OverlayStyles? Styles, bool Unconstrained, int[] Colors);

    private Outlines? outlines;
    private ColorCache? colorCache;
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
        var regions = scene?.Regions ?? [];
        var styles = scene?.Styles;
        var filled = scene is null ? [] : CollectFilled(scene);
        if ((domain is null || preparedDomain is not null) && regions.Count == 0 && filled.Count == 0)
        {
            if (preparedDomain is { } prepared) Current = new([prepared], [], []);
            regionIndexes = NoIndexes;
            outlines = null;
            colorCache = null;
            PendingTask = Task.CompletedTask;
            return;
        }

        var previous = regionIndexes;
        var previousOutlines = outlines;
        var previousColors = colorCache;
        var nextOutlines = styles?.HasRegionStyles == true ? new Outlines() : null;

        // 零风险快路径：所有待显示的处理域与区域均已命中上一场景缓存且无填充叠加（例如仅切换矢量叠加），
        // 直接在 UI 线程同步完成，免去后台线程切换与多余的第二次重绘。
        if (filled.Count == 0 && TryBuildCachedSync(domain, preparedDomain, regions, previous,
                styles, previousOutlines, nextOutlines, previousColors, out var cachedOverlays, out var cachedIndexes, out var cachedColors))
        {
            Current = cachedOverlays;
            regionIndexes = cachedIndexes;
            outlines = nextOutlines;
            colorCache = cachedColors;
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

            var loadedRegions = ColorObjects(objects, styles, previousOutlines, nextOutlines, previousColors, out var nextColors, token);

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
                outlines = nextOutlines;
                colorCache = nextColors;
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
        outlines = null;
        colorCache = null;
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
        IReadOnlyList<IRegion> regions,
        Dictionary<IRegion, IndexedImageRuns[]> previous,
        OverlayStyles? styles,
        Outlines? previousOutlines,
        Outlines? nextOutlines,
        ColorCache? previousColors,
        out Overlays overlays,
        out Dictionary<IRegion, IndexedImageRuns[]> indexes,
        out ColorCache? nextColors)
    {
        overlays = Overlays.Empty;
        indexes = NoIndexes;
        nextColors = null;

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
        for (var i = 0; i < regions.Count; i++)
        {
            var region = regions[i];
            if (region.IsDisposed || region.IsEmpty) continue;
            if (!previous.TryGetValue(region, out var cached)) return false;
            nextIndexes[region] = cached;
            objects.AddRange(cached);
        }

        // 任一新线宽未命中时把整个场景交给后台，避免 UI 线程计算膨胀。
        if (nextOutlines != null)
            for (var i = 0; i < objects.Count; i++)
                if (styles!.ForRegion(i) is { StrokeOpacity: > 0 } style &&
                    previousOutlines?.ContainsKey((objects[i], style.LineWidth)) != true)
                    return false;
        overlays = new Overlays(loadedDomain, ColorObjects(objects, styles, previousOutlines, nextOutlines, previousColors, out nextColors, default), []);
        indexes = nextIndexes.Count == 0 ? NoIndexes : nextIndexes;
        return true;
    }

    // 分色仅在索引序列一致且同为无约束（或同一不可变样式实例）时复用，换序、增删或固定色变化均重算。
    private static IReadOnlyList<RegionLayer> ColorObjects(List<IndexedImageRuns> objects, OverlayStyles? styles,
        Outlines? previousOutlines, Outlines? nextOutlines, ColorCache? previousColors, out ColorCache? nextColors, CancellationToken token)
    {
        var palette = OverlayPalette.RegionObjects;
        if (objects.Count == 0)
        {
            nextColors = null;
            return [];
        }

        bool unconstrained = IsUnconstrained(styles);
        int[] colors;
        if (previousColors is not null &&
            ((unconstrained && previousColors.Unconstrained) || ReferenceEquals(previousColors.Styles, styles)) &&
            System.Runtime.InteropServices.CollectionsMarshal.AsSpan(previousColors.Sources).SequenceEqual(
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(objects)))
        {
            colors = previousColors.Colors;
        }
        else
        {
            var runs = new ImageRuns[objects.Count];
            for (var i = 0; i < runs.Length; i++) runs[i] = objects[i].Runs;
            colors = styles?.AssignRegionColors(runs, token) ?? RegionObjectColoring.Assign(runs, palette.Count);
        }

        nextColors = new ColorCache(objects, styles, unconstrained, colors);
        if (nextOutlines is not null && styles is not null)
        {
            // 先全局分色，只有显式指定的通道覆盖数据色。自定义轮廓在后台生成，平移缩放复用索引。
            nextOutlines.EnsureCapacity(objects.Count);
            var styled = new List<RegionLayer>(2 * objects.Count);
            for (int i = 0; i < objects.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var style = styles.ResolveRegion(i, colors[i], false);
                if (style.Width == 0)
                {
                    styled.Add(new(objects[i], style.Stroke));
                    continue;
                }
                if (style.FillOpacity > 0)
                    styled.Add(new(objects[i], style.Fill, style.FillOpacity, true));
                if (style.StrokeOpacity > 0)
                {
                    var key = (objects[i], style.Width);
                    var outline = nextOutlines.GetValueOrDefault(key) ?? previousOutlines?.GetValueOrDefault(key)
                        ?? IndexedImageRuns.Create(RegionOutline.Outline(objects[i].Runs, style.Width, token));
                    nextOutlines[key] = outline;
                    styled.Add(new(outline, style.Stroke, style.StrokeOpacity, true));
                }
            }
            return styled;
        }
        var layers = new RegionLayer[objects.Count];
        for (var i = 0; i < layers.Length; i++)
            layers[i] = new RegionLayer(objects[i], palette[colors[i]]);
        return layers;
    }

    // 无逐对象覆盖且场景级样式既未全固定也不含调色板固定色时，自动分色与样式无关，可跨样式复用。
    private static bool IsUnconstrained(OverlayStyles? styles)
    {
        if (styles is null) return true;
        if (styles.RegionObjects is { Count: > 0 }) return false;
        if (styles.Region is not { } style) return true;
        bool fixedOnly = (style.StrokeOpacity == 0 || style.Stroke.HasValue) &&
            (style.FillOpacity == 0 || style.Fill.HasValue);
        if (fixedOnly) return false;
        var palette = OverlayPalette.RegionObjects;
        for (int k = 0; k < palette.Count; k++)
            if ((style.StrokeOpacity != 0 && style.Stroke == palette[k]) ||
                (style.FillOpacity != 0 && style.Fill == palette[k]))
                return false;
        return true;
    }
}
