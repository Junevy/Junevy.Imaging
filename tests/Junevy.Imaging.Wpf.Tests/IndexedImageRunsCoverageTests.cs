using Junevy.Imaging.Region;
using Junevy.Imaging.Wpf.Rendering;

using Xunit;

namespace Junevy.Imaging.Wpf.Tests;

/// <summary>
/// <see cref="IndexedImageRuns.FillCoverageRow"/> 阶段 3 属性测试：
/// 覆盖随机缩小视野、负坐标光晕、整除边界、全图与局部裁剪，逐位对比基线浮点除法公式。
/// </summary>
public sealed class IndexedImageRunsCoverageTests
{
    [Fact]
    public void FillCoverageRow_MatchesReferenceDoubleFormula_AcrossRandomNegativeAndExactDivisibleCases()
    {
        var rng = new Random(20261219);

        // 构造包含负坐标、空行、单像素、密集条纹与宽行程的混合区域。
        var rowsList = new List<int>();
        var startsList = new List<int>();
        var endsList = new List<int>();
        for (var r = -50; r <= 300; r++)
        {
            if (r % 17 == 0) continue; // 空行
            var c = -60 + (r & 7);
            while (c < 600)
            {
                var len = rng.Next(1, 15);
                rowsList.Add(r);
                startsList.Add(c);
                endsList.Add(c + len - 1);
                c += len + rng.Next(1, 19);
            }
        }
        var indexed = IndexedImageRuns.Create(new ImageRuns(rowsList.ToArray(), startsList.ToArray(), endsList.ToArray()));

        // 固定边界整除用例 + 随机视野用例
        var cases = new List<(ViewportRasterizer.RasterPlan Plan, int FirstX, int MaskLen, int Y)>
        {
            // 精确整除比例 1/2, 1/3, 1/4, 2/5, 3/7 与负 firstX / 负 y 光晕
            (new(-50, -50, 550, 250, 600, 300, 300, 150), -1, 302, -1),
            (new(-50, -50, 550, 250, 600, 300, 300, 150), -1, 302, 0),
            (new(-50, -50, 550, 250, 600, 300, 300, 150), -1, 302, 150),
            (new(100, 20, 400, 220, 300, 200, 100, 67), -1, 102, 0),
            (new(100, 20, 400, 220, 300, 200, 100, 67), 20, 40, 33),
            (new(0, 0, 5472, 3648, 5472, 3648, 1600, 1067), -1, 1602, 500),
            (new(1000, 100, 1700, 250, 700, 150, 200, 43), -1, 202, 10),
        };

        for (var t = 0; t < 300; t++)
        {
            var left = rng.Next(-100, 300);
            var top = rng.Next(-80, 150);
            var areaW = rng.Next(20, 700);
            var areaH = rng.Next(20, 400);
            var rasterW = rng.Next(1, Math.Max(2, areaW));
            var rasterH = rng.Next(1, Math.Max(2, areaH));
            var plan = new ViewportRasterizer.RasterPlan(left, top, left + areaW, top + areaH, areaW, areaH, rasterW, rasterH);
            var firstX = rng.Next(-3, rasterW);
            var maxLen = Math.Max(1, rasterW - firstX + 3);
            var maskLen = rng.Next(1, Math.Min(maxLen, 250) + 1);
            var y = rng.Next(-2, rasterH + 2);
            cases.Add((plan, firstX, maskLen, y));
        }

        foreach (var (plan, firstX, maskLen, y) in cases)
        {
            var expected = new byte[maskLen];
            var actual = new byte[maskLen];
            ReferenceFillCoverageRow(indexed, plan, firstX, y, expected);
            indexed.FillCoverageRow(plan, firstX, y, actual);

            Assert.True(expected.AsSpan().SequenceEqual(actual),
                $"Mismatch for plan={plan}, firstX={firstX}, len={maskLen}, y={y}");
        }
    }

    private static void ReferenceFillCoverageRow(
        IndexedImageRuns indexed,
        ViewportRasterizer.RasterPlan plan,
        int firstX,
        int y,
        Span<byte> mask)
    {
        mask.Clear();
        if (indexed.IsEmpty) return;

        long firstRow = Math.Max(indexed.MinRow, plan.Top + (long)Math.Floor((long)y * plan.AreaHeight / (double)plan.RasterHeight));
        long lastRow = Math.Min(indexed.MaxRow, plan.Top + (long)Math.Ceiling((long)(y + 1) * plan.AreaHeight / (double)plan.RasterHeight) - 1);
        if (firstRow > lastRow) return;

        var runs = indexed.Runs;
        var rows = runs.Rows;
        var starts = runs.ColumnStarts;
        var ends = runs.ColumnEnds;
        int lastX = firstX + mask.Length - 1;
        for (int i = 0; i < runs.Count; i++)
        {
            if (rows[i] < firstRow || rows[i] > lastRow) continue;
            long lo = (long)Math.Floor(((long)starts[i] - plan.Left) * plan.RasterWidth / (double)plan.AreaWidth);
            long hi = (long)Math.Ceiling(((long)ends[i] + 1 - plan.Left) * plan.RasterWidth / (double)plan.AreaWidth) - 1;
            if (lo > lastX || hi < firstX) continue;
            int left = (int)Math.Max(firstX, lo), right = (int)Math.Min(lastX, hi);
            mask.Slice(left - firstX, right - left + 1).Fill(1);
            if (left == firstX && right == lastX) return;
        }
    }
}

