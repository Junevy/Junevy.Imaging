using System.Runtime.CompilerServices;
using Junevy.Imaging.Region;

namespace Junevy.Imaging.Wpf.Rendering;

/// <summary>
/// 规范化 <see cref="ImageRuns"/> 的紧凑行偏移索引：为 <c>[MinRow..MaxRow]</c> 维护每行在行程数组里的切片边界
/// （3648 行仅占约 15 KB），支持屏幕栅格光栅化时 O(1) 行定位 + 单调双指针 / 二分查找，
/// 无需把区域展开为整幅图像分辨率的二维掩膜。
/// </summary>
internal sealed class IndexedImageRuns
{
    public static IndexedImageRuns Empty { get; } = new(ImageRuns.Empty, 0, -1, 0, -1, []);

    private readonly ImageRuns runs;
    private readonly int minRow;
    private readonly int maxRow;
    private readonly int minColumn;
    private readonly int maxColumn;
    // RowOffsets[r - minRow] .. RowOffsets[r - minRow + 1] 是第 r 行的行程区间。
    private readonly int[] rowOffsets;

    private IndexedImageRuns(ImageRuns runs, int minRow, int maxRow, int minColumn, int maxColumn, int[] rowOffsets)
    {
        this.runs = runs;
        this.minRow = minRow;
        this.maxRow = maxRow;
        this.minColumn = minColumn;
        this.maxColumn = maxColumn;
        this.rowOffsets = rowOffsets;
    }

    /// <summary>规范化后的行程（按行升序、同行按列升序且互不重叠/相邻）。</summary>
    public ImageRuns Runs => runs;

    public bool IsEmpty => runs.Count == 0;

    // 外接矩形（闭区间，原图坐标）：光栅化时只扫它覆盖的屏幕栅格，逐对象绘制时不必每个对象扫整个视口。
    public int MinRow => minRow;

    public int MaxRow => maxRow;

    public int MinColumn => minColumn;

    public int MaxColumn => maxColumn;

    public int RunCount => runs.Count;

    /// <summary>判断原图坐标 (<paramref name="row"/>, <paramref name="col"/>) 是否落在区域内：O(1) 行定位 + 二分查找。</summary>
    public bool Contains(int row, int col)
    {
        if (row < minRow || row > maxRow) return false;
        var rowIdx = row - minRow;
        var lo = rowOffsets[rowIdx];
        var hi = rowOffsets[rowIdx + 1] - 1;
        if (lo > hi) return false;

        var starts = runs.ColumnStarts;
        var ends = runs.ColumnEnds;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (col < starts[mid])
                hi = mid - 1;
            else if (col > ends[mid])
                lo = mid + 1;
            else
                return true;
        }

        return false;
    }

    /// <summary>从任意 <see cref="ImageRuns"/> 构造索引；内部先规范化以保证行升序与同行非重叠升序。</summary>
    public static IndexedImageRuns Create(ImageRuns source)
    {
        if (source is null || source.Count == 0)
            return Empty;

        // 已规范的输入 Normalize 原样返回，不分配。
        var canonical = RegionRunsAlgebra.Normalize(source);
        if (canonical.Count == 0)
            return Empty;

        var rows = canonical.Rows;
        var minRow = rows[0];
        var maxRow = rows[^1];
        var rowSpan = checked(maxRow - minRow + 1);
        var offsets = new int[rowSpan + 1];

        var cursor = 0;
        var count = rows.Length;
        for (var r = 0; r < rowSpan; r++)
        {
            offsets[r] = cursor;
            var targetRow = minRow + r;
            while (cursor < count && rows[cursor] == targetRow)
                cursor++;
        }

        offsets[rowSpan] = cursor;

        var starts = canonical.ColumnStarts;
        var ends = canonical.ColumnEnds;
        int minColumn = int.MaxValue, maxColumn = int.MinValue;
        for (var i = 0; i < count; i++)
        {
            minColumn = Math.Min(minColumn, starts[i]);
            maxColumn = Math.Max(maxColumn, ends[i]);
        }

        return new IndexedImageRuns(canonical, minRow, maxRow, minColumn, maxColumn, offsets);
    }

    /// <summary>按原图像素格与屏幕格是否相交填一行掩膜。只取对应源行段，逐源行裁剪到可见列区间后再投影，
    /// 包含边缘邻格的负坐标也按精确向下/向上取整。细条、孤立像素及斜线均不依赖采样中心命中。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void FillCoverageRow(ViewportRasterizer.RasterPlan plan, int firstX, int y, Span<byte> mask)
    {
        mask.Clear();
        if (IsEmpty || mask.IsEmpty) return;

        long firstRow = Math.Max(minRow, plan.Top + FloorDiv((long)y * plan.AreaHeight, plan.RasterHeight));
        long lastRow = Math.Min(maxRow, plan.Top + FloorDiv((long)(y + 1) * plan.AreaHeight - 1, plan.RasterHeight));
        if (firstRow > lastRow) return;

        int maskLen = mask.Length;
        int lastX = firstX + maskLen - 1;
        long areaWidth = plan.AreaWidth;
        long rasterWidth = plan.RasterWidth;
        long planLeft = plan.Left;

        // 反推可能投影进 [firstX, lastX] 的原图列区间 [minSrcCol, maxSrcCol]（闭区间）。
        // hi >= firstX ⇔ e >= planLeft + floor(firstX * areaWidth / rasterWidth)
        // lo <= lastX  ⇔ s <= planLeft + floor(((lastX + 1) * areaWidth - 1) / rasterWidth)
        long minSrcCol = planLeft + FloorDiv(firstX * areaWidth, rasterWidth);
        long maxSrcCol = planLeft + FloorDiv((lastX + 1) * areaWidth - 1, rasterWidth);
        if (maxSrcCol < minColumn || minSrcCol > maxColumn) return;

        var starts = runs.ColumnStarts;
        var ends = runs.ColumnEnds;
        var offsets = rowOffsets;
        // 64 位定点乘法逆元：对 d = areaWidth > 1，M = ceil(2^64 / d) = ulong.MaxValue / d + 1；
        // 当 0 <= n 且 n < ulong.MaxValue / d（常见图幅内恒满足，实际 n < 2^32、d < 2^20）时，
        // Math.BigMul((ulong)n, M) 高 64 位精确等于 floor(n / d)，零浮点、零除法、零校正分支。
        ulong d = (ulong)areaWidth;
        ulong recip = d > 1 ? ulong.MaxValue / d + 1 : 0;
        ulong fastLimit = d > 1 ? ulong.MaxValue / d : 0;

        int startRowIdx = (int)(firstRow - minRow);
        int endRowIdx = (int)(lastRow - minRow);

        for (int rowIdx = startRowIdx; rowIdx <= endRowIdx; rowIdx++)
        {
            int rowStart = offsets[rowIdx];
            int rowEnd = offsets[rowIdx + 1];
            if (rowStart == rowEnd) continue;
            if (ends[rowEnd - 1] < minSrcCol || starts[rowStart] > maxSrcCol) continue;

            // O(1) 边界快判：仅在左端确实有被裁掉的行程时二分跳到第一个 ends[i] >= minSrcCol。
            int i = rowStart;
            if (ends[i] < minSrcCol)
            {
                int loIdx = rowStart + 1;
                int hiIdx = rowEnd - 1;
                while (loIdx <= hiIdx)
                {
                    int mid = loIdx + ((hiIdx - loIdx) >> 1);
                    if (ends[mid] < minSrcCol)
                        loIdx = mid + 1;
                    else
                        hiIdx = mid - 1;
                }
                i = loIdx;
            }

            for (; i < rowEnd; i++)
            {
                int runStart = starts[i];
                if (runStart > maxSrcCol) break;

                // 利用 ceil(n/d) - 1 == floor((n - 1)/d)（含负数恒成立）统一两端投影。
                long numLo = (runStart - planLeft) * rasterWidth;
                long lo = FastFloorDiv(numLo, areaWidth, recip, fastLimit);

                long numHi = (ends[i] + 1L - planLeft) * rasterWidth - 1;
                long hi = FastFloorDiv(numHi, areaWidth, recip, fastLimit);

                int left = lo < firstX ? firstX : (int)lo;
                int right = hi > lastX ? lastX : (int)hi;
                if (left > right) continue;

                int count = right - left + 1;
                if (count == maskLen)
                {
                    mask.Fill(1);
                    return;
                }

                int offset = left - firstX;
                if (count <= 4)
                {
                    for (int c = 0; c < count; c++)
                        mask[offset + c] = 1;
                }
                else
                {
                    mask.Slice(offset, count).Fill(1);
                }
            }
        }
    }

    /// <summary>非负安全区间用单条 64 位无符号高半乘（<see cref="Math.BigMul(ulong, ulong, out ulong)"/>）精确求商，负值或超界回退整数向下取整。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long FastFloorDiv(long numerator, long denominator, ulong recip, ulong fastLimit)
    {
        if ((ulong)numerator < fastLimit)
            return (long)Math.BigMul((ulong)numerator, recip, out _);
        return denominator == 1 ? numerator : FloorDiv(numerator, denominator);
    }

    /// <summary>有符号整数精确向下取整除法（要求 <paramref name="denominator"/> 为正）。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long FloorDiv(long numerator, long denominator)
    {
        var q = numerator / denominator;
        var r = numerator % denominator;
        if (r != 0 && numerator < 0) q--;
        return q;
    }

    /// <summary>
    /// 在屏幕栅格单行上判断每个采样列 <paramref name="sourceColumns"/> 是否落在区域内，写入 <paramref name="dest"/>（0 或 1）。
    /// 利用 <paramref name="sourceColumns"/> 单调不减的特性，在稀疏/密集行程下分别采用线性推进或单调二分，无堆分配。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void FillRowMask(int sourceRow, ReadOnlySpan<int> sourceColumns, Span<byte> dest)
    {
        if (sourceRow < minRow || sourceRow > maxRow)
        {
            dest.Clear();
            return;
        }

        var rowIdx = sourceRow - minRow;
        var runStart = rowOffsets[rowIdx];
        var runEnd = rowOffsets[rowIdx + 1];
        if (runStart == runEnd)
        {
            dest.Clear();
            return;
        }

        var starts = runs.ColumnStarts;
        var ends = runs.ColumnEnds;
        var runCount = runEnd - runStart;
        var width = sourceColumns.Length;

        // 行程数明显多于屏幕宽度（例如 5472 宽图像上有数千段细条纹缩放到 800px 视口）时用单调二分：
        // 每列 O(log(runsInRow)) 且不断收窄下界，避免线性扫过大量落空的中间行程。
        if (runCount > width * 2)
        {
            var lo = runStart;
            for (var x = 0; x < width; x++)
            {
                var col = sourceColumns[x];
                var hi = runEnd - 1;
                while (lo <= hi)
                {
                    var mid = lo + ((hi - lo) >> 1);
                    if (ends[mid] < col)
                        lo = mid + 1;
                    else
                        hi = mid - 1;
                }

                dest[x] = (lo < runEnd && starts[lo] <= col && col <= ends[lo]) ? (byte)1 : (byte)0;
            }

            return;
        }

        // 常规情况：单调双指针推进，O(width + runsInRow)。
        var cursor = runStart;
        for (var x = 0; x < width; x++)
        {
            var col = sourceColumns[x];
            while (cursor < runEnd && ends[cursor] < col)
                cursor++;
            dest[x] = (cursor < runEnd && starts[cursor] <= col) ? (byte)1 : (byte)0;
        }
    }
}
