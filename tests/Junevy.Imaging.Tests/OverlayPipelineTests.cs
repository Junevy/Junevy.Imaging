using Junevy.Imaging.Annotation;
using Junevy.Imaging.Editing;
using Junevy.Imaging.Region;
using Junevy.Imaging.ROI;
using Xunit;

namespace Junevy.Imaging.Tests;

public class OverlayPipelineTests
{
    private sealed record Triangle : CustomRoiGeometry
    {
        public override IReadOnlyList<(double X, double Y)> Outline => [(0, 0), (4, 0), (0, 4)];
        public override ImageRuns Rasterize(int width, int height, CancellationToken token = default)
            => new([0,1,2,3,4], [0,0,0,0,0], [4,3,2,1,0]);
    }

    [Fact]
    public void AdjacentObjects_RespectExplicitConflictsAndAvoidBothPinnedChannels()
    {
        var palette = OverlayPalette.RegionObjects;
        var fixedStyle = new OverlayStyle(Stroke: palette[2], Fill: palette[3], FillOpacity: 100);
        var styles = new OverlayStyles { Region = new(FillOpacity: 100),
            RegionObjects = new Dictionary<int, OverlayStyle> { [0] = fixedStyle, [1] = fixedStyle } };
        var one = ImageRuns.Rectangle(2, 2, 4, 4);
        var items = new List<ImageAnnotation>();
        styles.AppendRegions([one, one, one], items);
        Assert.Equal(items[0].Color, items[2].Color);
        Assert.Equal(items[1].Color, items[3].Color);
        Assert.Equal(items[4].Color, items[5].Color);
        Assert.NotEqual(palette[2], items[4].Color);
        Assert.NotEqual(palette[3], items[4].Color);
        Assert.Throws<OperationCanceledException>(() => RegionOutline.Outline(one, 50, new CancellationToken(true)));
    }

    [Fact]
    public void FrozenStyles_IgnoreLaterDictionaryEdits()
    {
        var values = new Dictionary<int, OverlayStyle> { [1] = new(LineWidth: 3) };
        var styles = new OverlayStyles { RegionObjects = values };
        values.Clear();
        Assert.Equal(3, styles.ForRegion(1)!.LineWidth);
        Assert.Throws<ArgumentOutOfRangeException>(() => styles.ForRegion(1)! with { LineWidth = 0 });
    }

    [Fact]
    public void RegularPolygons_MatchPixelCenterParityAcrossRotations()
    {
        // 独立射线法逐像素检查三角形、凹星形和六边形，非整数中心避免边界歧义。
        foreach (var sides in new[] { 3, 5, 6 })
        for (int angle = 0; angle < 10; angle++)
        {
            var p = PolygonGeometry.Regular(14.13, 12.32, 17.87, sides, angle * .37, sides == 5 ? 7.13 : null);
            var runs = p.Rasterize(31, 25);
            var pixels = new bool[25, 31];
            for (int i = 0; i < runs.Count; i++)
                for (int x = runs.ColumnStarts[i]; x <= runs.ColumnEnds[i]; x++)
                    pixels[runs.Rows[i], x] = true;
            for (int y = 0; y < 25; y++)
            for (int x = 0; x < 31; x++)
            {
                bool inside = false;
                var a = p.Vertices[^1];
                foreach (var b in p.Vertices)
                {
                    if ((a.Y > y) != (b.Y > y) && x < a.X + (b.X - a.X) * (y - a.Y) / (b.Y - a.Y))
                        inside = !inside;
                    a = b;
                }
                Assert.Equal(inside, pixels[y, x]);
            }
        }
    }

    [Fact]
    public void InjectedTriangle_IncludesEdgesAndParticipatesInSubtraction()
    {
        var objects = new EditorObject[] {
            new(Guid.NewGuid(), "三角", new Triangle()),
            new(Guid.NewGuid(), "扣除", new RectangleGeometry(1, 1, 2, 2))
        };
        var rois = EditorRegionEvaluator.BuildRoiSet(objects, o => o.Id == objects[1].Id ? RoiPurpose.Reject : RoiPurpose.Adopt);
        var runs = RegionRunsAlgebra.SearchArea(6, 6, null, rois, default)!;
        Assert.Equal(new[] { 0, 1, 1, 2, 3, 4 }, runs.Rows.ToArray());
        Assert.Equal(new[] { 4, 0, 3, 0, 1, 0 }, runs.ColumnEnds.ToArray());
        Assert.Equal(4, RoiAnnotationBuilder.SampleContour(rois[0].Geometry)!.Points.Count);
    }

    [Fact]
    public void ConcavePolygon_ClipsAndProducesSeparateSpans()
    {
        var polygon = new PolygonGeometry([(-2,-1),(8,-1),(8,6),(6,6),(6,2),(2,2),(2,6),(-2,6)]);
        var runs = polygon.Rasterize(8, 4);
        Assert.Equal(new[] { 0, 1, 2, 3, 3 }, runs.Rows.ToArray());
        Assert.Equal(new[] { 7, 7, 7, 2, 7 }, runs.ColumnEnds.ToArray());
        Assert.Equal(6, runs.ColumnStarts[4]);
        Assert.Throws<OperationCanceledException>(() => polygon.Rasterize(8, 4, new CancellationToken(true)));
    }

    [Fact]
    public async Task RegionStyles_KeepAdjacentColorsAndOverrideOnlyRequestedChannel()
    {
        using var region = ManagedRegion.FromObjects([ImageRuns.Rectangle(0,0,6,6), ImageRuns.Rectangle(0,7,6,13)]);
        var blue = new AnnotationColor(0,0,255);
        var styles = new OverlayStyles { Region = new OverlayStyle(FillOpacity: 90),
            RegionObjects = new Dictionary<int, OverlayStyle> { [1] = new(Fill: blue, FillOpacity: 80) } };
        var set = await styles.BuildAnnotationsAsync(14, 7, null, [region]);
        var items = set.Items.Cast<FilledAnnotation>().ToArray();
        Assert.Equal(4, items.Length);
        Assert.Equal(90, items[0].Opacity);
        Assert.Equal(items[0].Color, items[1].Color);
        Assert.Equal(blue, items[2].Color);
        Assert.NotEqual(items[1].Color, items[3].Color);
    }

    [Fact]
    public void SceneLevelRegionStyle_PinnedStrokeAvoidedByAdjacentAutomaticFill()
    {
        var palette = OverlayPalette.RegionObjects;
        // 仅设置场景级默认样式：固定描边为调色板色 0，填充保持自动分色。
        var styles = new OverlayStyles
        {
            Region = new OverlayStyle(Stroke: palette[0], Fill: null, StrokeOpacity: 255, FillOpacity: 100)
        };
        var objects = new[] { ImageRuns.Rectangle(2, 2, 8, 8), ImageRuns.Rectangle(2, 9, 8, 15) };
        var colors = styles.AssignRegionColors(objects);
        Assert.NotEqual(0, colors[0]);
        Assert.NotEqual(0, colors[1]);
        Assert.NotEqual(colors[0], colors[1]);

        // 两个可见通道均已固定时直接早退返回零色号，实际解析仍保留显式颜色。
        var fullFixed = new OverlayStyles
        {
            Region = new OverlayStyle(Stroke: palette[2], Fill: palette[3], StrokeOpacity: 255, FillOpacity: 90)
        };
        Assert.Equal(new[] { 0, 0 }, fullFixed.AssignRegionColors(objects));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConcaveNotch_NearHorizontalEdgePreservesParity(bool reverse)
    {
        (double X, double Y)[] points = [(2,2), (7,2), (7,5 + 8e-10), (10,5 + 1.3e-9),
            (10,2), (15,2), (15,9), (2,9)];
        if (reverse) Array.Reverse(points);
        var runs = new PolygonGeometry(points).Rasterize(20, 12);
        var i = runs.Rows.IndexOf(5);
        Assert.True(i >= 0);
        Assert.Equal(2, runs.ColumnStarts[i]);
        Assert.Equal(15, runs.ColumnEnds[i]);
    }

    [Theory]
    [InlineData(1, int.MaxValue - 1)]
    [InlineData(1, int.MinValue + 1)]
    [InlineData(int.MaxValue, 1)]
    [InlineData(int.MinValue, 1)]
    public void ExtremeCoordinates_AutomaticColorAvoidsPinnedNeighbor(int y, int x)
    {
        var runs = new ImageRuns([y], [x], [x]);
        var styles = new OverlayStyles { RegionObjects = new Dictionary<int, OverlayStyle>
            { [0] = new(Stroke: OverlayPalette.RegionObjects[1]) } };
        Assert.NotEqual(1, styles.AssignRegionColors([runs, runs])[1]);
    }

    [Fact]
    public void NearHorizontalPolygonEdge_PreservesFullSpan()
    {
        // 顶边与底边存在 1e-10 级微小纵差，应按水平边保留完整横向覆盖区间。
        var poly = new PolygonGeometry([(2, 5.0), (12, 5.0 + 1e-10), (12, 8.0), (2, 8.0 - 1e-10)]);
        var runs = poly.Rasterize(16, 12);
        Assert.Equal(new[] { 5, 6, 7, 8 }, runs.Rows.ToArray());
        Assert.All(runs.ColumnStarts.ToArray(), s => Assert.Equal(2, s));
        Assert.All(runs.ColumnEnds.ToArray(), e => Assert.Equal(12, e));
    }

    [Fact]
    public void PolygonVertexOffset_HasValueEqualityForSameDelta()
    {
        var poly = PolygonGeometry.Regular(20, 20, 10, 5);
        var a = poly.OffsetVertex(-1, 3.5, -2.25);
        var b = poly.OffsetVertex(-1, 3.5, -2.25);
        var c = poly.OffsetVertex(0, 3.5, -2.25);
        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, c);
    }

    [Fact]
    public void RegionColoring_SweepLineMatchesNeighborAvoidanceAcrossScatteredGrid()
    {
        // 构造包含空对象、相距 > NeighborDistance 与紧邻成簇的 48 个对象，验证扫描线剪枝不漏边。
        var objects = new List<ImageRuns>();
        for (int gy = 0; gy < 6; gy++)
        for (int gx = 0; gx < 8; gx++)
        {
            if (gy == 2 && gx == 3) { objects.Add(ImageRuns.Empty); continue; }
            int r0 = gy * 12;
            int c0 = gx * 12;
            objects.Add(ImageRuns.Rectangle(r0, c0, r0 + 10, c0 + 10));
        }

        var colors = RegionObjectColoring.Assign(objects, OverlayPalette.RegionObjects.Count);
        for (int i = 0; i < objects.Count; i++)
        {
            if (objects[i].Count == 0) continue;
            for (int j = i + 1; j < objects.Count; j++)
            {
                if (objects[j].Count == 0) continue;
                int dy = Math.Abs((i / 8) - (j / 8));
                int dx = Math.Abs((i % 8) - (j % 8));
                // 相邻格间距为 2 像素（<= NeighborDistance=3），必须不同色。
                if (dy <= 1 && dx <= 1)
                    Assert.NotEqual(colors[i], colors[j]);
            }
        }
    }
}
