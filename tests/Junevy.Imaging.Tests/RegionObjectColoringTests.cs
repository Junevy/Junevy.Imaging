using Junevy.Imaging.Region;

namespace Junevy.Imaging.Tests;

public sealed class RegionObjectColoringTests
{
    [Fact]
    public void TouchingAndSeparateObjects_GetDistinctRotatedColors()
    {
        var left = ImageRuns.Rectangle(0, 0, 9, 9);
        var touching = ImageRuns.Rectangle(0, 10, 9, 19);  // 紧贴 left 右边
        var far = ImageRuns.Rectangle(100, 100, 109, 109); // 远离前两个对象

        var colors = RegionObjectColoring.Assign([left, touching, far], colorCount: 8);

        Assert.NotEqual(colors[0], colors[1]);
        // 远处对象按序号轮换起始色号，不再全部扎堆绿色 0。
        Assert.Equal(2, colors[2]);
    }

    [Fact]
    public void NeighborsWithinNeighborDistance_NeverShareColorEvenWhenRotationMatches()
    {
        // 两个对象的序号对 colorCount 同余（0 与 4 mod 4 == 0），但彼此在 NeighborDistance 内：邻接避让保证不同色。
        var gap = RegionObjectColoring.NeighborDistance - 1;
        var a = ImageRuns.Rectangle(0, 0, 9, 9);
        var b = ImageRuns.Rectangle(0, 10 + gap, 9, 19 + gap);
        var filler1 = ImageRuns.Rectangle(200, 0, 205, 5);
        var filler2 = ImageRuns.Rectangle(200, 50, 205, 55);
        var filler3 = ImageRuns.Rectangle(200, 100, 205, 105);

        var colors = RegionObjectColoring.Assign([a, filler1, filler2, filler3, b], colorCount: 4);
        Assert.NotEqual(colors[0], colors[4]);
    }

    [Fact]
    public void LargeObjectCount_UsesFastModuloRotationWithoutCollapsingToSingleColor()
    {
        var count = RegionObjectColoring.MaxNeighborGraphObjects + 10;
        var objects = Enumerable.Range(0, count)
            .Select(i => ImageRuns.Rectangle(i * 4, 0, i * 4 + 1, 1))
            .ToArray();

        var colors = RegionObjectColoring.Assign(objects, colorCount: 8);

        Assert.Equal(count, colors.Length);
        Assert.Equal(8, colors.Distinct().Count());
        for (var i = 0; i < count; i++)
            Assert.Equal(i % 8, colors[i]);
    }

    [Fact]
    public void FivePairwiseOverlappingObjects_NeedFiveColors_FourColorTheoremDoesNotApply()
    {
        // 五个两两重叠的对象：邻接图是 K5，不是平面图，四色不够。
        var objects = Enumerable.Range(0, 5).Select(i => ImageRuns.Rectangle(i, i, 20 + i, 20 + i)).ToArray();

        var colors = RegionObjectColoring.Assign(objects, colorCount: 8);

        Assert.Equal(5, colors.Distinct().Count());
    }

    [Fact]
    public void PaletteExhausted_PicksTheLeastUsedColor_AndStaysInRange()
    {
        var objects = Enumerable.Range(0, 5).Select(i => ImageRuns.Rectangle(i, i, 20 + i, 20 + i)).ToArray();

        var colors = RegionObjectColoring.Assign(objects, colorCount: 4);

        Assert.All(colors, c => Assert.InRange(c, 0, 3));
        Assert.Equal(4, colors.Distinct().Count());
    }

    [Fact]
    public void Assign_IsDeterministic()
    {
        var objects = Enumerable.Range(0, 30)
            .Select(i => ImageRuns.Rectangle(i / 6 * 10, i % 6 * 10, i / 6 * 10 + 9, i % 6 * 10 + 9))
            .ToArray();

        var first = RegionObjectColoring.Assign(objects, colorCount: 8);
        var second = RegionObjectColoring.Assign(objects, colorCount: 8);

        Assert.Equal(first, second);
        // 网格里上下左右与对角相邻（8-邻域贴合）的格子都不同色。
        for (var i = 0; i < objects.Length; i++)
        for (var j = i + 1; j < objects.Length; j++)
        {
            if (Math.Abs(i / 6 - j / 6) <= 1 && Math.Abs(i % 6 - j % 6) <= 1)
                Assert.NotEqual(first[i], first[j]);
        }
    }

    private static ImageRuns Union(ImageRuns a, ImageRuns b) => RegionRunsAlgebra.Union(a, b);
}
