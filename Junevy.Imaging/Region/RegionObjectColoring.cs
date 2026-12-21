namespace Junevy.Imaging.Region;

/// <summary>
/// 多对象区域的逐对象读取与相邻分色：相邻的对象取不同颜色，挨在一起的对象轮廓才分得清。
/// 图像窗口显示与保存效果图共用，两处颜色一致。
/// <para>
/// 为什么不用"四色"：四色定理只对平面地图成立（各块互不重叠、相邻指共享边界）。区域对象可以互相重叠，
/// 邻接图未必是平面图（5 个两两重叠的对象就是 K5，至少要 5 色），一般图求最少色数是 NP 难问题。
/// 这里用 Welsh–Powell 贪心：按邻居数从多到少，依次取邻居没用过的最小色号，用色不超过"最大邻居数 + 1"；
/// 互不重叠的斑点、字符这类平面情形实际很少超过 4 色。邻居多到调色板用尽时取邻居里用得最少的颜色，只有这时才会同色相邻。
/// </para>
/// <para>
/// 成本：逐对象读取 + 外接矩形预筛后的行程级邻接判断，都在后台线程。对象数超过 <see cref="MaxObjects"/> 时
/// 整块区域按并集读取、只用一种颜色，不为成千上万个小斑点逐个读取并两两判邻接。
/// </para>
/// </summary>
public static class RegionObjectColoring
{
    /// <summary>逐对象读取与分色的对象数上限；超过时整块区域按并集显示为一项。</summary>
    public const int MaxObjects = 2048;

    /// <summary>构建邻接图做精确避让的对象数上限；超过时改用按序号轮换的 O(N) 快速分色。</summary>
    public const int MaxNeighborGraphObjects = 256;

    /// <summary>
    /// 两个对象最近像素的切比雪夫距离不超过这个值就算硬邻接（中间最多隔 2 个背景像素）：
    /// 2 像素轮廓各向外伸出 1 像素，这个距离内两条轮廓会贴在一起，必须严格避让同色；
    /// 更远的对象则靠按序号轮换起始色号自然错开，既不扎堆同色也不挤爆 8 色调色板。
    /// </summary>
    public const int NeighborDistance = 3;

    private readonly record struct Box(int Top, int Bottom, int Left, int Right);

    /// <summary>
    /// 读出区域用于逐对象显示的规范化行程：对象数在 2..<see cref="MaxObjects"/> 时逐对象读取（跳过空对象），
    /// 单对象或超过上限时读取并集作为一项；空区域返回空列表。区域已释放时抛 <see cref="ObjectDisposedException"/>。
    /// </summary>
    public static async ValueTask<IReadOnlyList<ImageRuns>> ReadObjectsAsync(IRegion region, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(region);
        if (region.IsEmpty) return [];

        if (region.ObjectCount <= 1 || region.ObjectCount > MaxObjects)
        {
            var union = await region.ReadUnionRunsAsync(cancellationToken).ConfigureAwait(false);
            return union.Count == 0 ? [] : [union];
        }

        var result = new List<ImageRuns>(region.ObjectCount);
        for (var i = 0; i < region.ObjectCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (region.Objects[i].Area == 0) continue;
            var runs = await region.ReadRunsAsync(i, cancellationToken).ConfigureAwait(false);
            if (runs.Count > 0) result.Add(runs);
        }

        return result;
    }

    /// <summary>
    /// 为每个对象分配 [0, <paramref name="colorCount"/>) 内的色号，相邻对象（见 <see cref="NeighborDistance"/>）尽量不同色。
    /// <paramref name="objects"/> 须为规范化行程（<see cref="ReadObjectsAsync"/> 与 <see cref="IRegion"/> 读取的结果都是）。
    /// 结果只取决于对象及其次序，同一组对象每次分到的颜色相同。
    /// </summary>
    public static int[] Assign(IReadOnlyList<ImageRuns> objects, int colorCount)
        => AssignConstrained(objects, colorCount, default, default);

    internal readonly record struct ColorConstraint(uint FixedColors, bool FullySpecified);

    // 每个对象的可见固定色用位集表达，自动色仍按原邻接顺序选择。
    internal static int[] AssignConstrained(IReadOnlyList<ImageRuns> objects, int colorCount,
        ReadOnlySpan<ColorConstraint> pinned, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentOutOfRangeException.ThrowIfLessThan(colorCount, 1);

        var count = objects.Count;
        var colors = new int[count];
        if (count <= 1 || colorCount == 1) return colors;

        // 对象数超过邻接图上限时跳过 O(N²) 邻接判断，按序号轮换分色保持 O(N) 响应且视觉有区分度。
        if (count > MaxNeighborGraphObjects)
        {
            for (var i = 0; i < count; i++) colors[i] = i % colorCount;
            return colors;
        }

        // 若所有对象均已显式指定全部可见通道，无需构建邻接图直接返回占位色号。
        if (!pinned.IsEmpty)
        {
            bool anyAuto = false;
            for (var i = 0; i < count; i++)
                if (!pinned[i].FullySpecified) { anyAuto = true; break; }
            if (!anyAuto) return colors;
        }

        // 按外接框上边界排序做扫描线剪枝，仅对纵向距离 <= NeighborDistance 的对象对检测横框与行程邻接。
        var boxes = new Box[count];
        Span<(int Top, int Index)> byTop = stackalloc (int, int)[count];
        for (var i = 0; i < count; i++)
        {
            boxes[i] = BoxOf(objects[i]);
            byTop[i] = (boxes[i].Top, i);
        }
        byTop.Sort();

        var neighbors = new List<int>?[count];
        for (var pi = 0; pi < count; pi++)
        {
            token.ThrowIfCancellationRequested();
            var a = byTop[pi].Index;
            var boxA = boxes[a];
            if (boxA.Bottom < boxA.Top) continue;
            var maxTop = (long)boxA.Bottom + NeighborDistance;
            for (var pj = pi + 1; pj < count; pj++)
            {
                var b = byTop[pj].Index;
                var boxB = boxes[b];
                if (boxB.Top > maxTop) break;
                if (boxB.Bottom < boxB.Top) continue;
                if ((long)boxA.Left - NeighborDistance > boxB.Right || (long)boxB.Left - NeighborDistance > boxA.Right) continue;
                // 两个全固定色对象互不影响自动色选择与自动对象的度数，跳过其行程比较。
                if (!pinned.IsEmpty && pinned[a].FullySpecified && pinned[b].FullySpecified) continue;
                var near = objects[a].Count <= objects[b].Count
                    ? RunsNear(objects[a], objects[b], boxB)
                    : RunsNear(objects[b], objects[a], boxA);
                if (!near) continue;
                (neighbors[a] ??= []).Add(b);
                (neighbors[b] ??= []).Add(a);
            }
        }

        // Welsh–Powell：邻居多的先上色，它们最受约束；同样多时按原次序，保证结果稳定。
        var order = new int[count];
        for (var i = 0; i < count; i++) order[i] = i;
        Array.Sort(order, (a, b) =>
        {
            var byDegree = (neighbors[b]?.Count ?? 0).CompareTo(neighbors[a]?.Count ?? 0);
            return byDegree != 0 ? byDegree : a.CompareTo(b);
        });

        Array.Fill(colors, -1);
        var usage = new int[colorCount];
        foreach (var node in order)
        {
            // 没有可见的自动通道，保留占位色号供统一解析接口使用。
            if (!pinned.IsEmpty && pinned[node].FullySpecified)
            {
                colors[node] = 0;
                continue;
            }
            Array.Clear(usage);
            if (neighbors[node] is { } list)
            {
                foreach (var other in list)
                {
                    if (!pinned.IsEmpty)
                    {
                        for (uint bits = pinned[other].FixedColors; bits != 0; bits &= bits - 1)
                            usage[System.Numerics.BitOperations.TrailingZeroCount(bits)]++;
                        if (pinned[other].FullySpecified) continue;
                    }
                    if (colors[other] >= 0) usage[colors[other]]++;
                }
            }

            // 按对象序号轮换起点色号，再在邻接约束下取首个无冲突色：
            // 这样即使未进入 NeighborDistance 的不同连通域也会自然错开颜色，不再全部扎堆绿色。
            var start = node % colorCount;
            var pick = -1;
            for (var offset = 0; offset < colorCount; offset++)
            {
                var candidate = (start + offset) % colorCount;
                if (usage[candidate] == 0)
                {
                    pick = candidate;
                    break;
                }
            }

            if (pick < 0)
            {
                // 调色板用尽：从轮换起点起取邻居里用得最少的颜色。
                pick = start;
                for (var offset = 1; offset < colorCount; offset++)
                {
                    var candidate = (start + offset) % colorCount;
                    if (usage[candidate] < usage[pick]) pick = candidate;
                }
            }

            colors[node] = pick;
        }

        return colors;
    }

    private static Box BoxOf(ImageRuns runs)
    {
        if (runs.Count == 0) return new Box(0, -1, 0, -1);

        var starts = runs.ColumnStarts;
        var ends = runs.ColumnEnds;
        int left = int.MaxValue, right = int.MinValue;
        for (var i = 0; i < starts.Length; i++)
        {
            left = Math.Min(left, starts[i]);
            right = Math.Max(right, ends[i]);
        }

        return new Box(runs.Rows[0], runs.Rows[^1], left, right);
    }

    /// <summary>
    /// 行程级邻接判断：<paramref name="a"/> 的每一行（只看 <paramref name="bBox"/> 上下扩展后的行）与 <paramref name="b"/>
    /// 相距不超过 <see cref="NeighborDistance"/> 的各行比较，列区间各向外扩展同样距离后有交集即相邻。不展开像素。
    /// </summary>
    private static bool RunsNear(ImageRuns a, ImageRuns b, Box bBox)
    {
        var aRows = a.Rows;
        var aStarts = a.ColumnStarts;
        var aEnds = a.ColumnEnds;
        var bRows = b.Rows;
        var bStarts = b.ColumnStarts;
        var bEnds = b.ColumnEnds;

        // 域外游程允许覆盖整个 Int32 范围，扩展窗口、列距离和循环终值都用 64 位计算。
        var i = LowerBound(aRows, (long)bBox.Top - NeighborDistance);
        while (i < aRows.Length && aRows[i] <= (long)bBox.Bottom + NeighborDistance)
        {
            long row = aRows[i];
            var rowEnd = i;
            while (rowEnd < aRows.Length && aRows[rowEnd] == row) rowEnd++;

            for (var r = row - NeighborDistance; r <= row + NeighborDistance; r++)
            {
                var j = LowerBound(bRows, r);
                var p = i;
                while (p < rowEnd && j < bRows.Length && bRows[j] == r)
                {
                    if ((long)aEnds[p] + NeighborDistance < bStarts[j])
                        p++;
                    else if (bEnds[j] < (long)aStarts[p] - NeighborDistance)
                        j++;
                    else
                        return true;
                }
            }

            i = rowEnd;
        }

        return false;
    }

    private static int LowerBound(ReadOnlySpan<int> sorted, long value)
    {
        int lo = 0, hi = sorted.Length;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (sorted[mid] < value) lo = mid + 1;
            else hi = mid;
        }

        return lo;
    }
}
