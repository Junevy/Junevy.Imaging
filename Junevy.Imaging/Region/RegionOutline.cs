using System.Buffers;
using System.Runtime.InteropServices;

namespace Junevy.Imaging.Region;

/// <summary>
/// 框架层与后端无关的区域转图形叠加行程实现：基于 <see cref="IRegion.ReadUnionRunsAsync"/> 与扫描线游程运算，
/// 计算区域内边界（等价于 HALCON <c>boundary("inner")</c>）及按线宽的圆形膨胀（等价于 HALCON <c>dilation_circle(lineWidth / 2.0)</c>）。
/// <para>
/// 全程在排序游程区间上通过双指针区间差集与滑动窗口行扫完成，不分配整幅图像的二维像素掩膜；
/// 行切片与增长输出缓冲均从 <see cref="ArrayPool{T}"/> 租借，零 LOH 临时数组分配，仅在收尾时按实际输出段数精确分配一次结果数组。
/// </para>
/// </summary>
public static class RegionOutline
{
    private readonly record struct Interval(int Start, int End);
    private readonly record struct RowSlice(int Row, int StartIndex, int Count);
    private readonly record struct DiskRow(int DeltaRow, int DeltaColStart, int DeltaColEnd);

    // 缓存比较委托，避免泛型比较器在每个输出行上装箱并创建委托。
    private static readonly Comparison<Interval> CompareIntervals = static (x, y) =>
    {
        int order = x.Start.CompareTo(y.Start);
        return order != 0 ? order : x.End.CompareTo(y.End);
    };

    /// <summary>
    /// 基于 <see cref="ArrayPool{T}"/> 的可增长行程输出构造器：
    /// 避免在未知输出段数时按输入 <c>count</c> 预分配三个 LOH 大数组，只在 <see cref="ToImageRuns"/> 时按实际写入量精确分配一次。
    /// </summary>
    private struct PooledRunsBuilder : IDisposable
    {
        private int[]? rows;
        private int[]? starts;
        private int[]? ends;
        private int count;

        public PooledRunsBuilder(int initialCapacity)
        {
            var cap = Math.Clamp(initialCapacity, 64, 4096);
            rows = ArrayPool<int>.Shared.Rent(cap);
            starts = ArrayPool<int>.Shared.Rent(cap);
            ends = ArrayPool<int>.Shared.Rent(cap);
            count = 0;
        }

        public void Add(int row, int start, int end)
        {
            var currentRows = rows!;
            if (count == currentRows.Length)
            {
                Grow();
                currentRows = rows!;
            }

            currentRows[count] = row;
            starts![count] = start;
            ends![count] = end;
            count++;
        }

        public ImageRuns ToImageRuns()
        {
            if (count == 0)
            {
                return ImageRuns.Empty;
            }

            var outRows = new int[count];
            var outStarts = new int[count];
            var outEnds = new int[count];
            Array.Copy(rows!, outRows, count);
            Array.Copy(starts!, outStarts, count);
            Array.Copy(ends!, outEnds, count);
            return ImageRuns.FromOwnedArrays(outRows, outStarts, outEnds);
        }

        public void Dispose()
        {
            if (rows is not null)
            {
                ArrayPool<int>.Shared.Return(rows);
                rows = null;
            }

            if (starts is not null)
            {
                ArrayPool<int>.Shared.Return(starts);
                starts = null;
            }

            if (ends is not null)
            {
                ArrayPool<int>.Shared.Return(ends);
                ends = null;
            }
        }

        private void Grow()
        {
            var newCap = checked(rows!.Length * 2);
            var newRows = ArrayPool<int>.Shared.Rent(newCap);
            var newStarts = ArrayPool<int>.Shared.Rent(newCap);
            var newEnds = ArrayPool<int>.Shared.Rent(newCap);

            Array.Copy(rows, newRows, count);
            Array.Copy(starts!, newStarts, count);
            Array.Copy(ends!, newEnds, count);

            ArrayPool<int>.Shared.Return(rows);
            ArrayPool<int>.Shared.Return(starts!);
            ArrayPool<int>.Shared.Return(ends!);

            rows = newRows;
            starts = newStarts;
            ends = newEnds;
        }
    }

    /// <summary>读取区域合并行程（实心）；多个对象先合并，重叠处只画一次。</summary>
    public static ValueTask<ImageRuns> FillAsync(IRegion region, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(region);
        return region.ReadUnionRunsAsync(cancellationToken);
    }

    /// <summary>读取区域并计算内边界；<paramref name="lineWidth"/> 大于 1 时按圆形结构元膨胀。</summary>
    public static async ValueTask<ImageRuns> OutlineAsync(
        IRegion region,
        int lineWidth,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(region);
        ArgumentOutOfRangeException.ThrowIfLessThan(lineWidth, 1);

        var union = await region.ReadUnionRunsAsync(cancellationToken).ConfigureAwait(false);
        return Outline(union, lineWidth, cancellationToken);
    }

    /// <summary>对给定行程计算内边界，并在 <paramref name="lineWidth"/> 大于 1 时按圆形结构元膨胀。</summary>
    public static ImageRuns Outline(ImageRuns runs, int lineWidth) => Outline(runs, lineWidth, default);

    public static ImageRuns Outline(ImageRuns runs, int lineWidth, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentOutOfRangeException.ThrowIfLessThan(lineWidth, 1);

        if (runs.Count == 0)
        {
            return ImageRuns.Empty;
        }

        var canonical = RegionRunsAlgebra.Normalize(runs);
        var boundary = ComputeInnerBoundary(canonical, token);
        if (lineWidth == 1 || boundary.Count == 0)
        {
            return boundary;
        }

        return DilateCircle(boundary, lineWidth / 2.0, token);
    }

    // 1:1 默认显示按四邻域取边，再向右、向下各复制一次。两路有序游程线性归并，不补右下角。
    internal static ImageRuns ScreenOutline(ImageRuns runs, CancellationToken token)
    {
        var edge = ComputeInnerBoundary(RegionRunsAlgebra.Normalize(runs), token, inset: 0);
        if (edge.Count == 0) return edge;
        var rows = edge.Rows;
        var starts = edge.ColumnStarts;
        var ends = edge.ColumnEnds;
        var result = new PooledRunsBuilder(Math.Min(edge.Count, 4096));
        try
        {
            int row = 0, left = 0, right = 0;
            bool pending = false;
            for (int i = 0, j = 0; i < edge.Count || j < edge.Count;)
            {
                if (((i + j) & 1023) == 0) token.ThrowIfCancellationRequested();
                bool down = i == edge.Count || (j < edge.Count &&
                    (rows[i] > (long)rows[j] + 1 || (rows[i] == (long)rows[j] + 1 && starts[i] > starts[j])));
                int k = down ? j++ : i++;
                // 先用完整区域判断邻域，再裁剪加粗起点。负行、负列的边不能扩到图内；
                // 右、下只向正方向扩展，超出画幅的部分由烧入画布统一裁剪。
                if (rows[k] < 0 || ends[k] < 0 || (down && rows[k] == int.MaxValue)) continue;
                int start = Math.Max(0, starts[k]);
                int y = rows[k] + (down ? 1 : 0);
                int end = ends[k] + (!down && ends[k] < int.MaxValue ? 1 : 0);
                if (pending && (row != y || start > (long)right + 1))
                {
                    result.Add(row, left, right);
                    pending = false;
                }
                if (!pending) (row, left, right) = (y, start, end);
                else right = Math.Max(right, end);
                pending = true;
            }
            if (pending) result.Add(row, left, right);
            return result.ToImageRuns();
        }
        finally { result.Dispose(); }
    }

    /// <summary>
    /// 8-邻域内边界：像素 (r, c) 属于内部当且仅当其 8-邻域（上一行、本行、下一行的 c-1、c、c+1）均在区域内；
    /// 等价于 <c>Shrink1(Runs(r)) ∩ Shrink1(Runs(r-1)) ∩ Shrink1(Runs(r+1))</c>；
    /// 边界 = 区域 \ 内部。与 HALCON <c>boundary("inner")</c> 逐像素一致。
    /// 时间复杂度 O(N)，行切片与输出缓冲均池化租借（零 LOH 临时分配）。
    /// </summary>
    internal static ImageRuns ComputeInnerBoundary(ImageRuns canonical, CancellationToken token = default, int inset = 1)
    {
        var count = canonical.Count;
        if (count == 0)
        {
            return ImageRuns.Empty;
        }

        var rows = canonical.Rows;
        var starts = canonical.ColumnStarts;
        var ends = canonical.ColumnEnds;

        var rentedSlices = RentRowSlices(rows, out var sliceCount);
        var builder = new PooledRunsBuilder(Math.Min(count, 4096));
        try
        {
            var rowSlices = rentedSlices.AsSpan(0, sliceCount);
            var shrunk = new List<Interval>(16);
            var interAbove = new List<Interval>(16);
            var interior = new List<Interval>(16);

            for (var i = 0; i < sliceCount; i++)
            {
                token.ThrowIfCancellationRequested();
                var slice = rowSlices[i];
                var hasAbove = i > 0 && rowSlices[i - 1].Row == slice.Row - 1;
                var hasBelow = i + 1 < sliceCount && rowSlices[i + 1].Row == slice.Row + 1;

                if (!hasAbove || !hasBelow)
                {
                    var sliceEnd = slice.StartIndex + slice.Count;
                    for (var k = slice.StartIndex; k < sliceEnd; k++)
                    {
                        builder.Add(slice.Row, starts[k], ends[k]);
                    }

                    continue;
                }

                // 1. 本行水平方向左右各有邻居的像素：[c1 + 1, c2 - 1]
                shrunk.Clear();
                var curEnd = slice.StartIndex + slice.Count;
                for (var k = slice.StartIndex; k < curEnd; k++)
                {
                    var s = starts[k];
                    var e = ends[k];
                    if (e - s >= 2)
                    {
                        shrunk.Add(new Interval(s + 1, e - 1));
                    }
                }

                if (shrunk.Count == 0)
                {
                    for (var k = slice.StartIndex; k < curEnd; k++)
                    {
                        builder.Add(slice.Row, starts[k], ends[k]);
                    }

                    continue;
                }

                // 2. 与上一行的 Shrink1 求交（同时检验 (r-1, c-1)、(r-1, c)、(r-1, c+1)）
                var above = rowSlices[i - 1];
                IntersectWithShrunk(shrunk, starts.Slice(above.StartIndex, above.Count), ends.Slice(above.StartIndex, above.Count), interAbove, inset);
                if (interAbove.Count == 0)
                {
                    for (var k = slice.StartIndex; k < curEnd; k++)
                    {
                        builder.Add(slice.Row, starts[k], ends[k]);
                    }

                    continue;
                }

                // 3. 再与下一行的 Shrink1 求交（同时检验 (r+1, c-1)、(r+1, c)、(r+1, c+1)），得到本行 8-邻域内部像素
                var below = rowSlices[i + 1];
                IntersectWithShrunk(interAbove, starts.Slice(below.StartIndex, below.Count), ends.Slice(below.StartIndex, below.Count), interior, inset);

                // 4. 本行行程减去内部像素区间 = 本行内边界
                SubtractIntervals(
                    slice.Row,
                    starts.Slice(slice.StartIndex, slice.Count),
                    ends.Slice(slice.StartIndex, slice.Count),
                    interior,
                    ref builder);
            }

            return builder.ToImageRuns();
        }
        finally
        {
            builder.Dispose();
            ArrayPool<RowSlice>.Shared.Return(rentedSlices);
        }
    }

    /// <summary>
    /// 使用圆形结构元对规范化行程做膨胀（与 HALCON <c>dilation_circle(lineWidth / 2.0)</c> 逐像素一致）。
    /// 采用按输出行滑动窗口扫描，行切片与输出缓冲均池化租借，峰值辅助内存仅为单行区间缓冲，无需整图掩膜。
    /// </summary>
    internal static ImageRuns DilateCircle(ImageRuns canonical, double radius, CancellationToken token = default)
    {
        if (canonical.Count == 0)
        {
            return ImageRuns.Empty;
        }

        var disk = BuildDiskRows(radius);
        if (disk.Length == 1 && disk[0] == new DiskRow(0, 0, 0))
        {
            return canonical;
        }

        var minDr = disk[0].DeltaRow;
        var maxDr = disk[^1].DeltaRow;

        var rows = canonical.Rows;
        var starts = canonical.ColumnStarts;
        var ends = canonical.ColumnEnds;

        var rentedSlices = RentRowSlices(rows, out var sliceCount);
        var builder = new PooledRunsBuilder(Math.Min(canonical.Count, 4096));
        try
        {
            var rowSlices = rentedSlices.AsSpan(0, sliceCount);
            var scratch = new List<Interval>(64);

            var winStart = 0;
            var winEnd = 0;

            // 输出行 y 接收所有满足 y - inputRow ∈ [minDr, maxDr]（即 inputRow ∈ [y - maxDr, y - minDr]）的输入行。
            var y = rowSlices[0].Row + minDr;
            while (winStart < sliceCount)
            {
                token.ThrowIfCancellationRequested();
                while (winEnd < sliceCount && rowSlices[winEnd].Row <= y - minDr)
                {
                    winEnd++;
                }

                while (winStart < winEnd && rowSlices[winStart].Row < y - maxDr)
                {
                    winStart++;
                }

                if (winStart == winEnd)
                {
                    if (winEnd >= sliceCount)
                    {
                        break;
                    }

                    y = rowSlices[winEnd].Row + minDr;
                    continue;
                }

                scratch.Clear();
                for (var s = winStart; s < winEnd; s++)
                {
                    var slice = rowSlices[s];
                    var dr = y - slice.Row;
                    var diskRow = disk[dr - minDr];
                    var dStart = diskRow.DeltaColStart;
                    var dEnd = diskRow.DeltaColEnd;
                    var sliceEnd = slice.StartIndex + slice.Count;
                    for (var k = slice.StartIndex; k < sliceEnd; k++)
                    {
                        scratch.Add(new Interval(starts[k] + dStart, ends[k] + dEnd));
                    }
                }

                if (scratch.Count > 0)
                {
                    var span = CollectionsMarshal.AsSpan(scratch);
                    if (span.Length > 1) span.Sort(CompareIntervals);

                    var curStart = span[0].Start;
                    var curEnd = span[0].End;
                    for (var i = 1; i < span.Length; i++)
                    {
                        var next = span[i];
                        if (curEnd == int.MaxValue || next.Start <= curEnd + 1)
                        {
                            if (next.End > curEnd)
                            {
                                curEnd = next.End;
                            }
                        }
                        else
                        {
                            builder.Add(y, curStart, curEnd);
                            curStart = next.Start;
                            curEnd = next.End;
                        }
                    }

                    builder.Add(y, curStart, curEnd);
                }

                y++;
            }

            return builder.ToImageRuns();
        }
        finally
        {
            builder.Dispose();
            ArrayPool<RowSlice>.Shared.Return(rentedSlices);
        }
    }

    /// <summary>
    /// 构造与 HALCON <c>dilation_circle(radius)</c> 一致的离散圆形结构元（按行偏移升序）：
    /// <list type="bullet">
    /// <item>奇数线宽（<c>radius = k + 0.5</c>）：圆心在整像素 (0, 0)，半径 <c>k + 0.25</c>，对称分布于 <c>[-k, +k]</c>；</item>
    /// <item>偶数线宽（<c>radius = k</c>）：圆心在半像素 (-0.5, -0.5)，满足 <c>(dr + 0.5)^2 + (dc + 0.5)^2 &lt;= k^2</c>，分布于 <c>[-k, k - 1]</c>。</item>
    /// </list>
    /// </summary>
    private static DiskRow[] BuildDiskRows(double radius)
    {
        if (radius < 0.75)
        {
            return [new DiskRow(0, 0, 0)];
        }

        var diameter = (int)Math.Round(radius * 2.0, MidpointRounding.AwayFromZero);
        if (diameter <= 1)
        {
            return [new DiskRow(0, 0, 0)];
        }

        if ((diameter & 1) == 0)
        {
            var k = diameter / 2;
            var r2 = (double)k * k;
            var result = new DiskRow[diameter];
            for (var i = 0; i < diameter; i++)
            {
                var dr = -k + i;
                var dy = dr + 0.5;
                var rem = r2 - dy * dy;
                var maxAbsX = rem >= 0 ? Math.Sqrt(rem) : 0;
                var cStart = (int)Math.Ceiling(-maxAbsX - 0.5);
                var cEnd = (int)Math.Floor(maxAbsX - 0.5);
                result[i] = new DiskRow(dr, cStart, cEnd);
            }

            return result;
        }
        else
        {
            var k = diameter / 2;
            var effectiveR = k + 0.25;
            var r2 = effectiveR * effectiveR;
            var result = new DiskRow[diameter];
            for (var i = 0; i < diameter; i++)
            {
                var dr = -k + i;
                var rem = r2 - (double)dr * dr;
                var dx = rem >= 0 ? (int)Math.Floor(Math.Sqrt(rem)) : 0;
                result[i] = new DiskRow(dr, -dx, dx);
            }

            return result;
        }
    }

    private static RowSlice[] RentRowSlices(ReadOnlySpan<int> rows, out int sliceCount)
    {
        var rowCount = 1;
        var prev = rows[0];
        for (var i = 1; i < rows.Length; i++)
        {
            if (rows[i] != prev)
            {
                rowCount++;
                prev = rows[i];
            }
        }

        var slices = ArrayPool<RowSlice>.Shared.Rent(rowCount);
        var sliceIndex = 0;
        var start = 0;
        prev = rows[0];
        for (var i = 1; i < rows.Length; i++)
        {
            if (rows[i] != prev)
            {
                slices[sliceIndex++] = new RowSlice(prev, start, i - start);
                prev = rows[i];
                start = i;
            }
        }

        slices[sliceIndex] = new RowSlice(prev, start, rows.Length - start);
        sliceCount = rowCount;
        return slices;
    }

    private static void IntersectWithShrunk(
        List<Interval> a,
        ReadOnlySpan<int> bStarts,
        ReadOnlySpan<int> bEnds,
        List<Interval> output, int inset)
    {
        output.Clear();
        var i = 0;
        var j = 0;
        var aCount = a.Count;
        var bCount = bStarts.Length;

        while (i < aCount && j < bCount)
        {
            var bStart = bStarts[j] + inset;
            var bEnd = bEnds[j] - inset;
            if (bStart > bEnd)
            {
                j++;
                continue;
            }

            var aStart = a[i].Start;
            var aEnd = a[i].End;

            var lo = aStart > bStart ? aStart : bStart;
            var hi = aEnd < bEnd ? aEnd : bEnd;
            if (lo <= hi)
            {
                output.Add(new Interval(lo, hi));
            }

            if (aEnd < bEnd)
            {
                i++;
            }
            else
            {
                j++;
            }
        }
    }

    private static void SubtractIntervals(
        int row,
        ReadOnlySpan<int> aStarts,
        ReadOnlySpan<int> aEnds,
        List<Interval> sub,
        ref PooledRunsBuilder builder)
    {
        var j = 0;
        var subCount = sub.Count;

        for (var i = 0; i < aStarts.Length; i++)
        {
            var curStart = aStarts[i];
            var curEnd = aEnds[i];

            while (j < subCount && sub[j].End < curStart)
            {
                j++;
            }

            while (j < subCount && sub[j].Start <= curEnd)
            {
                var sStart = sub[j].Start;
                var sEnd = sub[j].End;

                if (sStart > curStart)
                {
                    builder.Add(row, curStart, sStart - 1);
                }

                if (sEnd >= curEnd)
                {
                    curStart = curEnd + 1;
                    break;
                }

                curStart = sEnd + 1;
                j++;
            }

            if (curStart <= curEnd)
            {
                builder.Add(row, curStart, curEnd);
            }
        }
    }
}
