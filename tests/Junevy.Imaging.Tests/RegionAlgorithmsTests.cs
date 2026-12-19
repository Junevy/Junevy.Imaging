using Junevy.Imaging.Region;
using Junevy.Imaging.RegionAlgorithms;
using static Imaging.Tests.RegionGridAssertions;

namespace Junevy.Imaging.Tests;

using RegionAlgorithms = global::Junevy.Imaging.RegionAlgorithms.RegionAlgorithms;

public sealed class RegionAlgorithmsTests
{
    [Theory]
    [InlineData(RunsGridTransform.Rotate90)]
    [InlineData(RunsGridTransform.Rotate180)]
    [InlineData(RunsGridTransform.Rotate270)]
    [InlineData(RunsGridTransform.MirrorRows)]
    [InlineData(RunsGridTransform.MirrorColumns)]
    [InlineData(RunsGridTransform.Transpose)]
    public void Transform_MatchesPixelIndexMapping(RunsGridTransform transform)
    {
        const int width = 19, height = 11;
        for (var seed = 1; seed <= 5; seed++)
        {
            var runs = RandomRuns(new Random(seed * 31 + (int)transform), width, height);
            var source = Rasterize(runs, width, height);
            var swaps = transform is RunsGridTransform.Rotate90 or RunsGridTransform.Rotate270 or RunsGridTransform.Transpose;
            int newWidth = swaps ? height : width, newHeight = swaps ? width : height;
            var expected = new bool[newHeight, newWidth];
            for (var r = 0; r < height; r++)
            {
                for (var c = 0; c < width; c++)
                {
                    if (!source[r, c]) continue;
                    var (nr, nc) = transform switch
                    {
                        RunsGridTransform.Rotate90 => (width - 1 - c, r),
                        RunsGridTransform.Rotate180 => (height - 1 - r, width - 1 - c),
                        RunsGridTransform.Rotate270 => (c, height - 1 - r),
                        RunsGridTransform.MirrorRows => (height - 1 - r, c),
                        RunsGridTransform.MirrorColumns => (r, width - 1 - c),
                        _ => (c, r),
                    };
                    expected[nr, nc] = true;
                }
            }

            var actual = RegionAlgorithms.Transform(runs, width, height, transform);
            AssertGrid(expected, actual, newWidth, newHeight);
            AssertCanonical(actual);
        }
    }

    [Fact]
    public void Transform_ClipsRunsOutsideSourceImage_AndHandlesEmptyRowsBetweenRuns()
    {
        // 第 0 行与第 3 行之间隔着空行：转置时打开的列必须在空行处关闭。
        var runs = new ImageRuns([-1, 0, 3, 5], [0, -4, 1, 0], [9, 2, 1, 1]);
        var transposed = RegionAlgorithms.Transform(runs, width: 4, height: 6, RunsGridTransform.Transpose);
        // 源像素：(0,0..2)、(3,1)、(5,0..1)。转置后：行 0 ← 列 0 的段 {0}、{5}；行 1 ← {0}、{3}、{5}；行 2 ← {0}。
        Assert.Equal([0, 0, 1, 1, 1, 2], transposed.Rows.ToArray());
        Assert.Equal([0, 5, 0, 3, 5, 0], transposed.ColumnStarts.ToArray());
        Assert.Equal([0, 5, 0, 3, 5, 0], transposed.ColumnEnds.ToArray());
        Assert.Same(ImageRuns.Empty, RegionAlgorithms.Transform(ImageRuns.Empty, 4, 6, RunsGridTransform.Rotate90));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void FromGrayRange_MatchesBruteForceGrid_WithAndWithoutDomain(int seed)
    {
        // 宽 70 = 2×32 + 6、50 = 32 + 16 + 2、13 < 16：覆盖 32 位块、16 位块（块末像素命中不得误判翻转）与标量尾部。
        foreach (var width in new[] { 70, 50, 13 })
            FromGrayRange_MatchesBruteForceGrid(seed, width);
    }

    private static void FromGrayRange_MatchesBruteForceGrid(int seed, int width)
    {
        const int height = 11;
        var stride = width + 3; // 带行尾填充，填充字节落在区间内也不得被算进区域
        var random = new Random(seed);
        var pixels = new byte[stride * height];
        for (var i = 0; i < pixels.Length; i++)
            pixels[i] = random.Next(4) == 0 ? (byte)random.Next(256) : (byte)(100 + random.Next(12)); // 长短段混合
        for (var y = 0; y < height; y++)
            pixels.AsSpan(y * stride + width, stride - width).Fill(105);

        ImageRuns?[] domains = [null, RegionRunsAlgebra.Normalize(RandomRuns(random, width, height)), ImageRuns.Empty, ImageRuns.Rectangle(-2, width - 10, 4, width + 10)];
        (byte Min, byte Max)[] ranges = [(0, 255), (100, 105), (105, 105), (0, 0), (255, 255), (106, 111)];
        foreach (var domain in domains)
            foreach (var (min, max) in ranges)
            {
                var runs = RegionAlgorithms.FromGrayRange(pixels, width, height, stride, domain, min, max);
                var inDomain = domain is null ? null : Rasterize(domain, width, height);
                var expected = new bool[height, width];
                for (var y = 0; y < height; y++)
                    for (var x = 0; x < width; x++)
                    {
                        var p = pixels[y * stride + x];
                        expected[y, x] = (inDomain is null || inDomain[y, x]) && p >= min && p <= max;
                    }

                AssertGrid(expected, runs, width, height);
                AssertCanonical(runs);
                for (var i = 0; i < runs.Count; i++)
                    Assert.True(runs.Rows[i] >= 0 && runs.Rows[i] < height && runs.ColumnStarts[i] >= 0 && runs.ColumnEnds[i] < width, "行程越出图像。");
            }
    }

    [Fact]
    public void FromGrayRange_ParallelBands_EqualSequential()
    {
        // 1100×1030 ≈ 113 万像素：够分 4 带；有域时带的切点要挪到行边界上。
        const int width = 1100, height = 1030, stride = 1104;
        var random = new Random(9);
        var pixels = new byte[stride * height];
        random.NextBytes(pixels);
        var rows = new List<int>(); var starts = new List<int>(); var ends = new List<int>();
        for (var y = -3; y < height + 3; y++)
        {
            // 每行两段，第二段越出右边界
            rows.Add(y); starts.Add(y % 7); ends.Add(400 + y % 13);
            rows.Add(y); starts.Add(600); ends.Add(width + 5);
        }

        var domain = RegionRunsAlgebra.Normalize(new ImageRuns(rows.ToArray(), starts.ToArray(), ends.ToArray()));
        foreach (var d in new[] { null, domain })
            foreach (var (min, max) in new (byte, byte)[] { (0, 255), (50, 120), (200, 200) })
            {
                var sequential = RegionAlgorithms.FromGrayRange(pixels, width, height, stride, d, min, max);
                var parallel = RegionAlgorithms.FromGrayRange(pixels, width, height, stride, d, min, max, maxDegreeOfParallelism: 4);
                Assert.Equal(sequential.Rows.ToArray(), parallel.Rows.ToArray());
                Assert.Equal(sequential.ColumnStarts.ToArray(), parallel.ColumnStarts.ToArray());
                Assert.Equal(sequential.ColumnEnds.ToArray(), parallel.ColumnEnds.ToArray());
            }
    }

    [Fact]
    public void FromGrayRange_MinAboveMaxIsEmpty_AndLayoutIsValidated()
    {
        var pixels = new byte[] { 1, 2, 3, 4, 5, 6 };
        Assert.Same(ImageRuns.Empty, RegionAlgorithms.FromGrayRange(pixels, 3, 2, 3, null, 5, 1));
        // 最后一行不要求行尾填充
        Assert.Equal(4L, RegionRunsAlgebra.Area(RegionAlgorithms.FromGrayRange(pixels.AsSpan(0, 5), 2, 2, 3, null, 0, 255)));
        Assert.Throws<ArgumentException>(() => RegionAlgorithms.FromGrayRange(pixels, 3, 3, 3, null, 0, 255));
        Assert.Throws<ArgumentOutOfRangeException>(() => RegionAlgorithms.FromGrayRange(pixels, 4, 1, 3, null, 0, 255));
    }
}
