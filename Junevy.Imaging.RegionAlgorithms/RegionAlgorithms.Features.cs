using System.Buffers;
using System.Runtime.CompilerServices;

using Junevy.Imaging.Region;

namespace Junevy.Imaging.RegionAlgorithms;

/// <summary>区域行程的一阶/二阶中心矩、轴对齐外接框与主轴方向摘要（纯托管、零掩膜）。</summary>
public readonly record struct RegionMomentsSummary(
    double Area,
    double CenterX,
    double CenterY,
    int MinRow,
    int MinColumn,
    int MaxRow,
    int MaxColumn,
    double M20,
    double M02,
    double M11,
    double IA,
    double IB,
    double Ra,
    double Rb,
    double Phi,
    double Anisometry,
    double Orientation,
    double MaxRadiusFromCenter);

/// <summary>像素中心点集的最小面积外接旋转矩形。</summary>
public readonly record struct SmallestRectangle2Result(
    double Row,
    double Column,
    double Phi,
    double Length1,
    double Length2);

/// <summary>像素中心点集的最小外接圆（半径已按契约加 0.5 像素）。</summary>
public readonly record struct SmallestCircleResult(
    double Row,
    double Column,
    double Radius);

/// <summary>在整数像素坐标上计算规范化行程的特征、连通性、形态和几何变换。</summary>
public static partial class RegionAlgorithms
{
    public readonly record struct IntPoint(int X, int Y);

    /// <summary>
    /// 直接从行程闭式计算面积、重心、轴对齐外接框、二阶中心矩（不除以面积）、惯性主轴、各向异性与方向，复杂度 O(R) 零分配。
    /// </summary>
    public static RegionMomentsSummary ComputeMoments(ImageRuns runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (runs.Count == 0)
        {
            return new RegionMomentsSummary(
                0, double.NaN, double.NaN, 0, 0, 0, 0,
                double.NaN, double.NaN, double.NaN, double.NaN, double.NaN,
                double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN);
        }

        var rows = runs.Rows;
        var starts = runs.ColumnStarts;
        var ends = runs.ColumnEnds;
        int n = runs.Count;

        double area = 0, sumR = 0, sumC = 0;
        int minRow = rows[0], maxRow = rows[0], minCol = starts[0], maxCol = ends[0];
        for (int i = 0; i < n; i++)
        {
            int r = rows[i], c1 = starts[i], c2 = ends[i];
            if (r < minRow) minRow = r;
            if (r > maxRow) maxRow = r;
            if (c1 < minCol) minCol = c1;
            if (c2 > maxCol) maxCol = c2;

            double len = (long)c2 - c1 + 1;
            area += len;
            sumR += len * r;
            sumC += len * ((c1 + (double)c2) * 0.5);
        }

        double centerY = sumR / area;
        double centerX = sumC / area;

        // 第二遍以重心为中心累加二阶中心矩（消除大坐标相减误差），同时只检查每段两端点求最远像素中心。
        double m20 = 0, m02 = 0, m11 = 0;
        double maxDistSq = -1.0;
        int farthestCol = minCol;
        for (int i = 0; i < n; i++)
        {
            int r = rows[i], c1 = starts[i], c2 = ends[i];
            double len = (long)c2 - c1 + 1;
            double dr = r - centerY;
            double dcMid = ((c1 + (double)c2) * 0.5) - centerX;
            double dr2 = dr * dr;

            m20 += len * dr2;
            m11 += len * dr * dcMid;
            m02 += len * dcMid * dcMid + len * (len * len - 1.0) / 12.0;

            double dRight = (c2 - centerX) * (c2 - centerX) + dr2;
            if (dRight > maxDistSq + 1e-12 || (Math.Abs(dRight - maxDistSq) <= 1e-12 && c2 >= centerX))
            {
                maxDistSq = dRight;
                farthestCol = c2;
            }
            if (c1 != c2)
            {
                double dLeft = (c1 - centerX) * (c1 - centerX) + dr2;
                if (dLeft > maxDistSq + 1e-12)
                {
                    maxDistSq = dLeft;
                    farthestCol = c1;
                }
            }
        }

        double trace = m20 + m02;
        double diff = m20 - m02;
        double disc = Math.Sqrt(diff * diff + 4.0 * m11 * m11);
        double ia = 0.5 * (trace + disc);
        double ib = Math.Max(0.0, 0.5 * (trace - disc));
        if (ib <= 1e-12 * Math.Max(1.0, ia)) ib = 0.0;

        // 等效椭圆半轴：M_norm = I/A，由椭圆二阶中心矩 M_norm = R^2 / 4 得 R = 2·sqrt(I/A) = sqrt(4·I/A)。
        double ra = Math.Sqrt(4.0 * ia / area);
        double rb = Math.Sqrt(4.0 * ib / area);
        double anisometry = rb > 0.0 ? ra / rb : 0.0;

        double phi;
        double eps = 1e-12 * Math.Max(1.0, trace);
        if (Math.Abs(m02 - m20) <= eps && Math.Abs(m11) <= eps)
        {
            phi = 0.0;
        }
        else
        {
            phi = NormalizeHalfPi(-0.5 * Math.Atan2(2.0 * m11, m02 - m20));
        }

        double orientation = phi;
        if (farthestCol < centerX - 1e-12)
        {
            orientation = orientation >= 0.0 ? orientation - Math.PI : orientation + Math.PI;
        }

        return new RegionMomentsSummary(
            area, centerX, centerY,
            minRow, minCol, maxRow, maxCol,
            m20, m02, m11, ia, ib,
            ra, rb, phi, anisometry, orientation,
            Math.Sqrt(Math.Max(0.0, maxDistSq)));
    }

    /// <summary>
    /// O(R) 线性时间求行程像素中心点集的严格凸包（不排序）：利用行程已按行升序排列的性质，
    /// 仅取每行最左与最右端点分别构筑左链与右链（图像坐标下左链下扫、右链上扫，严格凸拐点叉积 &lt; 0）。
    /// 返回写入 <paramref name="destination"/> 的凸包顶点数。
    /// </summary>
    public static int ComputeConvexHull(ImageRuns runs, Span<IntPoint> destination)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (runs.Count == 0) return 0;
        runs = RegionRunsAlgebra.Normalize(runs);

        var rows = runs.Rows;
        var starts = runs.ColumnStarts;
        var ends = runs.ColumnEnds;
        int n = runs.Count;

        // 提取每个非空行的 (row, minCol, maxCol)。
        var rowY = ArrayPool<int>.Shared.Rent(n);
        var rowMin = ArrayPool<int>.Shared.Rent(n);
        var rowMax = ArrayPool<int>.Shared.Rent(n);
        try
        {
            int k = 0;
            for (int i = 0; i < n;)
            {
                int r = rows[i];
                int minC = starts[i];
                int maxC = ends[i];
                i++;
                while (i < n && rows[i] == r)
                {
                    if (ends[i] > maxC) maxC = ends[i];
                    i++;
                }
                rowY[k] = r;
                rowMin[k] = minC;
                rowMax[k] = maxC;
                k++;
            }

            if (k == 1)
            {
                destination[0] = new IntPoint(rowMin[0], rowY[0]);
                if (rowMax[0] == rowMin[0]) return 1;
                destination[1] = new IntPoint(rowMax[0], rowY[0]);
                return 2;
            }

            // 左链：从顶行到底行（每行取 minCol），保留严格负叉积拐点。
            int h = 0;
            for (int i = 0; i < k; i++)
            {
                var p = new IntPoint(rowMin[i], rowY[i]);
                while (h >= 2 && Cross(destination[h - 2], destination[h - 1], p) >= 0) h--;
                destination[h++] = p;
            }

            // 右链：从底行到顶行（每行取 maxCol），跳过与底行左端点或顶行左端点重合的点。
            int leftCount = h;
            for (int i = k - 1; i >= 0; i--)
            {
                var p = new IntPoint(rowMax[i], rowY[i]);
                if (i == k - 1 && p == destination[h - 1]) continue;
                if (i == 0 && p == destination[0]) break;
                while (h > leftCount && Cross(destination[h - 2], destination[h - 1], p) >= 0) h--;
                destination[h++] = p;
            }

            // 闭合检查：末尾两点与起点若共线或退化则收拢。
            while (h >= 3 && Cross(destination[h - 2], destination[h - 1], destination[0]) >= 0) h--;
            while (h >= 3 && Cross(destination[h - 1], destination[0], destination[1]) >= 0)
            {
                for (int i = 0; i < h - 1; i++) destination[i] = destination[i + 1];
                h--;
            }

            return h;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rowY);
            ArrayPool<int>.Shared.Return(rowMin);
            ArrayPool<int>.Shared.Return(rowMax);
        }
    }

    /// <summary>
    /// 旋转卡壳 O(H) 精确求解凸包像素中心点集的最小面积外接旋转矩形（半长不加 0.5，Length1 &gt;= Length2，Phi ∈ [−π/2, π/2)）。
    /// </summary>
    public static SmallestRectangle2Result ComputeSmallestRectangle2(ReadOnlySpan<IntPoint> hull)
    {
        int h = hull.Length;
        if (h == 0) return new(double.NaN, double.NaN, double.NaN, double.NaN, double.NaN);
        if (h == 1) return new(hull[0].Y, hull[0].X, 0.0, 0.0, 0.0);
        if (h == 2)
        {
            double dx = hull[1].X - hull[0].X;
            double dy = hull[1].Y - hull[0].Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            return new(
                0.5 * (hull[0].Y + hull[1].Y),
                0.5 * (hull[0].X + hull[1].X),
                NormalizeHalfPi(-Math.Atan2(dy, dx)),
                0.5 * len,
                0.0);
        }

        double bestArea = double.PositiveInfinity;
        SmallestRectangle2Result best = default;

        // 四个单调推进的卡壳指针（凸包为严格负叉积序，内法向为 (uy, -ux)）。
        int maxU = 1, maxN = 1, minU = 1;
        for (int i = 0; i < h; i++)
        {
            var p0 = hull[i];
            var p1 = hull[(i + 1) % h];
            double dx = p1.X - p0.X;
            double dy = p1.Y - p0.Y;
            double edgeLen = Math.Sqrt(dx * dx + dy * dy);
            if (edgeLen <= 0.0) continue;

            double ux = dx / edgeLen, uy = dy / edgeLen;
            double nx = uy, ny = -ux;

            if (i == 0)
            {
                maxU = 0; minU = 0; maxN = 0;
                double vMaxU = Dot(hull[0], ux, uy), vMinU = vMaxU, vMaxN = Dot(hull[0], nx, ny);
                for (int j = 1; j < h; j++)
                {
                    double pu = Dot(hull[j], ux, uy);
                    double pn = Dot(hull[j], nx, ny);
                    if (pu > vMaxU) { vMaxU = pu; maxU = j; }
                    if (pu < vMinU) { vMinU = pu; minU = j; }
                    if (pn > vMaxN) { vMaxN = pn; maxN = j; }
                }
            }
            else
            {
                for (int steps = 0; steps < h; steps++)
                {
                    int next = (maxU + 1) % h;
                    if (Dot(hull[next], ux, uy) < Dot(hull[maxU], ux, uy)) break;
                    maxU = next;
                }
                for (int steps = 0; steps < h; steps++)
                {
                    int next = (maxN + 1) % h;
                    if (Dot(hull[next], nx, ny) < Dot(hull[maxN], nx, ny)) break;
                    maxN = next;
                }
                for (int steps = 0; steps < h; steps++)
                {
                    int next = (minU + 1) % h;
                    if (Dot(hull[next], ux, uy) > Dot(hull[minU], ux, uy)) break;
                    minU = next;
                }
            }

            double uMin = Dot(hull[minU], ux, uy);
            double uMax = Dot(hull[maxU], ux, uy);
            double nMin = Dot(p0, nx, ny);
            double nMax = Dot(hull[maxN], nx, ny);
            double wU = Math.Max(0.0, uMax - uMin);
            double wN = Math.Max(0.0, nMax - nMin);
            double area = wU * wN;

            if (area < bestArea)
            {
                bestArea = area;
                double cU = 0.5 * (uMin + uMax);
                double cN = 0.5 * (nMin + nMax);
                double cx = cU * ux + cN * nx;
                double cy = cU * uy + cN * ny;
                double halfU = 0.5 * wU;
                double halfN = 0.5 * wN;
                if (halfU >= halfN)
                {
                    best = new(cy, cx, NormalizeHalfPi(-Math.Atan2(uy, ux)), halfU, halfN);
                }
                else
                {
                    best = new(cy, cx, NormalizeHalfPi(-Math.Atan2(ny, nx)), halfN, halfU);
                }
            }
        }

        return best;
    }

    /// <summary>
    /// 迭代版 Welzl 算法期望 O(H) 求解凸包像素中心点集的最小外接圆（半径按契约加 0.5 像素，双精度无递归）。
    /// </summary>
    public static SmallestCircleResult ComputeSmallestCircle(ReadOnlySpan<IntPoint> hull)
    {
        int h = hull.Length;
        if (h == 0) return new(double.NaN, double.NaN, double.NaN);
        if (h == 1) return new(hull[0].Y, hull[0].X, 0.5);

        var pts = ArrayPool<IntPoint>.Shared.Rent(h);
        try
        {
            hull.CopyTo(pts);
            // 固定种子 Fisher-Yates 洗牌保证期望 O(H) 且结果完全确定。
            uint state = 0x9E3779B9u;
            for (int i = h - 1; i > 0; i--)
            {
                state = state * 1664525u + 1013904223u;
                int j = (int)(state % (uint)(i + 1));
                (pts[i], pts[j]) = (pts[j], pts[i]);
            }

            double cx = pts[0].X, cy = pts[0].Y, rSq = 0.0;
            for (int i = 1; i < h; i++)
            {
                if (InCircle(cx, cy, rSq, pts[i])) continue;
                cx = pts[i].X;
                cy = pts[i].Y;
                rSq = 0.0;
                for (int j = 0; j < i; j++)
                {
                    if (InCircle(cx, cy, rSq, pts[j])) continue;
                    CircleFrom2(pts[i], pts[j], out cx, out cy, out rSq);
                    for (int k = 0; k < j; k++)
                    {
                        if (InCircle(cx, cy, rSq, pts[k])) continue;
                        CircleFrom3(pts[i], pts[j], pts[k], out cx, out cy, out rSq);
                    }
                }
            }

            return new(cy, cx, Math.Sqrt(Math.Max(0.0, rSq)) + 0.5);
        }
        finally
        {
            ArrayPool<IntPoint>.Shared.Return(pts);
        }
    }

    /// <summary>判断已规范化行程是否构成单个实心轴对齐矩形（用于 O(1) 外周长快路径）。</summary>
    public static bool IsSolidRectangle(ImageRuns runs, out int width, out int height)
    {
        int n = runs.Count;
        if (n == 0) { width = height = 0; return false; }
        var rows = runs.Rows;
        var starts = runs.ColumnStarts;
        var ends = runs.ColumnEnds;
        int c1 = starts[0], c2 = ends[0], r0 = rows[0];
        for (int i = 1; i < n; i++)
        {
            if (rows[i] != r0 + i || starts[i] != c1 || ends[i] != c2)
            {
                width = height = 0;
                return false;
            }
        }
        width = c2 - c1 + 1;
        height = n;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Cross(IntPoint o, IntPoint a, IntPoint b)
        => (long)(a.X - o.X) * (b.Y - o.Y) - (long)(a.Y - o.Y) * (b.X - o.X);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double Dot(IntPoint p, double ax, double ay) => p.X * ax + p.Y * ay;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double NormalizeHalfPi(double angle)
    {
        const double halfPi = Math.PI * 0.5;
        while (angle >= halfPi - 1e-15) angle -= Math.PI;
        while (angle < -halfPi) angle += Math.PI;
        return Math.Abs(angle) < 1e-15 ? 0.0 : angle;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool InCircle(double cx, double cy, double rSq, IntPoint p)
    {
        double dx = p.X - cx, dy = p.Y - cy;
        return dx * dx + dy * dy <= rSq + 1e-9 * Math.Max(1.0, rSq);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CircleFrom2(IntPoint a, IntPoint b, out double cx, out double cy, out double rSq)
    {
        cx = 0.5 * (a.X + b.X);
        cy = 0.5 * (a.Y + b.Y);
        double dx = a.X - cx, dy = a.Y - cy;
        rSq = dx * dx + dy * dy;
    }

    private static void CircleFrom3(IntPoint a, IntPoint b, IntPoint c, out double cx, out double cy, out double rSq)
    {
        double ax = a.X, ay = a.Y;
        double bx = b.X, by = b.Y;
        double cx0 = c.X, cy0 = c.Y;
        double d = 2.0 * (ax * (by - cy0) + bx * (cy0 - ay) + cx0 * (ay - by));
        if (Math.Abs(d) < 1e-12)
        {
            // 三点共线退化：取最远两点构成的圆。
            double dAb = (ax - bx) * (ax - bx) + (ay - by) * (ay - by);
            double dAc = (ax - cx0) * (ax - cx0) + (ay - cy0) * (ay - cy0);
            double dBc = (bx - cx0) * (bx - cx0) + (by - cy0) * (by - cy0);
            if (dAb >= dAc && dAb >= dBc) CircleFrom2(a, b, out cx, out cy, out rSq);
            else if (dAc >= dBc) CircleFrom2(a, c, out cx, out cy, out rSq);
            else CircleFrom2(b, c, out cx, out cy, out rSq);
            return;
        }

        double a2 = ax * ax + ay * ay;
        double b2 = bx * bx + by * by;
        double c2 = cx0 * cx0 + cy0 * cy0;
        cx = (a2 * (by - cy0) + b2 * (cy0 - ay) + c2 * (ay - by)) / d;
        cy = (a2 * (cx0 - bx) + b2 * (ax - cx0) + c2 * (bx - ax)) / d;
        double dx = ax - cx, dy = ay - cy;
        rSq = dx * dx + dy * dy;
    }
}
