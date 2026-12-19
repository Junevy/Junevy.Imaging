namespace Junevy.Imaging.Region;

/// <summary>
/// 图像坐标下的行程（run-length）：第 i 段是第 <see cref="Rows"/>[i] 行、从列 <see cref="ColumnStarts"/>[i] 到
/// <see cref="ColumnEnds"/>[i]（含两端，与 HALCON 区域行程同一约定，X = 列、Y = 行）。
/// <para>只含托管数组、创建后不变：结果存储持有即可，显示与烧入只读。可以超出图像，画的时候裁掉。</para>
/// <para>和 <see cref="Mask.IImageMask"/> 不同：那是整幅图大小、按租约借用的二值掩膜；这里只记有像素的段，内存与区域边界/面积成正比而非整图尺寸。</para>
/// </summary>
public sealed class ImageRuns
{
    private readonly int[] rows;
    private readonly int[] columnStarts;
    private readonly int[] columnEnds;

    public static ImageRuns Empty { get; } = new(Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>());

    /// <summary>复制三个数组；长度不同或某段终点在起点之前时抛 <see cref="ArgumentException"/>。</summary>
    public ImageRuns(ReadOnlySpan<int> rows, ReadOnlySpan<int> columnStarts, ReadOnlySpan<int> columnEnds)
    {
        if (rows.Length != columnStarts.Length || rows.Length != columnEnds.Length)
            throw new ArgumentException("行程的行、起点、终点个数必须相同。");
        for (var i = 0; i < rows.Length; i++)
            if (columnEnds[i] < columnStarts[i])
                throw new ArgumentException($"第 {i} 段行程的终点在起点之前。");
        this.rows = rows.ToArray();
        this.columnStarts = columnStarts.ToArray();
        this.columnEnds = columnEnds.ToArray();
    }

    // 接管数组（不复制）：数组参数与公开构造的 ReadOnlySpan 参数相比是恒等转换，类内传数组时总是选中它。
    private ImageRuns(int[] rows, int[] columnStarts, int[] columnEnds)
    {
        this.rows = rows;
        this.columnStarts = columnStarts;
        this.columnEnds = columnEnds;
    }

    /// <summary>
    /// 仅供基础库与友元区域算法库在已校验且独占新分配数组时零拷贝包装。
    /// 调用方不得在调用后继续修改传入数组。
    /// </summary>
    internal static ImageRuns FromOwnedArrays(int[] rows, int[] columnStarts, int[] columnEnds)
    {
        if (rows.Length == 0)
        {
            return Empty;
        }

        return new ImageRuns(rows, columnStarts, columnEnds);
    }

    public int Count => rows.Length;

    public ReadOnlySpan<int> Rows => rows;

    public ReadOnlySpan<int> ColumnStarts => columnStarts;

    public ReadOnlySpan<int> ColumnEnds => columnEnds;

    /// <summary>实心矩形（含边界）。</summary>
    public static ImageRuns Rectangle(int top, int left, int bottom, int right)
    {
        if (bottom < top || right < left) throw new ArgumentException("矩形的右下角不能在左上角之前。");
        var count = bottom - top + 1;
        var rows = new int[count];
        var starts = new int[count];
        var ends = new int[count];
        for (var i = 0; i < count; i++)
        {
            rows[i] = top + i;
            starts[i] = left;
            ends[i] = right;
        }

        return FromOwnedArrays(rows, starts, ends);
    }
}
