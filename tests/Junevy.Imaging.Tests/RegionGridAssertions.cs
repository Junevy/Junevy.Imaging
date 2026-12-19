using Junevy.Imaging.Region;

namespace Imaging.Tests;

/// <summary>把行程展开为有限像素网格，供基础集合与区域算法测试独立核验。</summary>
internal static class RegionGridAssertions
{
    internal static ImageRuns RandomRuns(Random random, int width, int height)
    {
        // 故意生成未规范化、可能重叠、可能贴边或越界一格的行程，覆盖 Normalize 路径。
        var count = random.Next(0, 40);
        var rows = new int[count];
        var starts = new int[count];
        var ends = new int[count];
        for (var i = 0; i < count; i++)
        {
            rows[i] = random.Next(-1, height + 1);
            starts[i] = random.Next(-1, width);
            ends[i] = Math.Min(starts[i] + random.Next(0, 8), width);
        }

        return new ImageRuns(rows, starts, ends);
    }

    internal static bool[,] Rasterize(ImageRuns runs, int width, int height)
    {
        var grid = new bool[height, width];
        for (var i = 0; i < runs.Count; i++)
        {
            var r = runs.Rows[i];
            if (r < 0 || r >= height) continue;
            for (var c = Math.Max(runs.ColumnStarts[i], 0); c <= Math.Min(runs.ColumnEnds[i], width - 1); c++) grid[r, c] = true;
        }

        return grid;
    }

    internal static bool[,] Combine(bool[,] a, bool[,] b, Func<bool, bool, bool> op)
    {
        var result = new bool[a.GetLength(0), a.GetLength(1)];
        for (var r = 0; r < a.GetLength(0); r++)
            for (var c = 0; c < a.GetLength(1); c++)
                result[r, c] = op(a[r, c], b[r, c]);
        return result;
    }

    internal static void AssertGrid(bool[,] expected, ImageRuns actual, int width, int height)
    {
        // 集合运算的输入可能越出网格一格：只比较网格内，越界部分另由 Rasterize 的裁剪保证两边一致。
        Assert.Equal(expected, Rasterize(actual, width, height));
    }

    internal static void AssertCanonical(ImageRuns runs)
    {
        for (var i = 1; i < runs.Count; i++)
        {
            Assert.True(
                runs.Rows[i] > runs.Rows[i - 1] || (runs.Rows[i] == runs.Rows[i - 1] && runs.ColumnStarts[i] > runs.ColumnEnds[i - 1] + 1),
                $"第 {i} 段行程未规范化。");
        }
    }
}
