using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Junevy.Imaging.Region;

namespace Junevy.Imaging.RegionAlgorithms;

public static partial class RegionAlgorithms
{
    /// <summary>
    /// 矩形核纯行程膨胀（可分离：水平展开合并 + 垂直 van Herk 滑窗并集），复杂度 O(R_in + R_out)，不分配二维掩膜。
    /// 锚点约定与 OpenCV 一致：<c>dst(x,y) = max_{0&lt;=kx&lt;w, 0&lt;=ky&lt;h} src(x + kx - anchorX, y + ky - anchorY)</c>。
    /// </summary>
    public static ImageRuns DilateRectangle(
        ImageRuns runs,
        int width,
        int height,
        int anchorX,
        int anchorY,
        CancellationToken cancellationToken = default)
    {
        ValidateRectangleKernel(runs, width, height, anchorX, anchorY);
        cancellationToken.ThrowIfCancellationRequested();
        if (runs.Count == 0) return ImageRuns.Empty;
        runs = RegionRunsAlgebra.Normalize(runs);
        if (width == 1 && height == 1) return runs;

        var horizontal = width == 1
            ? runs
            : DilateHorizontal(runs, width - 1 - anchorX, anchorX, cancellationToken);
        return height == 1
            ? horizontal
            : MorphVertical(horizontal, height, anchorY, isErosion: false, cancellationToken);
    }

    /// <summary>
    /// 矩形核纯行程腐蚀（可分离：水平收缩 + 垂直 van Herk 滑窗交集），复杂度 O(R_in + R_out)，不分配二维掩膜。
    /// </summary>
    public static ImageRuns ErodeRectangle(
        ImageRuns runs,
        int width,
        int height,
        int anchorX,
        int anchorY,
        CancellationToken cancellationToken = default)
    {
        ValidateRectangleKernel(runs, width, height, anchorX, anchorY);
        cancellationToken.ThrowIfCancellationRequested();
        if (runs.Count == 0) return ImageRuns.Empty;
        runs = RegionRunsAlgebra.Normalize(runs);
        if (width == 1 && height == 1) return runs;

        var horizontal = width == 1
            ? runs
            : ErodeHorizontal(runs, anchorX, width - 1 - anchorX, cancellationToken);
        if (horizontal.Count == 0) return ImageRuns.Empty;
        return height == 1
            ? horizontal
            : MorphVertical(horizontal, height, anchorY, isErosion: true, cancellationToken);
    }

    /// <summary>
    /// 圆形核膨胀（精确二维平方欧氏距离变换，O(A_bbox) 与半径无关）。
    /// <paramref name="diameter"/> 为离散圆直径（1..1023；直径 3 对应 HALCON 的 3×3 十字核），
    /// <paramref name="anchor"/> 为 (diameter - 1) / 2。
    /// </summary>
    public static ImageRuns DilateCircle(
        ImageRuns runs,
        int diameter,
        int anchor,
        int maxDegreeOfParallelism = 1,
        CancellationToken cancellationToken = default)
    {
        ValidateCircleKernel(runs, diameter, anchor);
        cancellationToken.ThrowIfCancellationRequested();
        if (runs.Count == 0) return ImageRuns.Empty;
        runs = RegionRunsAlgebra.Normalize(runs);
        if (diameter == 1) return runs;
        if (diameter == 2) return DilateRectangle(runs, 2, 2, anchor, anchor, cancellationToken);

        var bounds = RegionRunsAlgebra.ComputeBounds(runs);
        int padMin = diameter - 1 - anchor;
        int padMax = anchor;
        int top = checked(bounds.Top - padMin);
        int left = checked(bounds.Left - padMin);
        int rows = checked(bounds.Height + diameter - 1);
        int cols = checked(bounds.Width + diameter - 1);
        int length = checked(rows * cols);

        var mask = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            mask.AsSpan(0, length).Clear();
            RegionRunsAlgebra.ToMask(runs, mask.AsSpan(0, length), cols, rows, cols, top, left, 1);
            return CircleEdtToRuns(mask, rows, cols, top, left, diameter, anchor, isErosion: false, maxDegreeOfParallelism, cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(mask);
        }
    }

    /// <summary>
    /// 圆形核腐蚀（精确二维平方欧氏距离变换，O(A_bbox) 与半径无关；无需对边界框扩边，尺寸不足时 O(1) 早退）。
    /// </summary>
    public static ImageRuns ErodeCircle(
        ImageRuns runs,
        int diameter,
        int anchor,
        int maxDegreeOfParallelism = 1,
        CancellationToken cancellationToken = default)
    {
        ValidateCircleKernel(runs, diameter, anchor);
        cancellationToken.ThrowIfCancellationRequested();
        if (runs.Count == 0) return ImageRuns.Empty;
        runs = RegionRunsAlgebra.Normalize(runs);
        if (diameter == 1) return runs;
        if (diameter == 2) return ErodeRectangle(runs, 2, 2, anchor, anchor, cancellationToken);

        var bounds = RegionRunsAlgebra.ComputeBounds(runs);
        if (bounds.Width < diameter || bounds.Height < diameter) return ImageRuns.Empty;

        int rows = bounds.Height, cols = bounds.Width;
        int length = checked(rows * cols);
        var mask = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            mask.AsSpan(0, length).Clear();
            RegionRunsAlgebra.ToMask(runs, mask.AsSpan(0, length), cols, rows, cols, bounds.Top, bounds.Left, 1);
            return CircleEdtToRuns(mask, rows, cols, bounds.Top, bounds.Left, diameter, anchor, isErosion: true, maxDegreeOfParallelism, cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(mask);
        }
    }

    /// <summary>
    /// 圆形核开运算（先腐蚀再膨胀，两步复用无扩边池化掩膜，O(A_bbox) 与半径无关）。
    /// </summary>
    public static ImageRuns OpenCircle(
        ImageRuns runs,
        int diameter,
        int erosionAnchor,
        int dilationAnchor,
        int maxDegreeOfParallelism = 1,
        CancellationToken cancellationToken = default)
    {
        ValidateCircleKernel(runs, diameter, erosionAnchor);
        ValidateCircleKernel(runs, diameter, dilationAnchor);
        cancellationToken.ThrowIfCancellationRequested();
        if (runs.Count == 0) return ImageRuns.Empty;
        runs = RegionRunsAlgebra.Normalize(runs);
        if (diameter == 1) return runs;
        if (diameter == 2)
        {
            var eroded = ErodeRectangle(runs, 2, 2, erosionAnchor, erosionAnchor, cancellationToken);
            return DilateRectangle(eroded, 2, 2, dilationAnchor, dilationAnchor, cancellationToken);
        }

        var bounds = RegionRunsAlgebra.ComputeBounds(runs);
        if (bounds.Width < diameter || bounds.Height < diameter) return ImageRuns.Empty;

        int rows = bounds.Height, cols = bounds.Width;
        int length = checked(rows * cols);
        var mask = ArrayPool<byte>.Shared.Rent(length);
        var intermediate = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            mask.AsSpan(0, length).Clear();
            RegionRunsAlgebra.ToMask(runs, mask.AsSpan(0, length), cols, rows, cols, bounds.Top, bounds.Left, 1);
            if (!CircleEdtToMask(mask, intermediate, rows, cols, diameter, erosionAnchor, isErosion: true, maxDegreeOfParallelism, cancellationToken))
                return ImageRuns.Empty;
            return CircleEdtToRuns(intermediate, rows, cols, bounds.Top, bounds.Left, diameter, dilationAnchor, isErosion: false, maxDegreeOfParallelism, cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(mask);
            ArrayPool<byte>.Shared.Return(intermediate);
        }
    }

    /// <summary>
    /// 圆形核闭运算（先膨胀再腐蚀，两步复用最小扩边池化掩膜，O(A_bbox) 与半径无关）。
    /// </summary>
    public static ImageRuns CloseCircle(
        ImageRuns runs,
        int diameter,
        int dilationAnchor,
        int erosionAnchor,
        int maxDegreeOfParallelism = 1,
        CancellationToken cancellationToken = default)
    {
        ValidateCircleKernel(runs, diameter, dilationAnchor);
        ValidateCircleKernel(runs, diameter, erosionAnchor);
        cancellationToken.ThrowIfCancellationRequested();
        if (runs.Count == 0) return ImageRuns.Empty;
        runs = RegionRunsAlgebra.Normalize(runs);
        if (diameter == 1) return runs;
        if (diameter == 2)
        {
            var dilated = DilateRectangle(runs, 2, 2, dilationAnchor, dilationAnchor, cancellationToken);
            return ErodeRectangle(dilated, 2, 2, erosionAnchor, erosionAnchor, cancellationToken);
        }

        var bounds = RegionRunsAlgebra.ComputeBounds(runs);
        int padMin = diameter - 1 - dilationAnchor;
        int top = checked(bounds.Top - padMin);
        int left = checked(bounds.Left - padMin);
        int rows = checked(bounds.Height + diameter - 1);
        int cols = checked(bounds.Width + diameter - 1);
        int length = checked(rows * cols);

        var mask = ArrayPool<byte>.Shared.Rent(length);
        var intermediate = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            mask.AsSpan(0, length).Clear();
            RegionRunsAlgebra.ToMask(runs, mask.AsSpan(0, length), cols, rows, cols, top, left, 1);
            CircleEdtToMask(mask, intermediate, rows, cols, diameter, dilationAnchor, isErosion: false, maxDegreeOfParallelism, cancellationToken);
            return CircleEdtToRuns(intermediate, rows, cols, top, left, diameter, erosionAnchor, isErosion: true, maxDegreeOfParallelism, cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(mask);
            ArrayPool<byte>.Shared.Return(intermediate);
        }
    }

    private static void ValidateRectangleKernel(ImageRuns runs, int width, int height, int anchorX, int anchorY)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (width < 1 || height < 1) throw new ArgumentOutOfRangeException(nameof(width), "矩形核宽高必须至少为 1。");
        if ((uint)anchorX >= (uint)width || (uint)anchorY >= (uint)height)
            throw new ArgumentOutOfRangeException(nameof(anchorX), "矩形核锚点超出核范围。");
    }

    private static void ValidateCircleKernel(ImageRuns runs, int diameter, int anchor)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (diameter is < 1 or > 1023) throw new ArgumentOutOfRangeException(nameof(diameter), "圆核直径必须在 1 至 1023 之间。");
        if ((uint)anchor >= (uint)diameter) throw new ArgumentOutOfRangeException(nameof(anchor), "圆核锚点超出核范围。");
    }

    private static ImageRuns DilateHorizontal(ImageRuns runs, int expandLeft, int expandRight, CancellationToken token)
    {
        var r = runs.Rows;
        var s = runs.ColumnStarts;
        var e = runs.ColumnEnds;
        var builder = new RunsBuilder(runs.Count);
        for (int i = 0; i < runs.Count; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            builder.Add(r[i], checked(s[i] - expandLeft), checked(e[i] + expandRight));
        }
        return builder.Build();
    }

    private static ImageRuns ErodeHorizontal(ImageRuns runs, int shrinkLeft, int shrinkRight, CancellationToken token)
    {
        var r = runs.Rows;
        var s = runs.ColumnStarts;
        var e = runs.ColumnEnds;
        var builder = new RunsBuilder(runs.Count);
        for (int i = 0; i < runs.Count; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            long ns = (long)s[i] + shrinkLeft;
            long ne = (long)e[i] - shrinkRight;
            if (ns <= ne) builder.Add(r[i], (int)ns, (int)ne);
        }
        return builder.Build();
    }

    /// <summary>
    /// 分块流式 van Herk 垂直形态学：按独立行簇分块（块高 = height），仅保留相邻两块的前后缀行程，
    /// 每个输出行最多 3 次二路区间归并（与核高无关），无二维掩膜。
    /// </summary>
    private static ImageRuns MorphVertical(ImageRuns runs, int height, int anchorY, bool isErosion, CancellationToken token)
    {
        var rows = runs.Rows;
        var starts = runs.ColumnStarts;
        var ends = runs.ColumnEnds;
        int n = runs.Count;
        int expandTop = height - 1 - anchorY;

        // 统计所有非空行在输入行程中的起始位置与段数。
        var rowNumbers = ArrayPool<int>.Shared.Rent(n);
        var rowOffsets = ArrayPool<int>.Shared.Rent(n);
        var rowCounts = ArrayPool<int>.Shared.Rent(n);
        var prevSuffix = new IntervalArena();
        var curPrefix = new IntervalArena();
        var curSuffix = new IntervalArena();
        var scratchStarts = ArrayPool<int>.Shared.Rent(64);
        var scratchEnds = ArrayPool<int>.Shared.Rent(64);
        var prefixOff = ArrayPool<int>.Shared.Rent(height);
        var prefixLen = ArrayPool<int>.Shared.Rent(height);
        var prevSuffixOff = ArrayPool<int>.Shared.Rent(height);
        var prevSuffixLen = ArrayPool<int>.Shared.Rent(height);
        var curSuffixOff = ArrayPool<int>.Shared.Rent(height);
        var curSuffixLen = ArrayPool<int>.Shared.Rent(height);
        var blockRowOff = ArrayPool<int>.Shared.Rent(height);
        var blockRowLen = ArrayPool<int>.Shared.Rent(height);
        var builder = new RunsBuilder(n);

        try
        {
            int distinctRows = 0;
            for (int i = 0; i < n;)
            {
                int row = rows[i];
                int startIdx = i;
                while (i < n && rows[i] == row) i++;
                rowNumbers[distinctRows] = row;
                rowOffsets[distinctRows] = startIdx;
                rowCounts[distinctRows] = i - startIdx;
                distinctRows++;
            }

            // 腐蚀要求行连续（间隔 > 1 即断簇）；膨胀当两行间距 >= height 时输出窗口互不重叠，同样断簇。
            int maxGap = isErosion ? 1 : height - 1;
            int clusterStart = 0;
            while (clusterStart < distinctRows)
            {
                token.ThrowIfCancellationRequested();
                int clusterEnd = clusterStart;
                while (clusterEnd + 1 < distinctRows &&
                       (long)rowNumbers[clusterEnd + 1] - rowNumbers[clusterEnd] <= maxGap)
                {
                    clusterEnd++;
                }

                int firstRow = rowNumbers[clusterStart];
                int lastRow = rowNumbers[clusterEnd];
                int spanRows = checked(lastRow - firstRow + 1);

                if (isErosion && spanRows < height)
                {
                    clusterStart = clusterEnd + 1;
                    continue;
                }

                int blockCount = (spanRows + height - 1) / height;
                int cursor = clusterStart;
                int prevStart = 0;
                int lastBlockStart = 0;
                int lastBlockLen = 0;

                for (int b = 0; b < blockCount; b++)
                {
                    token.ThrowIfCancellationRequested();
                    int bStart = b * height;
                    int bEnd = Math.Min(bStart + height - 1, spanRows - 1);
                    int bLen = bEnd - bStart + 1;
                    lastBlockStart = bStart;
                    lastBlockLen = bLen;

                    // 定位本块内每一行在输入行程中的切片（空行长度为 0）。
                    for (int k = 0; k < bLen; k++)
                    {
                        int targetRow = firstRow + bStart + k;
                        while (cursor <= clusterEnd && rowNumbers[cursor] < targetRow) cursor++;
                        if (cursor <= clusterEnd && rowNumbers[cursor] == targetRow)
                        {
                            blockRowOff[k] = rowOffsets[cursor];
                            blockRowLen[k] = rowCounts[cursor];
                            cursor++;
                        }
                        else
                        {
                            blockRowOff[k] = 0;
                            blockRowLen[k] = 0;
                        }
                    }

                    // 构造当前块前缀：curPrefix[k] = op(row[0..k])。
                    curPrefix.Clear();
                    prefixOff[0] = curPrefix.CopyFrom(starts.Slice(blockRowOff[0], blockRowLen[0]), ends.Slice(blockRowOff[0], blockRowLen[0]));
                    prefixLen[0] = blockRowLen[0];
                    for (int k = 1; k < bLen; k++)
                    {
                        var rS = starts.Slice(blockRowOff[k], blockRowLen[k]);
                        var rE = ends.Slice(blockRowOff[k], blockRowLen[k]);
                        int need = isErosion
                            ? Math.Min(prefixLen[k - 1], rS.Length)
                            : prefixLen[k - 1] + rS.Length;
                        EnsureScratch(ref scratchStarts, ref scratchEnds, need);
                        int merged = CombineRowIntervals(
                            curPrefix.Starts(prefixOff[k - 1], prefixLen[k - 1]),
                            curPrefix.Ends(prefixOff[k - 1], prefixLen[k - 1]),
                            rS, rE, scratchStarts, scratchEnds, isErosion);
                        prefixOff[k] = curPrefix.CopyFrom(scratchStarts.AsSpan(0, merged), scratchEnds.AsSpan(0, merged));
                        prefixLen[k] = merged;
                    }

                    // 构造当前块后缀：curSuffix[k] = op(row[k..bLen-1])。
                    // 腐蚀的最后一块不需要后缀（不存在跨块尾窗）。
                    bool needSuffix = !isErosion || b < blockCount - 1;
                    if (needSuffix)
                    {
                        curSuffix.Clear();
                        int last = bLen - 1;
                        curSuffixOff[last] = curSuffix.CopyFrom(starts.Slice(blockRowOff[last], blockRowLen[last]), ends.Slice(blockRowOff[last], blockRowLen[last]));
                        curSuffixLen[last] = blockRowLen[last];
                        for (int k = last - 1; k >= 0; k--)
                        {
                            var rS = starts.Slice(blockRowOff[k], blockRowLen[k]);
                            var rE = ends.Slice(blockRowOff[k], blockRowLen[k]);
                            int need = isErosion
                                ? Math.Min(curSuffixLen[k + 1], rS.Length)
                                : curSuffixLen[k + 1] + rS.Length;
                            EnsureScratch(ref scratchStarts, ref scratchEnds, need);
                            int merged = CombineRowIntervals(
                                rS, rE,
                                curSuffix.Starts(curSuffixOff[k + 1], curSuffixLen[k + 1]),
                                curSuffix.Ends(curSuffixOff[k + 1], curSuffixLen[k + 1]),
                                scratchStarts, scratchEnds, isErosion);
                            curSuffixOff[k] = curSuffix.CopyFrom(scratchStarts.AsSpan(0, merged), scratchEnds.AsSpan(0, merged));
                            curSuffixLen[k] = merged;
                        }
                    }

                    // 写出窗口右端落在本块内的所有输出行。
                    int wEndStart = isErosion ? Math.Max(height - 1, bStart) : bStart;
                    for (int wEnd = wEndStart; wEnd <= bEnd; wEnd++)
                    {
                        int outRow = checked(firstRow - expandTop + wEnd);
                        int wStart = wEnd - height + 1;
                        int curIdx = wEnd - bStart;
                        if (wStart <= bStart)
                        {
                            if (b == 0 || wStart == bStart)
                            {
                                EmitRow(ref builder, outRow, curPrefix.Starts(prefixOff[curIdx], prefixLen[curIdx]),
                                    curPrefix.Ends(prefixOff[curIdx], prefixLen[curIdx]));
                            }
                            else
                            {
                                int prevIdx = wStart - prevStart;
                                EmitCombinedRow(ref builder, outRow,
                                    prevSuffix.Starts(prevSuffixOff[prevIdx], prevSuffixLen[prevIdx]),
                                    prevSuffix.Ends(prevSuffixOff[prevIdx], prevSuffixLen[prevIdx]),
                                    curPrefix.Starts(prefixOff[curIdx], prefixLen[curIdx]),
                                    curPrefix.Ends(prefixOff[curIdx], prefixLen[curIdx]),
                                    ref scratchStarts, ref scratchEnds, isErosion);
                            }
                        }
                    }

                    // 膨胀尾段还需要上一块的 prevSuffix，故仅在进入下一块前交换缓冲。
                    if (b < blockCount - 1)
                    {
                        (prevSuffix, curSuffix) = (curSuffix, prevSuffix);
                        (prevSuffixOff, curSuffixOff) = (curSuffixOff, prevSuffixOff);
                        (prevSuffixLen, curSuffixLen) = (curSuffixLen, prevSuffixLen);
                        prevStart = bStart;
                    }
                }

                // 膨胀尾段：窗口右端超出 lastRow 的输出行（wEnd ∈ [spanRows .. spanRows + height - 2]）。
                if (!isErosion)
                {
                    int tailEnd = spanRows + height - 2;
                    for (int wEnd = spanRows; wEnd <= tailEnd; wEnd++)
                    {
                        int outRow = checked(firstRow - expandTop + wEnd);
                        int wStart = wEnd - height + 1;
                        if (wStart <= 0)
                        {
                            EmitRow(ref builder, outRow,
                                curPrefix.Starts(prefixOff[lastBlockLen - 1], prefixLen[lastBlockLen - 1]),
                                curPrefix.Ends(prefixOff[lastBlockLen - 1], prefixLen[lastBlockLen - 1]));
                        }
                        else if (wStart >= lastBlockStart)
                        {
                            int idx = wStart - lastBlockStart;
                            EmitRow(ref builder, outRow,
                                curSuffix.Starts(curSuffixOff[idx], curSuffixLen[idx]),
                                curSuffix.Ends(curSuffixOff[idx], curSuffixLen[idx]));
                        }
                        else
                        {
                            int prevIdx = wStart - prevStart;
                            EmitCombinedRow(ref builder, outRow,
                                prevSuffix.Starts(prevSuffixOff[prevIdx], prevSuffixLen[prevIdx]),
                                prevSuffix.Ends(prevSuffixOff[prevIdx], prevSuffixLen[prevIdx]),
                                curPrefix.Starts(prefixOff[lastBlockLen - 1], prefixLen[lastBlockLen - 1]),
                                curPrefix.Ends(prefixOff[lastBlockLen - 1], prefixLen[lastBlockLen - 1]),
                                ref scratchStarts, ref scratchEnds, isErosion: false);
                        }
                    }
                }

                clusterStart = clusterEnd + 1;
            }

            return builder.Build();
        }
        finally
        {
            prevSuffix.Dispose();
            curPrefix.Dispose();
            curSuffix.Dispose();
            ArrayPool<int>.Shared.Return(rowNumbers);
            ArrayPool<int>.Shared.Return(rowOffsets);
            ArrayPool<int>.Shared.Return(rowCounts);
            ArrayPool<int>.Shared.Return(scratchStarts);
            ArrayPool<int>.Shared.Return(scratchEnds);
            ArrayPool<int>.Shared.Return(prefixOff);
            ArrayPool<int>.Shared.Return(prefixLen);
            ArrayPool<int>.Shared.Return(prevSuffixOff);
            ArrayPool<int>.Shared.Return(prevSuffixLen);
            ArrayPool<int>.Shared.Return(curSuffixOff);
            ArrayPool<int>.Shared.Return(curSuffixLen);
            ArrayPool<int>.Shared.Return(blockRowOff);
            ArrayPool<int>.Shared.Return(blockRowLen);
        }
    }

    private static void EnsureScratch(ref int[] starts, ref int[] ends, int required)
    {
        if (required <= starts.Length) return;
        ArrayPool<int>.Shared.Return(starts);
        ArrayPool<int>.Shared.Return(ends);
        int size = Math.Max(required, starts.Length * 2);
        starts = ArrayPool<int>.Shared.Rent(size);
        ends = ArrayPool<int>.Shared.Rent(size);
    }

    private static void EmitRow(ref RunsBuilder builder, int row, ReadOnlySpan<int> s, ReadOnlySpan<int> e)
    {
        if (s.Length == 0) return;
        builder.EnsureCapacity(s.Length);
        for (int i = 0; i < s.Length; i++)
            builder.AppendUnchecked(row, s[i], e[i]);
    }

    private static void EmitCombinedRow(
        ref RunsBuilder builder,
        int row,
        ReadOnlySpan<int> aS, ReadOnlySpan<int> aE,
        ReadOnlySpan<int> bS, ReadOnlySpan<int> bE,
        ref int[] scratchStarts, ref int[] scratchEnds,
        bool isErosion)
    {
        int need = isErosion ? Math.Min(aS.Length, bS.Length) : aS.Length + bS.Length;
        if (need == 0) return;
        EnsureScratch(ref scratchStarts, ref scratchEnds, need);
        int count = CombineRowIntervals(aS, aE, bS, bE, scratchStarts, scratchEnds, isErosion);
        EmitRow(ref builder, row, scratchStarts.AsSpan(0, count), scratchEnds.AsSpan(0, count));
    }

    /// <summary>同行的两组规范化区间做二路并集或交集，输出仍然严格递增且不相邻。</summary>
    private static int CombineRowIntervals(
        ReadOnlySpan<int> aS, ReadOnlySpan<int> aE,
        ReadOnlySpan<int> bS, ReadOnlySpan<int> bE,
        int[] outS, int[] outE,
        bool isErosion)
    {
        if (isErosion)
        {
            int i = 0, j = 0, count = 0;
            while (i < aS.Length && j < bS.Length)
            {
                int start = Math.Max(aS[i], bS[j]);
                int end = Math.Min(aE[i], bE[j]);
                if (start <= end)
                {
                    outS[count] = start;
                    outE[count] = end;
                    count++;
                }
                if (aE[i] < bE[j]) i++;
                else j++;
            }
            return count;
        }
        else
        {
            if (aS.Length == 0)
            {
                bS.CopyTo(outS);
                bE.CopyTo(outE);
                return bS.Length;
            }
            if (bS.Length == 0)
            {
                aS.CopyTo(outS);
                aE.CopyTo(outE);
                return aS.Length;
            }

            int i = 0, j = 0, count = 0;
            while (i < aS.Length || j < bS.Length)
            {
                int start, end;
                if (j >= bS.Length || (i < aS.Length && aS[i] <= bS[j]))
                {
                    start = aS[i];
                    end = aE[i];
                    i++;
                }
                else
                {
                    start = bS[j];
                    end = bE[j];
                    j++;
                }

                if (count > 0 && outE[count - 1] != int.MaxValue && start <= outE[count - 1] + 1)
                {
                    if (end > outE[count - 1]) outE[count - 1] = end;
                }
                else
                {
                    outS[count] = start;
                    outE[count] = end;
                    count++;
                }
            }
            return count;
        }
    }

    private struct IntervalArena : IDisposable
    {
        private int[] starts;
        private int[] ends;
        private int count;

        public IntervalArena()
        {
            starts = ArrayPool<int>.Shared.Rent(256);
            ends = ArrayPool<int>.Shared.Rent(256);
            count = 0;
        }

        public void Clear() => count = 0;

        public int CopyFrom(ReadOnlySpan<int> s, ReadOnlySpan<int> e)
        {
            int offset = count;
            if (s.Length == 0) return offset;
            if (count + s.Length > starts.Length)
            {
                int next = Math.Max(starts.Length * 2, count + s.Length);
                starts = Grow(starts, next, count);
                ends = Grow(ends, next, count);
            }
            s.CopyTo(starts.AsSpan(offset));
            e.CopyTo(ends.AsSpan(offset));
            count += s.Length;
            return offset;
        }

        public readonly ReadOnlySpan<int> Starts(int offset, int length) => starts.AsSpan(offset, length);
        public readonly ReadOnlySpan<int> Ends(int offset, int length) => ends.AsSpan(offset, length);

        public void Dispose()
        {
            ArrayPool<int>.Shared.Return(starts);
            ArrayPool<int>.Shared.Return(ends);
            starts = ends = [];
            count = 0;
        }

        private static int[] Grow(int[] old, int size, int used)
        {
            var next = ArrayPool<int>.Shared.Rent(size);
            old.AsSpan(0, used).CopyTo(next);
            ArrayPool<int>.Shared.Return(old);
            return next;
        }
    }

    // ==================== 精确二维平方欧氏距离变换（圆形核 O(A_bbox) 形态学） ====================

    private static void GetCircleEdtParams(int diameter, int anchor, out int scale, out int shift, out int threshold, out int maxVertDist)
    {
        int m = diameter / 2;
        if ((diameter & 1) == 1)
        {
            scale = 1;
            shift = 0;
            // HALCON 直径 3（半径 1.5）对应 3×3 十字核，四角不属于圆。
            threshold = diameter == 3 ? 1 : m * m + m;
            maxVertDist = m;
        }
        else
        {
            // 偶数直径的中心在半像素处：在双倍整数网格上做偏移 ±1 的精确平方距离，避免任何浮点舍入误差。
            scale = 2;
            shift = anchor == m - 1 ? 1 : -1;
            threshold = diameter * diameter;
            maxVertDist = diameter;
        }
    }

    /// <summary>
    /// Pass 1（垂直方向）：按行优先顺序上下两遍扫描，为每个像素计算到最近种子像素的垂直有符号距离（存 ushort，2 B/像素）。
    /// 膨胀种子为前景（1），腐蚀种子为背景（0，且区域外无穷远处视为背景种子）。
    /// </summary>
    private static void ComputeVerticalDistance(
        byte[] mask,
        ushort[] vDist,
        int rows,
        int cols,
        int scale,
        int shift,
        int maxVertDist,
        bool isErosion,
        CancellationToken token)
    {
        byte seed = isErosion ? (byte)0 : (byte)1;
        int infDist = maxVertDist + 1;
        // 超过 maxVertDist 的垂直距离平方必大于阈值，统一钳制为 infDist 即可。
        int infSteps = (maxVertDist / scale) + 2;
        var distLine = ArrayPool<int>.Shared.Rent(cols);
        try
        {
            var dist = distLine.AsSpan(0, cols);
            // 腐蚀时上方 y=-1 为背景种子（距 y=0 为 1 步）；膨胀时上方无前景种子。
            dist.Fill(isErosion ? 0 : infSteps);

            for (int y = 0; y < rows; y++)
            {
                if ((y & 63) == 0) token.ThrowIfCancellationRequested();
                int rowOffset = y * cols;
                var mRow = mask.AsSpan(rowOffset, cols);
                var vRow = vDist.AsSpan(rowOffset, cols);
                if (scale == 1)
                {
                    for (int x = 0; x < cols; x++)
                    {
                        int d = mRow[x] == seed ? 0 : Math.Min(dist[x] + 1, infSteps);
                        dist[x] = d;
                        vRow[x] = (ushort)Math.Min(d, infDist);
                    }
                }
                else
                {
                    for (int x = 0; x < cols; x++)
                    {
                        int d = mRow[x] == seed ? 0 : Math.Min(dist[x] + 1, infSteps);
                        dist[x] = d;
                        int scaled = d >= infSteps ? infDist : Math.Abs(2 * d + shift);
                        vRow[x] = (ushort)Math.Min(scaled, infDist);
                    }
                }
            }

            // 下到上扫描，取与上扫结果的较小值。
            dist.Fill(isErosion ? 0 : infSteps);
            for (int y = rows - 1; y >= 0; y--)
            {
                if ((y & 63) == 0) token.ThrowIfCancellationRequested();
                int rowOffset = y * cols;
                var mRow = mask.AsSpan(rowOffset, cols);
                var vRow = vDist.AsSpan(rowOffset, cols);
                if (scale == 1)
                {
                    for (int x = 0; x < cols; x++)
                    {
                        int d = mRow[x] == seed ? 0 : Math.Min(dist[x] + 1, infSteps);
                        dist[x] = d;
                        int cand = Math.Min(d, infDist);
                        if (cand < vRow[x]) vRow[x] = (ushort)cand;
                    }
                }
                else
                {
                    for (int x = 0; x < cols; x++)
                    {
                        int d = mRow[x] == seed ? 0 : Math.Min(dist[x] + 1, infSteps);
                        dist[x] = d;
                        // y0 == y 已在上扫的 d == 0 中计入，下扫只看严格下方的种子（d >= 1）。
                        if (d > 0 && d < infSteps)
                        {
                            int cand = Math.Min(Math.Abs(2 * d - shift), infDist);
                            if (cand < vRow[x]) vRow[x] = (ushort)cand;
                        }
                    }
                }
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(distLine);
        }
    }

    private static bool CircleEdtToMask(
        byte[] inputMask,
        byte[] outputMask,
        int rows,
        int cols,
        int diameter,
        int anchor,
        bool isErosion,
        int maxDegreeOfParallelism,
        CancellationToken token)
    {
        GetCircleEdtParams(diameter, anchor, out int scale, out int shift, out int threshold, out int maxVertDist);
        int length = rows * cols;
        var vDist = ArrayPool<ushort>.Shared.Rent(length);
        try
        {
            ComputeVerticalDistance(inputMask, vDist, rows, cols, scale, shift, maxVertDist, isErosion, token);
            int bands = (int)Math.Clamp(Math.Min(maxDegreeOfParallelism, (long)length / ParallelBandPixels), 1, rows);
            int anyForeground = 0;

            if (bands == 1)
            {
                var v = ArrayPool<int>.Shared.Rent(cols + 2);
                var f = ArrayPool<int>.Shared.Rent(cols + 2);
                var z = ArrayPool<double>.Shared.Rent(cols + 3);
                try
                {
                    for (int y = 0; y < rows; y++)
                    {
                        if ((y & 63) == 0) token.ThrowIfCancellationRequested();
                        if (SolveHorizontalRowToMask(vDist.AsSpan(y * cols, cols), outputMask.AsSpan(y * cols, cols),
                            cols, scale, shift, threshold, maxVertDist, isErosion, v, f, z))
                        {
                            anyForeground = 1;
                        }
                    }
                }
                finally
                {
                    ArrayPool<int>.Shared.Return(v);
                    ArrayPool<int>.Shared.Return(f);
                    ArrayPool<double>.Shared.Return(z);
                }
            }
            else
            {
                Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = bands, CancellationToken = token }, band =>
                {
                    int yStart = (int)((long)rows * band / bands);
                    int yEnd = (int)((long)rows * (band + 1) / bands);
                    var v = ArrayPool<int>.Shared.Rent(cols + 2);
                    var f = ArrayPool<int>.Shared.Rent(cols + 2);
                    var z = ArrayPool<double>.Shared.Rent(cols + 3);
                    bool localAny = false;
                    try
                    {
                        for (int y = yStart; y < yEnd; y++)
                        {
                            if ((y & 63) == 0) token.ThrowIfCancellationRequested();
                            if (SolveHorizontalRowToMask(vDist.AsSpan(y * cols, cols), outputMask.AsSpan(y * cols, cols),
                                cols, scale, shift, threshold, maxVertDist, isErosion, v, f, z))
                            {
                                localAny = true;
                            }
                        }
                    }
                    finally
                    {
                        ArrayPool<int>.Shared.Return(v);
                        ArrayPool<int>.Shared.Return(f);
                        ArrayPool<double>.Shared.Return(z);
                    }
                    if (localAny) Volatile.Write(ref anyForeground, 1);
                });
            }

            return anyForeground != 0;
        }
        finally
        {
            ArrayPool<ushort>.Shared.Return(vDist);
        }
    }

    private static ImageRuns CircleEdtToRuns(
        byte[] inputMask,
        int rows,
        int cols,
        int originRow,
        int originCol,
        int diameter,
        int anchor,
        bool isErosion,
        int maxDegreeOfParallelism,
        CancellationToken token)
    {
        GetCircleEdtParams(diameter, anchor, out int scale, out int shift, out int threshold, out int maxVertDist);
        int length = rows * cols;
        var vDist = ArrayPool<ushort>.Shared.Rent(length);
        try
        {
            ComputeVerticalDistance(inputMask, vDist, rows, cols, scale, shift, maxVertDist, isErosion, token);
            int bands = (int)Math.Clamp(Math.Min(maxDegreeOfParallelism, (long)length / ParallelBandPixels), 1, rows);

            if (bands == 1)
            {
                var v = ArrayPool<int>.Shared.Rent(cols + 2);
                var f = ArrayPool<int>.Shared.Rent(cols + 2);
                var z = ArrayPool<double>.Shared.Rent(cols + 3);
                var builder = new RunsBuilder(rows);
                try
                {
                    for (int y = 0; y < rows; y++)
                    {
                        if ((y & 63) == 0) token.ThrowIfCancellationRequested();
                        SolveHorizontalRowToRuns(ref builder, vDist.AsSpan(y * cols, cols), originRow + y, originCol,
                            cols, scale, shift, threshold, maxVertDist, isErosion, v, f, z);
                    }
                    return builder.Build();
                }
                catch
                {
                    builder.Release();
                    throw;
                }
                finally
                {
                    ArrayPool<int>.Shared.Return(v);
                    ArrayPool<int>.Shared.Return(f);
                    ArrayPool<double>.Shared.Return(z);
                }
            }

            var builders = new RunsBuilder[bands];
            var built = new bool[bands];
            try
            {
                Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = bands, CancellationToken = token }, band =>
                {
                    int yStart = (int)((long)rows * band / bands);
                    int yEnd = (int)((long)rows * (band + 1) / bands);
                    var v = ArrayPool<int>.Shared.Rent(cols + 2);
                    var f = ArrayPool<int>.Shared.Rent(cols + 2);
                    var z = ArrayPool<double>.Shared.Rent(cols + 3);
                    var local = new RunsBuilder(Math.Max(16, (yEnd - yStart) * 2));
                    try
                    {
                        for (int y = yStart; y < yEnd; y++)
                        {
                            if ((y & 63) == 0) token.ThrowIfCancellationRequested();
                            SolveHorizontalRowToRuns(ref local, vDist.AsSpan(y * cols, cols), originRow + y, originCol,
                                cols, scale, shift, threshold, maxVertDist, isErosion, v, f, z);
                        }
                        builders[band] = local;
                        built[band] = true;
                    }
                    catch
                    {
                        local.Release();
                        throw;
                    }
                    finally
                    {
                        ArrayPool<int>.Shared.Return(v);
                        ArrayPool<int>.Shared.Return(f);
                        ArrayPool<double>.Shared.Return(z);
                    }
                });

                int count = 0;
                for (int i = 0; i < bands; i++) count += builders[i].Count;
                if (count == 0) return ImageRuns.Empty;

                var outRows = GC.AllocateUninitializedArray<int>(count);
                var outStarts = GC.AllocateUninitializedArray<int>(count);
                var outEnds = GC.AllocateUninitializedArray<int>(count);
                int offset = 0;
                for (int i = 0; i < bands; i++)
                {
                    int n = builders[i].Count;
                    builders[i].CopyTo(outRows.AsSpan(offset, n), outStarts.AsSpan(offset, n), outEnds.AsSpan(offset, n));
                    offset += n;
                }
                return ImageRuns.FromOwnedArrays(outRows, outStarts, outEnds);
            }
            finally
            {
                for (int i = 0; i < bands; i++)
                {
                    if (built[i]) builders[i].Release();
                }
            }
        }
        finally
        {
            ArrayPool<ushort>.Shared.Return(vDist);
        }
    }

    /// <summary>
    /// 构造本行有效抛物线（vDist &lt;= maxVertDist）的下包络（Felzenszwalb-Huttenlocher 线性栈算法）。
    /// 返回下包络抛物线个数（0 表示本行无任何种子在半径范围内）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int BuildHorizontalEnvelope(
        ReadOnlySpan<ushort> vRow,
        int cols,
        int scale,
        int maxVertDist,
        bool isErosion,
        int[] v,
        int[] f,
        double[] z)
    {
        int k = -1;
        double twoScale = 2.0 * scale;
        double scaleSq = (double)scale * scale;
        // 偶数直径（scale==2）在半像素网格上垂直最小平方距离为 1，奇数直径为 0。
        int virtualF = scale == 2 ? 1 : 0;

        if (isErosion)
        {
            // 左侧虚拟背景列 x = -1。
            k = 0;
            v[0] = -1;
            f[0] = virtualF;
            z[0] = double.NegativeInfinity;
            z[1] = double.PositiveInfinity;
        }

        for (int q = 0; q < cols; q++)
        {
            int vd = vRow[q];
            if (vd > maxVertDist) continue;
            int fq = vd * vd;
            double qTerm = fq + scaleSq * q * q;
            while (k >= 0)
            {
                int vk = v[k];
                double s = (qTerm - (f[k] + scaleSq * vk * vk)) / (twoScale * (q - vk));
                if (s > z[k])
                {
                    k++;
                    v[k] = q;
                    f[k] = fq;
                    z[k] = s;
                    z[k + 1] = double.PositiveInfinity;
                    goto next;
                }
                k--;
            }

            k = 0;
            v[0] = q;
            f[0] = fq;
            z[0] = double.NegativeInfinity;
            z[1] = double.PositiveInfinity;
        next:;
        }

        if (isErosion)
        {
            // 右侧虚拟背景列 x = cols。
            int q = cols;
            double qTerm = virtualF + scaleSq * q * q;
            while (k >= 0)
            {
                int vk = v[k];
                double s = (qTerm - (f[k] + scaleSq * vk * vk)) / (twoScale * (q - vk));
                if (s > z[k])
                {
                    k++;
                    v[k] = q;
                    f[k] = virtualF;
                    z[k] = s;
                    z[k + 1] = double.PositiveInfinity;
                    return k + 1;
                }
                k--;
            }
            v[0] = q;
            f[0] = virtualF;
            z[0] = double.NegativeInfinity;
            z[1] = double.PositiveInfinity;
            return 1;
        }

        return k + 1;
    }

    private static bool SolveHorizontalRowToMask(
        ReadOnlySpan<ushort> vRow,
        Span<byte> outRow,
        int cols,
        int scale,
        int shift,
        int threshold,
        int maxVertDist,
        bool isErosion,
        int[] v,
        int[] f,
        double[] z)
    {
        int count = BuildHorizontalEnvelope(vRow, cols, scale, maxVertDist, isErosion, v, f, z);
        if (count == 0)
        {
            outRow.Clear();
            return false;
        }

        int k = 0;
        bool any = false;
        ref int vRef = ref MemoryMarshal.GetArrayDataReference(v);
        ref int fRef = ref MemoryMarshal.GetArrayDataReference(f);
        ref double zRef = ref MemoryMarshal.GetArrayDataReference(z);
        for (int x = 0; x < cols; x++)
        {
            int u = scale * x + shift;
            while (Unsafe.Add(ref zRef, k + 1) < u) k++;
            long dx = u - (long)scale * Unsafe.Add(ref vRef, k);
            bool within = dx * dx + Unsafe.Add(ref fRef, k) <= threshold;
            bool fg = isErosion ? !within : within;
            outRow[x] = fg ? (byte)1 : (byte)0;
            any |= fg;
        }
        return any;
    }

    private static void SolveHorizontalRowToRuns(
        ref RunsBuilder builder,
        ReadOnlySpan<ushort> vRow,
        int row,
        int originCol,
        int cols,
        int scale,
        int shift,
        int threshold,
        int maxVertDist,
        bool isErosion,
        int[] v,
        int[] f,
        double[] z)
    {
        int count = BuildHorizontalEnvelope(vRow, cols, scale, maxVertDist, isErosion, v, f, z);
        if (count == 0) return;

        int k = 0;
        int runStart = -1;
        ref int vRef = ref MemoryMarshal.GetArrayDataReference(v);
        ref int fRef = ref MemoryMarshal.GetArrayDataReference(f);
        ref double zRef = ref MemoryMarshal.GetArrayDataReference(z);
        for (int x = 0; x < cols; x++)
        {
            int u = scale * x + shift;
            while (Unsafe.Add(ref zRef, k + 1) < u) k++;
            long dx = u - (long)scale * Unsafe.Add(ref vRef, k);
            bool within = dx * dx + Unsafe.Add(ref fRef, k) <= threshold;
            bool fg = isErosion ? !within : within;
            if (fg)
            {
                if (runStart < 0) runStart = x;
            }
            else if (runStart >= 0)
            {
                builder.Add(row, originCol + runStart, originCol + x - 1);
                runStart = -1;
            }
        }
        if (runStart >= 0)
            builder.Add(row, originCol + runStart, originCol + cols - 1);
    }
}
