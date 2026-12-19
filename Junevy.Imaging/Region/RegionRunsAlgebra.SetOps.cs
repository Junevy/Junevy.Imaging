namespace Junevy.Imaging.Region;

public static partial class RegionRunsAlgebra
{
    /// <summary>
    /// 求两组行程的规范化交集。输入不必规范化（内部先 <see cref="Normalize"/>，已规范化时零分配）。
    /// <para>按行双指针归并，O(N + M)，不展开像素、不分配掩膜；任一为空时返回 <see cref="ImageRuns.Empty"/>。</para>
    /// </summary>
    public static ImageRuns Intersect(ImageRuns first, ImageRuns second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        if (first.Count == 0 || second.Count == 0)
        {
            return ImageRuns.Empty;
        }

        var a = Normalize(first);
        var b = Normalize(second);
        var builder = new RunsBuilder(checked(a.Count + b.Count));
        int i = 0, j = 0;
        var ar = a.Rows; var as1 = a.ColumnStarts; var ae = a.ColumnEnds;
        var br = b.Rows; var bs = b.ColumnStarts; var be = b.ColumnEnds;
        while (i < a.Count && j < b.Count)
        {
            if (ar[i] < br[j]) { i++; continue; }
            if (br[j] < ar[i]) { j++; continue; }

            // 同一行：两个有序、不重叠的区间列表求交，结束得早的一方前进。
            var row = ar[i];
            var start = Math.Max(as1[i], bs[j]);
            var end = Math.Min(ae[i], be[j]);
            if (start <= end)
            {
                builder.Add(row, start, end);
            }

            if (ae[i] < be[j]) i++;
            else j++;
        }

        return builder.Build();
    }

    /// <summary>
    /// 求 <paramref name="minuend"/> 减去 <paramref name="subtrahend"/> 的规范化差集。输入不必规范化。
    /// <para>按行双指针归并，O(N + M)，不展开像素、不分配掩膜。</para>
    /// </summary>
    public static ImageRuns Difference(ImageRuns minuend, ImageRuns subtrahend)
    {
        ArgumentNullException.ThrowIfNull(minuend);
        ArgumentNullException.ThrowIfNull(subtrahend);
        var a = Normalize(minuend);
        if (a.Count == 0 || subtrahend.Count == 0)
        {
            return a;
        }

        var b = Normalize(subtrahend);
        var builder = new RunsBuilder(a.Count + b.Count);
        var ar = a.Rows; var as1 = a.ColumnStarts; var ae = a.ColumnEnds;
        var br = b.Rows; var bs = b.ColumnStarts; var be = b.ColumnEnds;
        var j = 0;
        for (var i = 0; i < a.Count; i++)
        {
            var row = ar[i];
            while (j < b.Count && (br[j] < row || (br[j] == row && be[j] < as1[i])))
            {
                j++;
            }

            // 从左到右切掉与本段相交的减数区间；k 不回写 j，因为下一段 a 可能还与同一个减数区间相交。
            long cursor = as1[i];
            var end = ae[i];
            for (var k = j; k < b.Count && br[k] == row && bs[k] <= end; k++)
            {
                if (bs[k] > cursor)
                {
                    builder.Add(row, (int)cursor, bs[k] - 1);
                }

                cursor = Math.Max(cursor, (long)be[k] + 1);
                if (cursor > end)
                {
                    break;
                }
            }

            if (cursor <= end)
            {
                builder.Add(row, (int)cursor, end);
            }
        }

        return builder.Build();
    }

    /// <summary>行程面积（像素数）。输入须已规范化，否则重叠部分会重复计数。</summary>
    public static long Area(ImageRuns runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        long area = 0;
        var starts = runs.ColumnStarts;
        var ends = runs.ColumnEnds;
        for (var i = 0; i < runs.Count; i++)
        {
            area += (long)ends[i] - starts[i] + 1;
        }

        return area;
    }
}
