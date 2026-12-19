using static Imaging.Tests.RegionGridAssertions;
using Junevy.Imaging.Region;

namespace Junevy.Imaging.Tests;

public sealed class RegionRunsAlgebraTests
{
    [Fact]
    public void Normalize_Empty_ReturnsEmptySingleton()
    {
        Assert.Same(ImageRuns.Empty, RegionRunsAlgebra.Normalize(ImageRuns.Empty));
        Assert.Same(ImageRuns.Empty, RegionRunsAlgebra.Union([]));
        Assert.Same(ImageRuns.Empty, RegionRunsAlgebra.Union(ImageRuns.Empty, ImageRuns.Empty));
    }

    [Fact]
    public void Normalize_AlreadyCanonical_ReturnsSameInstanceZeroAlloc()
    {
        var canonical = new ImageRuns([1, 1, 2], [0, 5, 2], [2, 8, 4]);
        var result = RegionRunsAlgebra.Normalize(canonical);
        Assert.Same(canonical, result);
        Assert.Same(canonical, RegionRunsAlgebra.Union([canonical]));
        Assert.Same(canonical, RegionRunsAlgebra.Union(canonical, ImageRuns.Empty));
    }

    [Fact]
    public void Union_SortsAndCoalescesAdjacentOverlappingAndNestedRuns()
    {
        var first = new ImageRuns(
            [5, 2, 2, 2],
            [10, 4, 0, 12],
            [15, 6, 3, 14]);
        var second = new ImageRuns(
            [2, 2, 1],
            [5, 13, 7],
            [8, 13, 9]);

        var merged = RegionRunsAlgebra.Union(first, second);

        Assert.Equal([1, 2, 2, 5], merged.Rows.ToArray());
        Assert.Equal([7, 0, 12, 10], merged.ColumnStarts.ToArray());
        Assert.Equal([9, 8, 14, 15], merged.ColumnEnds.ToArray());
    }

    [Fact]
    public void Union_MultipleSources_HandlesThreeOrMoreWithMixedEmpty()
    {
        var a = ImageRuns.Rectangle(0, 0, 1, 2);
        var b = ImageRuns.Rectangle(1, 3, 2, 5);
        var c = ImageRuns.Rectangle(0, 1, 0, 4);

        var union = RegionRunsAlgebra.Union([ImageRuns.Empty, a, b, ImageRuns.Empty, c]);

        // Row 0: [0,2] U [1,4] = [0,4]
        // Row 1: [0,2] U [3,5] = [0,5] (adjacent!)
        // Row 2: [3,5]
        Assert.Equal([0, 1, 2], union.Rows.ToArray());
        Assert.Equal([0, 0, 3], union.ColumnStarts.ToArray());
        Assert.Equal([4, 5, 5], union.ColumnEnds.ToArray());
    }

    [Fact]
    public void ComputeBounds_EmptyAndNonEmptyIncludingNegativeCoords()
    {
        Assert.Equal(RegionBounds.Empty, RegionRunsAlgebra.ComputeBounds(ImageRuns.Empty));
        Assert.True(RegionRunsAlgebra.ComputeBounds(ImageRuns.Empty).IsEmpty);

        var single = new ImageRuns([7], [3], [3]);
        var singleBounds = RegionRunsAlgebra.ComputeBounds(single);
        Assert.Equal(new RegionBounds(3, 7, 1, 1), singleBounds);
        Assert.Equal(3, singleBounds.Right);
        Assert.Equal(7, singleBounds.Bottom);
        Assert.False(singleBounds.IsEmpty);

        var multi = new ImageRuns([10, -2, 4], [5, -3, 1], [12, 0, 20]);
        var bounds = RegionRunsAlgebra.ComputeBounds(multi);
        Assert.Equal(RegionBounds.FromInclusive(top: -2, left: -3, bottom: 10, right: 20), bounds);
        Assert.Equal(-3, bounds.Left);
        Assert.Equal(-2, bounds.Top);
        Assert.Equal(20, bounds.Right);
        Assert.Equal(10, bounds.Bottom);
        Assert.Equal(24, bounds.Width);
        Assert.Equal(13, bounds.Height);
    }

    // ---- 交集、差集、几何变换、掩膜互转（视觉双版本 P3 任务零）。对照组都用"展开成布尔网格"的暴力实现。

    [Fact]
    public void Intersect_And_Difference_HandWrittenCases()
    {
        var a = new ImageRuns([0, 0, 1], [0, 6, 2], [3, 9, 8]);
        var b = new ImageRuns([0, 1, 1], [2, 0, 5], [7, 3, 5]);

        var inter = RegionRunsAlgebra.Intersect(a, b);
        Assert.Equal([0, 0, 1, 1], inter.Rows.ToArray());
        Assert.Equal([2, 6, 2, 5], inter.ColumnStarts.ToArray());
        Assert.Equal([3, 7, 3, 5], inter.ColumnEnds.ToArray());

        var diff = RegionRunsAlgebra.Difference(a, b);
        Assert.Equal([0, 0, 1, 1], diff.Rows.ToArray());
        Assert.Equal([0, 8, 4, 6], diff.ColumnStarts.ToArray());
        Assert.Equal([1, 9, 4, 8], diff.ColumnEnds.ToArray());

        Assert.Same(ImageRuns.Empty, RegionRunsAlgebra.Intersect(a, ImageRuns.Empty));
        Assert.Same(ImageRuns.Empty, RegionRunsAlgebra.Difference(a, a));
        Assert.Equal(RegionRunsAlgebra.Area(a), RegionRunsAlgebra.Area(RegionRunsAlgebra.Difference(a, ImageRuns.Empty)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void SetOps_MatchBruteForceGrid(int seed)
    {
        const int width = 23, height = 17;
        var random = new Random(seed);
        var a = RandomRuns(random, width, height);
        var b = RandomRuns(random, width, height);
        var ga = Rasterize(a, width, height);
        var gb = Rasterize(b, width, height);

        AssertGrid(Combine(ga, gb, static (x, y) => x && y), RegionRunsAlgebra.Intersect(a, b), width, height);
        AssertGrid(Combine(ga, gb, static (x, y) => x && !y), RegionRunsAlgebra.Difference(a, b), width, height);
        AssertGrid(Combine(ga, gb, static (x, y) => x || y), RegionRunsAlgebra.Union(a, b), width, height);
        AssertCanonical(RegionRunsAlgebra.Intersect(a, b));
        AssertCanonical(RegionRunsAlgebra.Difference(a, b));
    }

    [Fact]
    public void Translate_And_ClipToImage()
    {
        var runs = new ImageRuns([0, 2], [-3, 5], [1, 12]);
        var moved = RegionRunsAlgebra.Translate(runs, 3, -2);
        Assert.Equal([3, 5], moved.Rows.ToArray());
        Assert.Equal([-5, 3], moved.ColumnStarts.ToArray());
        Assert.Equal([-1, 10], moved.ColumnEnds.ToArray());
        Assert.Same(runs, RegionRunsAlgebra.Translate(runs, 0, 0));

        var clipped = RegionRunsAlgebra.ClipToImage(runs, width: 8, height: 2);
        Assert.Equal([0], clipped.Rows.ToArray());
        Assert.Equal([0], clipped.ColumnStarts.ToArray());
        Assert.Equal([1], clipped.ColumnEnds.ToArray());
    }

    [Fact]
    public void Mask_RoundTrip_WithStridePaddingAndOrigin()
    {
        const int width = 37, height = 9, stride = 48; // 37 列跨过 32 字节向量宽度，带行尾填充
        var random = new Random(7);
        var mask = new byte[stride * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++) mask[y * stride + x] = random.Next(3) == 0 ? (byte)0 : (byte)random.Next(1, 256);
            for (var x = width; x < stride; x++) mask[y * stride + x] = 255; // 填充区必须被忽略
        }

        var runs = RegionRunsAlgebra.FromMask(mask, width, height, stride, originRow: 100, originColumn: -5);
        AssertCanonical(runs);
        for (var i = 0; i < runs.Count; i++)
        {
            Assert.InRange(runs.Rows[i], 100, 100 + height - 1);
            Assert.InRange(runs.ColumnStarts[i], -5, -5 + width - 1);
            Assert.InRange(runs.ColumnEnds[i], -5, -5 + width - 1);
        }

        var back = new byte[stride * height];
        RegionRunsAlgebra.ToMask(runs, back, width, height, stride, originRow: 100, originColumn: -5, value: 1);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                Assert.Equal(mask[y * stride + x] != 0, back[y * stride + x] == 1);

        Assert.Same(ImageRuns.Empty, RegionRunsAlgebra.FromMask(new byte[stride * height], width, height, stride));
        Assert.Throws<ArgumentException>(() => RegionRunsAlgebra.FromMask(new byte[10], width, height, stride));
    }

    [Fact]
    public void ToMask_ClipsRunsOutsideMask()
    {
        var mask = new byte[4 * 3];
        RegionRunsAlgebra.ToMask(new ImageRuns([-1, 0, 2, 5], [0, -3, 2, 0], [3, 1, 9, 3]), mask, 4, 3, 4);
        Assert.Equal(new byte[] { 255, 255, 0, 0, 0, 0, 0, 0, 0, 0, 255, 255 }, mask);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(4, 1)]
    public void FillOutside_MatchesBruteForceGrid(int seed, int bytesPerPixel)
    {
        const int width = 19, height = 13;
        var stride = width * bytesPerPixel + 5; // 带行尾填充
        var random = new Random(seed);
        var runs = RegionRunsAlgebra.Normalize(RandomRuns(random, width, height)); // 含越出图像一格的段
        var pixels = new byte[stride * height];
        Array.Fill(pixels, (byte)7);

        RegionRunsAlgebra.FillOutside(runs, pixels, width, height, stride, bytesPerPixel, value: 0);

        var grid = Rasterize(runs, width, height);
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
                for (var b = 0; b < bytesPerPixel; b++)
                    Assert.Equal(grid[y, x] ? 7 : 0, pixels[y * stride + x * bytesPerPixel + b]);
            // 行尾填充不动
            for (var p = width * bytesPerPixel; p < stride; p++)
                Assert.Equal(7, pixels[y * stride + p]);
        }
    }

    [Fact]
    public void FillOutside_EmptyRunsClearsAll_UnsortedRunsThrow()
    {
        var pixels = new byte[] { 1, 2, 3, 4, 5, 6 };
        RegionRunsAlgebra.FillOutside(ImageRuns.Empty, pixels, 3, 2, 3, 1);
        Assert.All(pixels, p => Assert.Equal(0, p));

        var unsorted = new ImageRuns([1, 0], [0, 0], [1, 1]);
        Assert.Throws<ArgumentException>(() => RegionRunsAlgebra.FillOutside(unsorted, new byte[6], 3, 2, 3, 1));
    }
}
