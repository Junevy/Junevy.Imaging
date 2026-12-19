using Junevy.Imaging.RegionAlgorithms;
using Junevy.Imaging.Region;

namespace Junevy.Imaging.Tests;

using RegionAlgorithms = global::Junevy.Imaging.RegionAlgorithms.RegionAlgorithms;

/// <summary>纯托管行程形状原语测试：最大直径、凸包扫描线光栅化、单调栈内接矩形、纯行程拓扑（连通块/孔/欧拉数）、内部重心点与解析形状构造。</summary>
public sealed class RegionAlgorithmsShapesTests
{
    [Fact]
    public void ComputeMaxDiameter_RectangleDiamondAndDegenerates()
    {
        Assert.Equal(0.0, RegionAlgorithms.ComputeMaxDiameter([]));
        Assert.Equal(0.0, RegionAlgorithms.ComputeMaxDiameter([new(5, 5)]));
        Assert.Equal(5.0, RegionAlgorithms.ComputeMaxDiameter([new(0, 0), new(3, 4)]), precision: 9);

        // 7×3 轴对齐矩形（列 20..26，行 10..12）：最大直径 = sqrt(6^2 + 2^2) = sqrt(40)。
        var rect = ImageRuns.Rectangle(10, 20, 12, 26);
        var buf = new RegionAlgorithms.IntPoint[rect.Count * 2 + 8];
        int h = RegionAlgorithms.ComputeConvexHull(rect, buf);
        Assert.Equal(Math.Sqrt(40.0), RegionAlgorithms.ComputeMaxDiameter(buf.AsSpan(0, h)), precision: 9);

        // 菱形（上下 0..10，左右 2..8）：对角最大距 = max(10, 6) = 10。
        var diamond = new RegionAlgorithms.IntPoint[]
        {
            new(5, 0), new(2, 5), new(5, 10), new(8, 5)
        };
        Assert.Equal(10.0, RegionAlgorithms.ComputeMaxDiameter(diamond), precision: 9);
    }

    [Fact]
    public void ComputeConvexHullRaster_AndArea_ConsistentAcrossPolygons()
    {
        // U 形区域（顶边开口，凹陷 3×2）：凸包应恰好填满整个 5×5 外接框。
        var uShape = new ImageRuns(
            [0, 0, 1, 1, 2, 2, 3, 4],
            [0, 4, 0, 4, 0, 4, 0, 0],
            [0, 4, 0, 4, 0, 4, 4, 4]);
        var buf = new RegionAlgorithms.IntPoint[uShape.Count * 2 + 8];
        int h = RegionAlgorithms.ComputeConvexHull(uShape, buf);
        var hull = buf.AsSpan(0, h);

        var raster = RegionAlgorithms.ComputeConvexHullRaster(hull);
        long area = RegionAlgorithms.ComputeConvexHullRasterArea(hull);
        Assert.Equal(25, area);
        Assert.Equal(25, RegionRunsAlgebra.Area(raster));
        // 原区域必须完全包含于凸包内。
        Assert.Equal(0, RegionRunsAlgebra.Area(RegionRunsAlgebra.Difference(uShape, raster)));

        // 直角三角形：顶单点 (0, 0)，底边 (0, 4)..(4, 4)。
        var tri = new RegionAlgorithms.IntPoint[] { new(0, 0), new(0, 4), new(4, 4) };
        var triRaster = RegionAlgorithms.ComputeConvexHullRaster(tri);
        Assert.Equal(RegionRunsAlgebra.Area(triRaster), RegionAlgorithms.ComputeConvexHullRasterArea(tri));
        Assert.Equal(15, RegionRunsAlgebra.Area(triRaster)); // 1+2+3+4+5

        // 倒三角形：顶边 (0, 0)..(4, 0)，底单点 (2, 4)。
        var invTri = new RegionAlgorithms.IntPoint[] { new(0, 0), new(2, 4), new(4, 0) };
        var invRaster = RegionAlgorithms.ComputeConvexHullRaster(invTri);
        Assert.Equal(RegionRunsAlgebra.Area(invRaster), RegionAlgorithms.ComputeConvexHullRasterArea(invTri));
        Assert.Equal(1 + 2 + 3 + 4 + 5, RegionRunsAlgebra.Area(invRaster)); // 行 0:[0..4](5), 1:[1..4]? xL=0.5->1, xR=3.5->4 => 4, 2:[1..3](3), 3:[2..3](2), 4:[2..2](1) = 15

        // 反向绕序的凸包也应得出完全一致的结果。
        var revTri = new RegionAlgorithms.IntPoint[] { new(4, 4), new(0, 4), new(0, 0) };
        var revRaster = RegionAlgorithms.ComputeConvexHullRaster(revTri);
        Assert.Equal(triRaster.Rows.ToArray(), revRaster.Rows.ToArray());
        Assert.Equal(triRaster.ColumnStarts.ToArray(), revRaster.ColumnStarts.ToArray());
        Assert.Equal(triRaster.ColumnEnds.ToArray(), revRaster.ColumnEnds.ToArray());
    }

    [Fact]
    public void ComputeInnerRectangle1_HandlesSolidLShapeHoleAndTieBreak()
    {
        // 实心矩形 O(1) 快路径。
        var solid = ImageRuns.Rectangle(3, 5, 8, 12);
        Assert.Equal(RegionBounds.FromInclusive(3, 5, 8, 12), RegionAlgorithms.ComputeInnerRectangle1(solid));

        // L 形：左竖柱 6×2（面积 12，宽 2 高 6） + 底横条 2×6（面积 12，宽 6 高 2）→ 同面积取更宽的底横条。
        var lShape = RegionRunsAlgebra.Union(
            ImageRuns.Rectangle(0, 0, 5, 1),
            ImageRuns.Rectangle(4, 0, 5, 5));
        var bestL = RegionAlgorithms.ComputeInnerRectangle1(lShape);
        Assert.Equal(RegionBounds.FromInclusive(4, 0, 5, 5), bestL);
        Assert.Equal(0, RegionRunsAlgebra.Area(RegionRunsAlgebra.Difference(RegionAlgorithms.CreateRectangle1(bestL), lShape)));

        // 7×7 中心挖 1 像素 (3,3)：四条最大内接矩形都是 7×3（面积 21，上 0..2 / 下 4..6）与 3×7（面积 21），
        // 同面积更宽优先（宽 7）→ 更靠上优先（行 0..2）。
        var holed = RegionRunsAlgebra.Difference(
            ImageRuns.Rectangle(0, 0, 6, 6),
            ImageRuns.Rectangle(3, 3, 3, 3));
        var bestH = RegionAlgorithms.ComputeInnerRectangle1(holed);
        Assert.Equal(RegionBounds.FromInclusive(0, 0, 2, 6), bestH);
        Assert.Equal(0, RegionRunsAlgebra.Area(RegionRunsAlgebra.Difference(RegionAlgorithms.CreateRectangle1(bestH), holed)));
    }

    [Fact]
    public void ComputeTopology_AccuratelyCountsComponentsHolesAndEulerNumber()
    {
        // 1. 实心方块：1 连通块、0 孔、欧拉数 1。
        var solid = RegionAlgorithms.ComputeTopology(ImageRuns.Rectangle(0, 0, 4, 4));
        Assert.Equal(new RegionTopologySummary(1, 0, 0), solid);
        Assert.Equal(1, solid.EulerNumber);

        // 2. 空心矩形 4×5（行 0..3，列 0..4，内孔行 1..2 列 1..3，面积 6）。
        var frame = RegionRunsAlgebra.Difference(
            ImageRuns.Rectangle(0, 0, 3, 4),
            ImageRuns.Rectangle(1, 1, 2, 3));
        var tFrame = RegionAlgorithms.ComputeTopology(frame);
        Assert.Equal(new RegionTopologySummary(1, 1, 6), tFrame);
        Assert.Equal(0, tFrame.EulerNumber);

        // 3. 顶边开口 U 形：不是封闭孔。
        var uShape = new ImageRuns(
            [0, 0, 1, 1, 2],
            [0, 4, 0, 4, 0],
            [0, 4, 0, 4, 4]);
        Assert.Equal(new RegionTopologySummary(1, 0, 0), RegionAlgorithms.ComputeTopology(uShape));

        // 4. 侧边楼梯开口（行 2 右侧断开）：不是封闭孔。
        var leaky = new ImageRuns(
            [0, 1, 1, 2, 3],
            [0, 0, 4, 0, 0],
            [4, 0, 4, 1, 4]);
        Assert.Equal(new RegionTopologySummary(1, 0, 0), RegionAlgorithms.ComputeTopology(leaky));

        // 5. 8 连通对角围成 4 邻域孔：行 0:[1..3]，行 1:[0..0],[4..4]，行 2:[1..3]。
        var diagRing = new ImageRuns(
            [0, 1, 1, 2],
            [1, 0, 4, 1],
            [3, 0, 4, 3]);
        Assert.Equal(new RegionTopologySummary(1, 1, 3), RegionAlgorithms.ComputeTopology(diagRing));

        // 6. 孔中有岛、岛中再挖单像素孔：2 个连通块、2 个孔、孔总面积 16 + 1 = 17、欧拉数 0。
        var outer = RegionRunsAlgebra.Difference(
            ImageRuns.Rectangle(0, 0, 6, 6),
            ImageRuns.Rectangle(1, 1, 5, 5));
        var islandWithHole = RegionRunsAlgebra.Difference(
            ImageRuns.Rectangle(2, 2, 4, 4),
            ImageRuns.Rectangle(3, 3, 3, 3));
        var nested = RegionRunsAlgebra.Union(outer, islandWithHole);
        var tNested = RegionAlgorithms.ComputeTopology(nested);
        Assert.Equal(new RegionTopologySummary(2, 2, 17), tNested);
        Assert.Equal(0, tNested.EulerNumber);
        Assert.Equal(2, RegionAlgorithms.CountConnectedComponents(nested));
    }

    [Fact]
    public void ComputeInnerCenter_AlwaysFallsInsideRegion()
    {
        // 空心 5×5 方环，重心 (2, 2) 落空，最近内部像素为四邻域之一 (1, 2)（更靠上优先）。
        var ring = RegionRunsAlgebra.Difference(
            ImageRuns.Rectangle(0, 0, 4, 4),
            ImageRuns.Rectangle(1, 1, 3, 3));
        var m = RegionAlgorithms.ComputeMoments(ring);
        var pt = RegionAlgorithms.ComputeInnerCenter(ring, m.CenterX, m.CenterY);

        var single = ImageRuns.Rectangle(pt.Y, pt.X, pt.Y, pt.X);
        Assert.Equal(1, RegionRunsAlgebra.Area(RegionRunsAlgebra.Intersect(single, ring)));
        Assert.Equal(new RegionAlgorithms.IntPoint(2, 0), pt);
    }

    [Fact]
    public void CreateShapes_CircleEllipseRectangle2AreCanonicalAndAccurate()
    {
        var circle = RegionAlgorithms.CreateCircle(20.0, 30.0, 10.0);
        var mCircle = RegionAlgorithms.ComputeMoments(circle);
        Assert.Equal(30.0, mCircle.CenterX, precision: 6);
        Assert.Equal(20.0, mCircle.CenterY, precision: 6);
        Assert.InRange(mCircle.Area, 305.0, 325.0); // π * 10^2 ≈ 314.16
        Assert.InRange(mCircle.Ra, 9.7, 10.3);
        Assert.InRange(mCircle.Rb, 9.7, 10.3);

        var ellipse = RegionAlgorithms.CreateEllipse(50.0, 60.0, Math.PI / 6.0, 18.0, 8.0);
        var mEllipse = RegionAlgorithms.ComputeMoments(ellipse);
        Assert.Equal(60.0, mEllipse.CenterX, precision: 1);
        Assert.Equal(50.0, mEllipse.CenterY, precision: 1);
        Assert.InRange(mEllipse.Area, Math.PI * 18.0 * 8.0 * 0.95, Math.PI * 18.0 * 8.0 * 1.05);
        Assert.Equal(Math.PI / 6.0, mEllipse.Phi, precision: 1);

        var rect2 = RegionAlgorithms.CreateRectangle2(40.0, 50.0, -Math.PI / 4.0, 12.0, 5.0);
        var mRect = RegionAlgorithms.ComputeMoments(rect2);
        Assert.Equal(50.0, mRect.CenterX, precision: 1);
        Assert.Equal(40.0, mRect.CenterY, precision: 1);
        Assert.Equal(-Math.PI / 4.0, mRect.Phi, precision: 1);
    }
}
