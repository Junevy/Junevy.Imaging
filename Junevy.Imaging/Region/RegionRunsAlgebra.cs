using System.Buffers;

namespace Junevy.Imaging.Region;

/// <summary>
/// 纯托管、零外部依赖的区域行程基础运算：并集（本文件）、交集与差集（<c>RegionRunsAlgebra.SetOps.cs</c>）、
/// 平移与裁剪（<c>RegionRunsAlgebra.Geometry.cs</c>）、掩膜与行程互转（<c>RegionRunsAlgebra.Mask.cs</c>）。
/// <para>
/// 所有运算均直接在扫描线游程区间上完成，绝不分配整图二维掩膜；排序与合并使用 <see cref="ArrayPool{T}"/> 复用临时缓冲。
/// 与后端无关：HALCON、OpenCV 两个后端与一致性测试共用这里的实现（视觉双版本 P3 计划 D13）。
/// </para>
/// </summary>
public static partial class RegionRunsAlgebra
{
    private readonly record struct Run(int Row, int Start, int End);

    private readonly struct RunComparer : IComparer<Run>
    {
        public int Compare(Run x, Run y)
        {
            var rowCmp = x.Row.CompareTo(y.Row);
            if (rowCmp != 0)
            {
                return rowCmp;
            }

            var startCmp = x.Start.CompareTo(y.Start);
            return startCmp != 0 ? startCmp : x.End.CompareTo(y.End);
        }
    }

    /// <summary>
    /// 将一组行程规范化（按行升序、同行按列升序、合并重叠与首尾相邻区间）。
    /// 若输入已规范化则零分配直接返回原实例。
    /// </summary>
    public static ImageRuns Normalize(ImageRuns runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (runs.Count == 0)
        {
            return ImageRuns.Empty;
        }

        if (IsCanonical(runs))
        {
            return runs;
        }

        ReadOnlySpan<ImageRuns> single = [runs];
        return Union(single);
    }

    /// <summary>求两组行程的规范化并集。</summary>
    public static ImageRuns Union(ImageRuns first, ImageRuns second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        ReadOnlySpan<ImageRuns> pair = [first, second];
        return Union(pair);
    }

    /// <summary>求多组行程的规范化并集（O(N log N) 排序扫描，使用池化临时缓冲，无整图掩膜）。</summary>
    public static ImageRuns Union(ReadOnlySpan<ImageRuns> sources)
    {
        var totalCount = 0;
        var nonEmptyCount = 0;
        ImageRuns? singleNonEmpty = null;

        for (var i = 0; i < sources.Length; i++)
        {
            var source = sources[i] ?? throw new ArgumentNullException(nameof(sources), "行程集合中不能包含 null。");
            if (source.Count > 0)
            {
                totalCount = checked(totalCount + source.Count);
                nonEmptyCount++;
                singleNonEmpty = source;
            }
        }

        if (totalCount == 0)
        {
            return ImageRuns.Empty;
        }

        if (nonEmptyCount == 1 && IsCanonical(singleNonEmpty!))
        {
            return singleNonEmpty!;
        }

        var buffer = ArrayPool<Run>.Shared.Rent(totalCount);
        try
        {
            var offset = 0;
            for (var s = 0; s < sources.Length; s++)
            {
                var source = sources[s];
                var count = source.Count;
                if (count == 0)
                {
                    continue;
                }

                var r = source.Rows;
                var c1 = source.ColumnStarts;
                var c2 = source.ColumnEnds;
                for (var i = 0; i < count; i++)
                {
                    buffer[offset++] = new Run(r[i], c1[i], c2[i]);
                }
            }

            var span = buffer.AsSpan(0, totalCount);
            span.Sort(default(RunComparer));

            // 原地扫描合并同行内重叠或相邻（next.Start <= cur.End + 1）的区间。
            var write = 0;
            var cur = span[0];
            for (var i = 1; i < span.Length; i++)
            {
                var next = span[i];
                if (next.Row == cur.Row && (cur.End == int.MaxValue || next.Start <= cur.End + 1))
                {
                    if (next.End > cur.End)
                    {
                        cur = new Run(cur.Row, cur.Start, next.End);
                    }
                }
                else
                {
                    span[write++] = cur;
                    cur = next;
                }
            }

            span[write++] = cur;

            var outRows = new int[write];
            var outStarts = new int[write];
            var outEnds = new int[write];
            for (var i = 0; i < write; i++)
            {
                var item = span[i];
                outRows[i] = item.Row;
                outStarts[i] = item.Start;
                outEnds[i] = item.End;
            }

            return ImageRuns.FromOwnedArrays(outRows, outStarts, outEnds);
        }
        finally
        {
            ArrayPool<Run>.Shared.Return(buffer);
        }
    }

    /// <summary>计算行程的轴对齐外接矩形；空行程返回 <see cref="RegionBounds.Empty"/>。O(N) 零分配。</summary>
    public static RegionBounds ComputeBounds(ImageRuns runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        var count = runs.Count;
        if (count == 0)
        {
            return RegionBounds.Empty;
        }

        var r = runs.Rows;
        var c1 = runs.ColumnStarts;
        var c2 = runs.ColumnEnds;

        var minRow = r[0];
        var maxRow = r[0];
        var minCol = c1[0];
        var maxCol = c2[0];

        for (var i = 1; i < count; i++)
        {
            var row = r[i];
            if (row < minRow) minRow = row;
            if (row > maxRow) maxRow = row;

            var start = c1[i];
            if (start < minCol) minCol = start;

            var end = c2[i];
            if (end > maxCol) maxCol = end;
        }

        return RegionBounds.FromInclusive(minRow, minCol, maxRow, maxCol);
    }

    /// <summary>检查行程是否已严格规范化：按行升序，同行内严格递增且不重叠不相邻。</summary>
    internal static bool IsCanonical(ImageRuns runs)
    {
        var count = runs.Count;
        if (count <= 1)
        {
            return true;
        }

        var r = runs.Rows;
        var c1 = runs.ColumnStarts;
        var c2 = runs.ColumnEnds;

        for (var i = 1; i < count; i++)
        {
            var prevRow = r[i - 1];
            var curRow = r[i];
            if (curRow < prevRow)
            {
                return false;
            }

            if (curRow == prevRow)
            {
                var prevEnd = c2[i - 1];
                if (prevEnd == int.MaxValue || c1[i] <= prevEnd + 1)
                {
                    return false;
                }
            }
        }

        return true;
    }
}
