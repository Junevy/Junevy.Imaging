using Junevy.Imaging.Region;

namespace Junevy.Imaging.RegionAlgorithms;

/// <summary>
/// 整幅图像的 90° 倍数旋转与镜像（像素索引一一映射，无插值）。
/// <para>
/// 映射以宽 <c>W</c>、高 <c>H</c> 的源图像为准，(行, 列) → (行', 列')：
/// <see cref="Rotate90"/> (W-1-c, r)；<see cref="Rotate180"/> (H-1-r, W-1-c)；<see cref="Rotate270"/> (c, H-1-r)；
/// <see cref="MirrorRows"/> (H-1-r, c)；<see cref="MirrorColumns"/> (r, W-1-c)；<see cref="Transpose"/> (c, r)。
/// 旋转为逆时针（与 HALCON <c>rotate_image</c> 正角度一致），90°/270° 与转置交换宽高。
/// 取值与几何变换节点 <c>GeometryTransfer</c> 的 HALCON 实现 <c>MapIndex</c> 相同。
/// </para>
/// </summary>
public enum RunsGridTransform
{
    Rotate90,
    Rotate180,
    Rotate270,
    MirrorRows,
    MirrorColumns,
    Transpose,
}

public static partial class RegionAlgorithms
{
    /// <summary>
    /// 把宽 <paramref name="width"/>、高 <paramref name="height"/> 的源图像上的行程按 <paramref name="transform"/> 映射到变换后的图像，
    /// 结果规范化。行程先裁到源图像范围内（处理域本来就在图内，图外部分没有对应像素）。
    /// <para>
    /// 行方向不变的变换（180°、两种镜像）逐段映射，O(N)。交换行列的变换（90°、270°、转置）把"每列的竖直连续段"变成新图的行程：
    /// 逐行比较相邻两行的区间列表，只在列开始或停止被覆盖的位置记录，代价与输入行程数加输出行程数成正比，不展开像素、不分配掩膜。
    /// </para>
    /// </summary>
    public static ImageRuns Transform(ImageRuns runs, int width, int height, RunsGridTransform transform)
    {
        ArgumentNullException.ThrowIfNull(runs);
        var clipped = RegionRunsAlgebra.ClipToImage(runs, width, height);
        if (clipped.Count == 0)
        {
            return ImageRuns.Empty;
        }

        return transform switch
        {
            RunsGridTransform.Rotate180 => MapRowPreserving(clipped, height - 1, flipRows: true, flipColumns: true, width),
            RunsGridTransform.MirrorRows => MapRowPreserving(clipped, height - 1, flipRows: true, flipColumns: false, width),
            RunsGridTransform.MirrorColumns => MapRowPreserving(clipped, height - 1, flipRows: false, flipColumns: true, width),
            // 转置：(r, c) → (c, r)；90°：(W-1-c, r)，即转置后再上下翻转（新高 = W）；270°：(c, H-1-r)，即转置后再左右翻转（新宽 = H）。
            RunsGridTransform.Transpose => TransposeRuns(clipped, width),
            RunsGridTransform.Rotate90 => MapRowPreserving(TransposeRuns(clipped, width), width - 1, flipRows: true, flipColumns: false, height),
            RunsGridTransform.Rotate270 => MapRowPreserving(TransposeRuns(clipped, width), width - 1, flipRows: false, flipColumns: true, height),
            _ => throw new ArgumentOutOfRangeException(nameof(transform), transform, null),
        };
    }

    /// <summary>行方向不变的映射：行 r → maxRow - r（可选），列区间 [s, e] → [W-1-e, W-1-s]（可选），再规范化（排序）。</summary>
    private static ImageRuns MapRowPreserving(ImageRuns runs, int maxRow, bool flipRows, bool flipColumns, int width)
    {
        var count = runs.Count;
        var rows = new int[count];
        var starts = new int[count];
        var ends = new int[count];
        var r = runs.Rows; var c1 = runs.ColumnStarts; var c2 = runs.ColumnEnds;
        for (var i = 0; i < count; i++)
        {
            rows[i] = flipRows ? maxRow - r[i] : r[i];
            starts[i] = flipColumns ? width - 1 - c2[i] : c1[i];
            ends[i] = flipColumns ? width - 1 - c1[i] : c2[i];
        }

        return RegionRunsAlgebra.Normalize(ImageRuns.FromOwnedArrays(rows, starts, ends));
    }

    /// <summary>
    /// 转置：源图第 c 列的每个竖直连续段 [r0, r1] 变成新图第 c 行的区间 [r0, r1]。
    /// <paramref name="runs"/> 须已规范化并在 [0, width) 列范围内。
    /// </summary>
    private static ImageRuns TransposeRuns(ImageRuns runs, int width)
    {
        // openSince[c] = 第 c 列当前竖直段的起始行，-1 表示当前未被覆盖。长度为图宽，与输出大小同阶，不是整图掩膜。
        var openSince = new int[width];
        Array.Fill(openSince, -1);
        var segRows = new List<int>();   // 新图行 = 源列
        var segStarts = new List<int>(); // 新图列区间 = 源行区间
        var segEnds = new List<int>();

        var r = runs.Rows; var c1 = runs.ColumnStarts; var c2 = runs.ColumnEnds;
        var previous = new List<(int Start, int End)>();
        var current = new List<(int Start, int End)>();
        var previousRow = int.MinValue;
        var i = 0;
        while (i < runs.Count || previous.Count > 0)
        {
            int row;
            current.Clear();
            if (i < runs.Count && r[i] == previousRow + 1)
            {
                row = r[i];
            }
            else if (previous.Count > 0)
            {
                // 上一行之后紧接的一行没有任何行程：所有打开的列在这里关闭。
                row = previousRow + 1;
            }
            else
            {
                row = r[i];
            }

            while (i < runs.Count && r[i] == row)
            {
                current.Add((c1[i], c2[i]));
                i++;
            }

            // previous \ current：这些列在 row-1 结束；current \ previous：这些列从 row 开始。
            ForEachDifference(previous, current, column =>
            {
                segRows.Add(column);
                segStarts.Add(openSince[column]);
                segEnds.Add(row - 1);
                openSince[column] = -1;
            });
            ForEachDifference(current, previous, column => openSince[column] = row);

            (previous, current) = (current, previous);
            previousRow = row;
        }

        return RegionRunsAlgebra.Normalize(new ImageRuns(segRows.ToArray(), segStarts.ToArray(), segEnds.ToArray()));
    }

    /// <summary>对 a \ b 中的每一列调用 <paramref name="action"/>；a、b 是同一行内有序、不重叠的区间列表。</summary>
    private static void ForEachDifference(List<(int Start, int End)> a, List<(int Start, int End)> b, Action<int> action)
    {
        var j = 0;
        foreach (var (start, end) in a)
        {
            var cursor = start;
            while (j < b.Count && b[j].End < cursor) j++;
            for (var k = j; k < b.Count && b[k].Start <= end && cursor <= end; k++)
            {
                for (var c = cursor; c < b[k].Start && c <= end; c++) action(c);
                cursor = Math.Max(cursor, b[k].End + 1);
            }

            for (var c = cursor; c <= end; c++) action(c);
        }
    }
}
