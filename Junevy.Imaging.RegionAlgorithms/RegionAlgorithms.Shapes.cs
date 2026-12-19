using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Junevy.Imaging.Region;

namespace Junevy.Imaging.RegionAlgorithms;

/// <summary>区域的纯行程拓扑摘要（8 连通前景块数、4 邻域孔数与孔面积，欧拉数 = ConnectNum - HolesNum）。</summary>
public readonly record struct RegionTopologySummary(
    int ConnectNum,
    int HolesNum,
    long AreaHoles)
{
    public int EulerNumber => ConnectNum - HolesNum;
}

public static partial class RegionAlgorithms
{
    /// <summary>
    /// 旋转卡壳（Shamos 算法）O(H) 零分配求解严格凸包的最大直径（任意两像素中心间最大欧氏距离，单像素为 0）。
    /// </summary>
    public static double ComputeMaxDiameter(ReadOnlySpan<IntPoint> hull)
    {
        int h = hull.Length;
        if (h <= 1) return 0.0;
        if (h == 2) return Math.Sqrt(DistSq(hull[0], hull[1]));

        long maxDistSq = 0;
        int j = 1;
        for (int i = 0; i < h; i++)
        {
            int nextI = i + 1 < h ? i + 1 : 0;
            var pi = hull[i];
            var pn = hull[nextI];
            long curArea = Math.Abs(Cross(pi, pn, hull[j]));

            for (int step = 0; step < h; step++)
            {
                int nextJ = j + 1 < h ? j + 1 : 0;
                long nextArea = Math.Abs(Cross(pi, pn, hull[nextJ]));
                if (nextArea > curArea)
                {
                    j = nextJ;
                    curArea = nextArea;
                }
                else
                {
                    break;
                }
            }

            long d1 = DistSq(pi, hull[j]);
            long d2 = DistSq(pn, hull[j]);
            if (d1 > maxDistSq) maxDistSq = d1;
            if (d2 > maxDistSq) maxDistSq = d2;

            // 平行对边并列情形：同时检查下一个顶点，保证不漏对角端点。
            int tieJ = j + 1 < h ? j + 1 : 0;
            if (Math.Abs(Cross(pi, pn, hull[tieJ])) == curArea)
            {
                long d3 = DistSq(pi, hull[tieJ]);
                long d4 = DistSq(pn, hull[tieJ]);
                if (d3 > maxDistSq) maxDistSq = d3;
                if (d4 > maxDistSq) maxDistSq = d4;
            }
        }

        return Math.Sqrt(maxDistSq);
    }

    /// <summary>
    /// O(H + Height) 双指针单调扫线计算凸包栅格化后的像素面积（零堆分配，专供 Convexity 特征计算）。
    /// 每行左右边界与凸包边的交点均按 0.5 向上取整（<see cref="RoundHalfUp"/>），与 <see cref="ComputeConvexHullRaster"/> 严格一致。
    /// </summary>
    public static long ComputeConvexHullRasterArea(ReadOnlySpan<IntPoint> hull)
    {
        int h = hull.Length;
        if (h == 0) return 0;
        if (h == 1) return 1;
        if (h == 2)
        {
            int dy = Math.Abs(hull[1].Y - hull[0].Y);
            if (dy == 0) return Math.Abs((long)hull[1].X - hull[0].X) + 1;
            return dy + 1L;
        }

        FindHullChainEndpoints(hull, out int minY, out int maxY, out int topLeft, out int topRight, out int botLeft, out int botRight, out int leftStep, out int rightStep);
        int li = topLeft, lNext = StepIndex(li, leftStep, h);
        int ri = topRight, rNext = StepIndex(ri, rightStep, h);

        long area = 0;
        for (int y = minY; y <= maxY; y++)
        {
            while (li != botLeft && hull[lNext].Y < y)
            {
                li = lNext;
                lNext = StepIndex(li, leftStep, h);
            }
            while (ri != botRight && hull[rNext].Y < y)
            {
                ri = rNext;
                rNext = StepIndex(ri, rightStep, h);
            }

            int c1 = RoundHalfUp(InterpolateEdgeX(hull, li, lNext, botLeft, y));
            int c2 = RoundHalfUp(InterpolateEdgeX(hull, ri, rNext, botRight, y));
            if (c1 > c2) (c1, c2) = (c2, c1);
            area += (long)c2 - c1 + 1;
        }

        return area;
    }

    /// <summary>
    /// O(H + Height) 双指针单调扫线将严格凸包光栅化为规范化行程（一次精确输出分配，零二维掩膜）。
    /// </summary>
    public static ImageRuns ComputeConvexHullRaster(ReadOnlySpan<IntPoint> hull)
    {
        int h = hull.Length;
        if (h == 0) return ImageRuns.Empty;
        if (h == 1) return SinglePixel(hull[0].Y, hull[0].X);
        if (h == 2)
        {
            var a = hull[0];
            var b = hull[1];
            if (a.Y > b.Y) (a, b) = (b, a);
            if (a.Y == b.Y)
            {
                int c1 = Math.Min(a.X, b.X), c2 = Math.Max(a.X, b.X);
                return ImageRuns.FromOwnedArrays([a.Y], [c1], [c2]);
            }

            int len = b.Y - a.Y + 1;
            var rArr = GC.AllocateUninitializedArray<int>(len);
            var sArr = GC.AllocateUninitializedArray<int>(len);
            var eArr = GC.AllocateUninitializedArray<int>(len);
            double slope = (double)(b.X - a.X) / (b.Y - a.Y);
            for (int i = 0; i < len; i++)
            {
                int c = RoundHalfUp(a.X + slope * i);
                rArr[i] = a.Y + i;
                sArr[i] = c;
                eArr[i] = c;
            }
            return ImageRuns.FromOwnedArrays(rArr, sArr, eArr);
        }

        FindHullChainEndpoints(hull, out int minY, out int maxY, out int topLeft, out int topRight, out int botLeft, out int botRight, out int leftStep, out int rightStep);
        int height = checked(maxY - minY + 1);
        var outRows = GC.AllocateUninitializedArray<int>(height);
        var outStarts = GC.AllocateUninitializedArray<int>(height);
        var outEnds = GC.AllocateUninitializedArray<int>(height);

        int li = topLeft, lNext = StepIndex(li, leftStep, h);
        int ri = topRight, rNext = StepIndex(ri, rightStep, h);

        for (int idx = 0; idx < height; idx++)
        {
            int y = minY + idx;
            while (li != botLeft && hull[lNext].Y < y)
            {
                li = lNext;
                lNext = StepIndex(li, leftStep, h);
            }
            while (ri != botRight && hull[rNext].Y < y)
            {
                ri = rNext;
                rNext = StepIndex(ri, rightStep, h);
            }

            int c1 = RoundHalfUp(InterpolateEdgeX(hull, li, lNext, botLeft, y));
            int c2 = RoundHalfUp(InterpolateEdgeX(hull, ri, rNext, botRight, y));
            if (c1 > c2) (c1, c2) = (c2, c1);
            outRows[idx] = y;
            outStarts[idx] = c1;
            outEnds[idx] = c2;
        }

        return ImageRuns.FromOwnedArrays(outRows, outStarts, outEnds);
    }

    /// <summary>
    /// 单调栈最大直方图矩形算法求区域的最大内接轴对齐矩形：时间 O(NonEmptyRows · W)，空间仅 O(W)（池化一维数组，零二维掩膜）。
    /// 同面积平局规则：更宽优先 → 更靠上优先 → 更靠左优先。实心轴对齐矩形走 O(1) 快路径。
    /// </summary>
    public static RegionBounds ComputeInnerRectangle1(ImageRuns runs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (runs.Count == 0) return RegionBounds.Empty;
        runs = RegionRunsAlgebra.Normalize(runs);

        if (IsSolidRectangle(runs, out _, out _))
            return RegionRunsAlgebra.ComputeBounds(runs);

        var bounds = RegionRunsAlgebra.ComputeBounds(runs);
        int minCol = bounds.Left;
        int width = bounds.Width;
        var rows = runs.Rows;
        var starts = runs.ColumnStarts;
        var ends = runs.ColumnEnds;
        int n = runs.Count;

        var heightsArr = ArrayPool<int>.Shared.Rent(width);
        var stackArr = ArrayPool<int>.Shared.Rent(width + 1);
        try
        {
            var heights = heightsArr.AsSpan(0, width);
            heights.Clear();
            ref int hRef = ref MemoryMarshal.GetArrayDataReference(heightsArr);
            ref int sRef = ref MemoryMarshal.GetArrayDataReference(stackArr);

            long bestArea = 0;
            int bestW = 0, bestTop = int.MaxValue, bestLeft = int.MaxValue, bestBot = 0, bestRight = 0;
            int prevRow = int.MinValue;

            for (int i = 0; i < n;)
            {
                if ((i & 255) == 0) cancellationToken.ThrowIfCancellationRequested();
                int r = rows[i];
                if (r != prevRow + 1)
                {
                    heights.Clear();
                }

                // 按当前行行程增量更新柱状图高度：覆盖区间 +1，间隙直接清零。
                int colCursor = 0;
                while (i < n && rows[i] == r)
                {
                    int segStart = starts[i] - minCol;
                    int segEnd = ends[i] - minCol;
                    if (segStart > colCursor)
                        heights.Slice(colCursor, segStart - colCursor).Clear();
                    for (int c = segStart; c <= segEnd; c++)
                        Unsafe.Add(ref hRef, c)++;
                    colCursor = segEnd + 1;
                    i++;
                }
                if (colCursor < width)
                    heights.Slice(colCursor, width - colCursor).Clear();

                // 单调递增栈 O(W) 求以当前行 r 为底边的最大全 1 矩形。
                int top = 0;
                for (int x = 0; x <= width; x++)
                {
                    int curH = x < width ? Unsafe.Add(ref hRef, x) : 0;
                    while (top > 0 && Unsafe.Add(ref hRef, Unsafe.Add(ref sRef, top - 1)) > curH)
                    {
                        int mid = Unsafe.Add(ref sRef, --top);
                        int rectH = Unsafe.Add(ref hRef, mid);
                        int leftIdx = top == 0 ? 0 : Unsafe.Add(ref sRef, top - 1) + 1;
                        int rectW = x - leftIdx;
                        long area = (long)rectW * rectH;
                        if (area >= bestArea)
                        {
                            int topRow = r - rectH + 1;
                            int leftCol = minCol + leftIdx;
                            if (area > bestArea ||
                                rectW > bestW ||
                                (rectW == bestW && (topRow < bestTop || (topRow == bestTop && leftCol < bestLeft))))
                            {
                                bestArea = area;
                                bestW = rectW;
                                bestTop = topRow;
                                bestLeft = leftCol;
                                bestBot = r;
                                bestRight = minCol + x - 1;
                            }
                        }
                    }

                    if (x < width)
                        Unsafe.Add(ref sRef, top++) = x;
                }

                prevRow = r;
            }

            return bestArea > 0
                ? RegionBounds.FromInclusive(bestTop, bestLeft, bestBot, bestRight)
                : RegionBounds.Empty;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(heightsArr);
            ArrayPool<int>.Shared.Return(stackArr);
        }
    }

    /// <summary>
    /// 纯行程 O(R·α(R)) 零堆分配统计前景 8 连通分量个数（无需构造子区域数组）。
    /// </summary>
    public static int CountConnectedComponents(ImageRuns runs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (runs.Count == 0) return 0;
        if (runs.Count == 1) return 1;
        runs = RegionRunsAlgebra.Normalize(runs);
        int n = runs.Count;
        if (n <= 1) return n;

        var parentsArr = ArrayPool<int>.Shared.Rent(n);
        try
        {
            return UnionRunsAndCount(runs, parentsArr, margin: 1, cancellationToken);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(parentsArr);
        }
    }

    /// <summary>
    /// 纯行程 O(R·α(R)) 零掩膜计算前景 8 连通块数、4 邻域孔数与孔面积总和。
    /// 原理：仅同行相邻前景段之间的内部间隙可能属于孔；任何内部间隙若在上下相邻行超出前景外包区间
    /// （或上下行无前景），则该背景间隙与外部背景 4 连通，通过并查集传播外边界标记即可精确筛出所有封闭孔。
    /// </summary>
    public static RegionTopologySummary ComputeTopology(ImageRuns runs, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (runs.Count == 0) return new RegionTopologySummary(0, 0, 0);
        if (runs.Count == 1) return new RegionTopologySummary(1, 0, 0);

        runs = RegionRunsAlgebra.Normalize(runs);
        int n = runs.Count;
        if (n <= 1) return new RegionTopologySummary(n, 0, 0);

        var parentsArr = ArrayPool<int>.Shared.Rent(n);
        int[]? rowValArr = null;
        int[]? rowMinCArr = null;
        int[]? rowMaxCArr = null;
        int[]? gapRowArr = null;
        int[]? gapStartArr = null;
        int[]? gapEndArr = null;
        int[]? gapRowIdxArr = null;
        int[]? gapParentArr = null;
        byte[]? gapTouchArr = null;
        long[]? gapAreaArr = null;

        try
        {
            int connectNum = UnionRunsAndCount(runs, parentsArr, margin: 1, cancellationToken);

            // 提取每非空行的 [minCol, maxCol] 与行内前景段之间的内部间隙（总数严格小于 n）。
            rowValArr = ArrayPool<int>.Shared.Rent(n);
            rowMinCArr = ArrayPool<int>.Shared.Rent(n);
            rowMaxCArr = ArrayPool<int>.Shared.Rent(n);
            gapRowArr = ArrayPool<int>.Shared.Rent(n);
            gapStartArr = ArrayPool<int>.Shared.Rent(n);
            gapEndArr = ArrayPool<int>.Shared.Rent(n);
            gapRowIdxArr = ArrayPool<int>.Shared.Rent(n);

            var rows = runs.Rows;
            var starts = runs.ColumnStarts;
            var ends = runs.ColumnEnds;

            int rowCount = 0;
            int gapCount = 0;
            for (int i = 0; i < n;)
            {
                int r = rows[i];
                int minC = starts[i];
                int prevEnd = ends[i];
                i++;
                while (i < n && rows[i] == r)
                {
                    if (starts[i] > prevEnd + 1)
                    {
                        gapRowArr[gapCount] = r;
                        gapStartArr[gapCount] = prevEnd + 1;
                        gapEndArr[gapCount] = starts[i] - 1;
                        gapRowIdxArr[gapCount] = rowCount;
                        gapCount++;
                    }
                    prevEnd = ends[i];
                    i++;
                }

                rowValArr[rowCount] = r;
                rowMinCArr[rowCount] = minC;
                rowMaxCArr[rowCount] = prevEnd;
                rowCount++;
            }

            if (gapCount == 0)
                return new RegionTopologySummary(connectNum, 0, 0);

            gapParentArr = ArrayPool<int>.Shared.Rent(gapCount);
            gapTouchArr = ArrayPool<byte>.Shared.Rent(gapCount);
            gapAreaArr = ArrayPool<long>.Shared.Rent(gapCount);
            ref int gp = ref MemoryMarshal.GetArrayDataReference(gapParentArr);

            // 对内部间隙执行 4 邻域（margin = 0）相邻行双指针并查集，并标记触达外部背景的间隙。
            int previous = 0, rowStart = 0;
            for (int g = 0; g < gapCount; g++)
            {
                if ((g & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                Unsafe.Add(ref gp, g) = g;

                int r = gapRowArr[g];
                int gStart = gapStartArr[g];
                int gEnd = gapEndArr[g];
                int rIdx = gapRowIdxArr[g];

                bool touchesExternal =
                    rIdx == 0 ||
                    rowValArr[rIdx - 1] != r - 1 ||
                    gStart < rowMinCArr[rIdx - 1] ||
                    gEnd > rowMaxCArr[rIdx - 1] ||
                    rIdx == rowCount - 1 ||
                    rowValArr[rIdx + 1] != r + 1 ||
                    gStart < rowMinCArr[rIdx + 1] ||
                    gEnd > rowMaxCArr[rIdx + 1];

                gapTouchArr[g] = touchesExternal ? (byte)1 : (byte)0;
                gapAreaArr[g] = 0;

                if (r != gapRowArr[rowStart])
                {
                    previous = (long)gapRowArr[rowStart] + 1 == r ? rowStart : g;
                    rowStart = g;
                }

                while (previous < rowStart && gapEndArr[previous] < gStart) previous++;

                int rootG = g;
                for (int j = previous; j < rowStart && gapStartArr[j] <= gEnd; j++)
                {
                    int rootJ = FindMinRoot(ref gp, j);
                    if (rootJ != rootG)
                    {
                        if (rootJ < rootG)
                        {
                            Unsafe.Add(ref gp, rootG) = rootJ;
                            rootG = rootJ;
                        }
                        else
                        {
                            Unsafe.Add(ref gp, rootJ) = rootG;
                        }
                    }
                }
            }

            // 正向展平：把外边界标记与间隙面积汇总到每个连通分量的最小根上。
            for (int g = 0; g < gapCount; g++)
            {
                int p = Unsafe.Add(ref gp, g);
                int root = p == g ? g : Unsafe.Add(ref gp, p);
                Unsafe.Add(ref gp, g) = root;
                if (gapTouchArr[g] != 0) gapTouchArr[root] = 1;
                gapAreaArr[root] += (long)gapEndArr[g] - gapStartArr[g] + 1;
            }

            int holesNum = 0;
            long areaHoles = 0;
            for (int g = 0; g < gapCount; g++)
            {
                if (Unsafe.Add(ref gp, g) == g && gapTouchArr[g] == 0)
                {
                    holesNum++;
                    areaHoles += gapAreaArr[g];
                }
            }

            return new RegionTopologySummary(connectNum, holesNum, areaHoles);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(parentsArr);
            if (rowValArr is not null) ArrayPool<int>.Shared.Return(rowValArr);
            if (rowMinCArr is not null) ArrayPool<int>.Shared.Return(rowMinCArr);
            if (rowMaxCArr is not null) ArrayPool<int>.Shared.Return(rowMaxCArr);
            if (gapRowArr is not null) ArrayPool<int>.Shared.Return(gapRowArr);
            if (gapStartArr is not null) ArrayPool<int>.Shared.Return(gapStartArr);
            if (gapEndArr is not null) ArrayPool<int>.Shared.Return(gapEndArr);
            if (gapRowIdxArr is not null) ArrayPool<int>.Shared.Return(gapRowIdxArr);
            if (gapParentArr is not null) ArrayPool<int>.Shared.Return(gapParentArr);
            if (gapTouchArr is not null) ArrayPool<byte>.Shared.Return(gapTouchArr);
            if (gapAreaArr is not null) ArrayPool<long>.Shared.Return(gapAreaArr);
        }
    }

    /// <summary>
    /// O(R) 零分配求区域内部距离重心 (<paramref name="centerX"/>, <paramref name="centerY"/>) 最近的像素坐标
    /// （距离并列时优先更靠上、再更靠左，保证确定性且 100% 落在区域内）。
    /// </summary>
    public static IntPoint ComputeInnerCenter(ImageRuns runs, double centerX, double centerY)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (runs.Count == 0) throw new ArgumentException("空行程没有内部中心点。", nameof(runs));

        var rows = runs.Rows;
        var starts = runs.ColumnStarts;
        var ends = runs.ColumnEnds;
        int n = runs.Count;
        int roundedCol = RoundHalfUp(centerX);

        double bestDistSq = double.PositiveInfinity;
        int bestRow = rows[0], bestCol = starts[0];
        for (int i = 0; i < n; i++)
        {
            int r = rows[i];
            int c1 = starts[i], c2 = ends[i];
            int col = roundedCol < c1 ? c1 : (roundedCol > c2 ? c2 : roundedCol);
            double dr = r - centerY;
            double dc = col - centerX;
            double dSq = dr * dr + dc * dc;
            if (dSq < bestDistSq - 1e-12 ||
                (Math.Abs(dSq - bestDistSq) <= 1e-12 && (r < bestRow || (r == bestRow && col < bestCol))))
            {
                bestDistSq = dSq;
                bestRow = r;
                bestCol = col;
            }
        }

        return new IntPoint(bestCol, bestRow);
    }

    /// <summary>O(Height) 构造轴对齐实心矩形的规范化行程。</summary>
    public static ImageRuns CreateRectangle1(RegionBounds bounds)
    {
        if (bounds.IsEmpty) return ImageRuns.Empty;
        int h = bounds.Height;
        int top = bounds.Top, left = bounds.Left, right = bounds.Right;
        var outRows = GC.AllocateUninitializedArray<int>(h);
        var outStarts = GC.AllocateUninitializedArray<int>(h);
        var outEnds = GC.AllocateUninitializedArray<int>(h);
        for (int i = 0; i < h; i++)
        {
            outRows[i] = top + i;
            outStarts[i] = left;
            outEnds[i] = right;
        }
        return ImageRuns.FromOwnedArrays(outRows, outStarts, outEnds);
    }

    /// <summary>
    /// O(Height) 半平面交扫描线光栅化旋转矩形（中心 (column, row)，主轴角 phi ∈ [−π/2, π/2) 逆时针为正，半长 length1/length2）。
    /// 像素中心满足 |u| ≤ length1 且 |v| ≤ length2，保证完整覆盖旋转矩形内部像素且不分配掩膜。
    /// </summary>
    public static ImageRuns CreateRectangle2(double row, double column, double phi, double length1, double length2)
    {
        if (!double.IsFinite(row) || !double.IsFinite(column) || !double.IsFinite(phi) || length1 < 0 || length2 < 0)
            return ImageRuns.Empty;

        const double eps = 1e-7;
        if (length1 <= eps && length2 <= eps)
            return SinglePixel(RoundHalfUp(row), RoundHalfUp(column));

        double cos = Math.Cos(phi);
        double sin = Math.Sin(phi);
        // 轴对齐快速路径（φ ≈ 0 或 ±π/2）。
        if (Math.Abs(sin) <= 1e-12)
        {
            int r1 = (int)Math.Ceiling(row - length2 - eps);
            int r2 = (int)Math.Floor(row + length2 + eps);
            int c1 = (int)Math.Ceiling(column - length1 - eps);
            int c2 = (int)Math.Floor(column + length1 + eps);
            return r1 <= r2 && c1 <= c2
                ? CreateRectangle1(RegionBounds.FromInclusive(r1, c1, r2, c2))
                : SinglePixel(RoundHalfUp(row), RoundHalfUp(column));
        }
        if (Math.Abs(cos) <= 1e-12)
        {
            int r1 = (int)Math.Ceiling(row - length1 - eps);
            int r2 = (int)Math.Floor(row + length1 + eps);
            int c1 = (int)Math.Ceiling(column - length2 - eps);
            int c2 = (int)Math.Floor(column + length2 + eps);
            return r1 <= r2 && c1 <= c2
                ? CreateRectangle1(RegionBounds.FromInclusive(r1, c1, r2, c2))
                : SinglePixel(RoundHalfUp(row), RoundHalfUp(column));
        }

        // 极细线段退化路径：直接按端点逐行插值四舍五入，保证不出现空行断裂。
        if (length2 < 1e-6)
        {
            double x0 = column - length1 * cos, y0 = row + length1 * sin;
            double x1 = column + length1 * cos, y1 = row - length1 * sin;
            return RasterizeSegment(x0, y0, x1, y1);
        }

        // u = (c - column)*ux + (r - row)*uy，v = (c - column)*vx + (r - row)*vy。
        double ux = cos, uy = -sin;
        double vx = sin, vy = cos;
        double lim1 = length1 + eps;
        double lim2 = length2 + eps;
        double halfSpanY = Math.Abs(uy) * length1 + Math.Abs(vy) * length2;
        int rMin = (int)Math.Ceiling(row - halfSpanY - eps);
        int rMax = (int)Math.Floor(row + halfSpanY + eps);
        if (rMin > rMax)
            return SinglePixel(RoundHalfUp(row), RoundHalfUp(column));

        var builder = new RunsBuilder(rMax - rMin + 1);
        for (int r = rMin; r <= rMax; r++)
        {
            double dy = r - row;
            double lo = double.NegativeInfinity;
            double hi = double.PositiveInfinity;

            // |dx * ux + dy * uy| <= lim1
            ClampLinearBand(ux, dy * uy, lim1, ref lo, ref hi);
            // |dx * vx + dy * vy| <= lim2
            ClampLinearBand(vx, dy * vy, lim2, ref lo, ref hi);

            if (lo <= hi)
            {
                int c1 = (int)Math.Ceiling(column + lo - 1e-12);
                int c2 = (int)Math.Floor(column + hi + 1e-12);
                if (c1 <= c2)
                    builder.Add(r, c1, c2);
            }
        }

        var result = builder.Build();
        return result.Count > 0 ? result : SinglePixel(RoundHalfUp(row), RoundHalfUp(column));
    }

    /// <summary>
    /// O(Height) 二次不等式解析扫描线光栅化椭圆（中心 (column, row)，长轴角 phi，长/短半轴 ra/rb）。
    /// </summary>
    public static ImageRuns CreateEllipse(double row, double column, double phi, double ra, double rb)
    {
        if (!double.IsFinite(row) || !double.IsFinite(column) || !double.IsFinite(phi) || ra < 0 || rb < 0)
            return ImageRuns.Empty;

        const double eps = 1e-9;
        if (ra <= eps)
            return SinglePixel(RoundHalfUp(row), RoundHalfUp(column));
        if (rb <= eps)
        {
            double cos = Math.Cos(phi), sin = Math.Sin(phi);
            return RasterizeSegment(column - ra * cos, row + ra * sin, column + ra * cos, row - ra * sin);
        }

        double cosP = Math.Cos(phi);
        double sinP = Math.Sin(phi);
        double invRa2 = 1.0 / (ra * ra);
        double invRb2 = 1.0 / (rb * rb);

        // u = dx*cosP - dy*sinP, v = dx*sinP + dy*cosP => A*dx^2 + 2*B(dy)*dx + C(dy) <= 1
        // 精确化简判别式：Δ = A - dy^2 / (ra^2 * rb^2)
        double a = cosP * cosP * invRa2 + sinP * sinP * invRb2;
        double bCoef = sinP * cosP * (invRb2 - invRa2);
        double invProduct = invRa2 * invRb2;
        double invA = 1.0 / a;
        double dyMax = Math.Sqrt(a * (ra * ra) * (rb * rb));

        int rMin = (int)Math.Ceiling(row - dyMax - eps);
        int rMax = (int)Math.Floor(row + dyMax + eps);
        if (rMin > rMax)
            return SinglePixel(RoundHalfUp(row), RoundHalfUp(column));

        var builder = new RunsBuilder(rMax - rMin + 1);
        for (int r = rMin; r <= rMax; r++)
        {
            double dy = r - row;
            double disc = a - dy * dy * invProduct;
            if (disc < -1e-12) continue;
            double sqrtDisc = disc > 0.0 ? Math.Sqrt(disc) : 0.0;
            double b = bCoef * dy;
            double dx1 = (-b - sqrtDisc) * invA;
            double dx2 = (-b + sqrtDisc) * invA;
            int c1 = (int)Math.Ceiling(column + dx1 - 1e-9);
            int c2 = (int)Math.Floor(column + dx2 + 1e-9);
            if (c1 <= c2)
                builder.Add(r, c1, c2);
        }

        var result = builder.Build();
        return result.Count > 0 ? result : SinglePixel(RoundHalfUp(row), RoundHalfUp(column));
    }

    /// <summary>
    /// O(Radius) 解析扫描线光栅化圆盘：包含所有满足 (r - row)² + (c - column)² ≤ radius² 的整数像素中心。
    /// </summary>
    public static ImageRuns CreateCircle(double row, double column, double radius)
    {
        if (!double.IsFinite(row) || !double.IsFinite(column) || radius < 0)
            return ImageRuns.Empty;

        const double eps = 1e-9;
        if (radius <= eps)
            return SinglePixel(RoundHalfUp(row), RoundHalfUp(column));

        double rSq = radius * radius;
        int rMin = (int)Math.Ceiling(row - radius - eps);
        int rMax = (int)Math.Floor(row + radius + eps);
        if (rMin > rMax)
            return SinglePixel(RoundHalfUp(row), RoundHalfUp(column));

        var builder = new RunsBuilder(rMax - rMin + 1);
        for (int r = rMin; r <= rMax; r++)
        {
            double dy = r - row;
            double rem = rSq - dy * dy;
            if (rem < -1e-9) continue;
            double dx = rem > 0.0 ? Math.Sqrt(rem) : 0.0;
            int c1 = (int)Math.Ceiling(column - dx - 1e-9);
            int c2 = (int)Math.Floor(column + dx + 1e-9);
            if (c1 <= c2)
                builder.Add(r, c1, c2);
        }

        var result = builder.Build();
        return result.Count > 0 ? result : SinglePixel(RoundHalfUp(row), RoundHalfUp(column));
    }

    private static ImageRuns SinglePixel(int row, int col)
        => ImageRuns.FromOwnedArrays([row], [col], [col]);

    private static ImageRuns RasterizeSegment(double x0, double y0, double x1, double y1)
    {
        if (y0 > y1) { (x0, x1) = (x1, x0); (y0, y1) = (y1, y0); }
        int rMin = RoundHalfUp(y0);
        int rMax = RoundHalfUp(y1);
        if (rMin == rMax)
        {
            int c1 = RoundHalfUp(Math.Min(x0, x1));
            int c2 = RoundHalfUp(Math.Max(x0, x1));
            return ImageRuns.FromOwnedArrays([rMin], [c1], [c2]);
        }

        int len = rMax - rMin + 1;
        var outRows = GC.AllocateUninitializedArray<int>(len);
        var outStarts = GC.AllocateUninitializedArray<int>(len);
        var outEnds = GC.AllocateUninitializedArray<int>(len);
        double invDy = 1.0 / (y1 - y0);
        for (int i = 0; i < len; i++)
        {
            int r = rMin + i;
            double t = Math.Clamp((r - y0) * invDy, 0.0, 1.0);
            int c = RoundHalfUp(x0 + (x1 - x0) * t);
            outRows[i] = r;
            outStarts[i] = c;
            outEnds[i] = c;
        }
        return ImageRuns.FromOwnedArrays(outRows, outStarts, outEnds);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ClampLinearBand(double a, double offset, double limit, ref double lo, ref double hi)
    {
        if (Math.Abs(a) < 1e-15)
        {
            if (Math.Abs(offset) > limit) { lo = 1.0; hi = -1.0; }
            return;
        }
        double v1 = (-limit - offset) / a;
        double v2 = (limit - offset) / a;
        if (v1 > v2) (v1, v2) = (v2, v1);
        if (v1 > lo) lo = v1;
        if (v2 < hi) hi = v2;
    }

    private static int UnionRunsAndCount(ImageRuns runs, int[] parentsArr, int margin, CancellationToken cancellationToken)
    {
        int n = runs.Count;
        ref int parents = ref MemoryMarshal.GetArrayDataReference(parentsArr);
        ref int rowRef = ref MemoryMarshal.GetReference(runs.Rows);
        ref int startRef = ref MemoryMarshal.GetReference(runs.ColumnStarts);
        ref int endRef = ref MemoryMarshal.GetReference(runs.ColumnEnds);

        int previous = 0, rowStart = 0;
        for (int i = 0; i < n; i++)
        {
            if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
            Unsafe.Add(ref parents, i) = i;
            int curRow = Unsafe.Add(ref rowRef, i);
            if (curRow != Unsafe.Add(ref rowRef, rowStart))
            {
                previous = (long)Unsafe.Add(ref rowRef, rowStart) + 1 == curRow ? rowStart : i;
                rowStart = i;
            }

            long left = (long)Unsafe.Add(ref startRef, i) - margin;
            long right = (long)Unsafe.Add(ref endRef, i) + margin;
            while (previous < rowStart && Unsafe.Add(ref endRef, previous) < left) previous++;

            int rootI = i;
            for (int j = previous; j < rowStart && Unsafe.Add(ref startRef, j) <= right; j++)
            {
                int rootJ = FindMinRoot(ref parents, j);
                if (rootJ != rootI)
                {
                    if (rootJ < rootI)
                    {
                        Unsafe.Add(ref parents, rootI) = rootJ;
                        rootI = rootJ;
                    }
                    else
                    {
                        Unsafe.Add(ref parents, rootJ) = rootI;
                    }
                }
            }
        }

        int count = 0;
        for (int i = 0; i < n; i++)
        {
            if (Unsafe.Add(ref parents, i) == i) count++;
        }
        return count;
    }

    private static void FindHullChainEndpoints(
        ReadOnlySpan<IntPoint> hull,
        out int minY,
        out int maxY,
        out int topLeft,
        out int topRight,
        out int botLeft,
        out int botRight,
        out int leftStep,
        out int rightStep)
    {
        int h = hull.Length;
        minY = hull[0].Y;
        maxY = hull[0].Y;
        for (int i = 1; i < h; i++)
        {
            int y = hull[i].Y;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
        }

        topLeft = topRight = botLeft = botRight = -1;
        for (int i = 0; i < h; i++)
        {
            var p = hull[i];
            if (p.Y == minY)
            {
                if (topLeft < 0 || p.X < hull[topLeft].X) topLeft = i;
                if (topRight < 0 || p.X > hull[topRight].X) topRight = i;
            }
            if (p.Y == maxY)
            {
                if (botLeft < 0 || p.X < hull[botLeft].X) botLeft = i;
                if (botRight < 0 || p.X > hull[botRight].X) botRight = i;
            }
        }

        // ComputeConvexHull 产生图像坐标下叉积 < 0 序（正向沿左链向下）；兼容反向输入的严格凸包。
        long signed = Cross(hull[0], hull[1], hull[2]);
        if (signed <= 0)
        {
            leftStep = 1;
            rightStep = -1;
        }
        else
        {
            leftStep = -1;
            rightStep = 1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int StepIndex(int index, int step, int length)
    {
        int next = index + step;
        if (next >= length) return 0;
        if (next < 0) return length - 1;
        return next;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double InterpolateEdgeX(ReadOnlySpan<IntPoint> hull, int i0, int i1, int endIdx, int y)
    {
        var a = hull[i0];
        if (i0 == endIdx || y == a.Y) return a.X;
        var b = hull[i1];
        if (y == b.Y || b.Y == a.Y) return b.X;
        return a.X + (double)(b.X - a.X) * (y - a.Y) / (b.Y - a.Y);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long DistSq(IntPoint a, IntPoint b)
    {
        long dx = (long)a.X - b.X;
        long dy = (long)a.Y - b.Y;
        return dx * dx + dy * dy;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RoundHalfUp(double value) => (int)Math.Floor(value + 0.5);
}
