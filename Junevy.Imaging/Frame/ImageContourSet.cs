namespace Junevy.Imaging.Frame;

/// <summary>
/// 图像坐标系中的不可变轮廓结果，不持有像素或 native 句柄。
/// 扁平轮廓与分段起点避免为每个匹配创建嵌套集合；第 i 个匹配对应
/// [MatchOffsets[i], MatchOffsets[i + 1])，与姿态、得分使用相同索引。
/// </summary>
public sealed class ImageContourSet
{
    public static ImageContourSet Empty { get; } = new([], [0]);

    public ImageContourSet(IEnumerable<ImageContour> contours, IEnumerable<int> matchOffsets)
    {
        ArgumentNullException.ThrowIfNull(contours);
        ArgumentNullException.ThrowIfNull(matchOffsets);
        var items = contours.ToArray();
        var offsets = matchOffsets.ToArray();
        if (offsets.Length == 0 || offsets[0] != 0 || offsets[^1] != items.Length)
            throw new ArgumentException("轮廓分段必须完整覆盖集合。", nameof(matchOffsets));
        for (var i = 1; i < offsets.Length; i++)
            if (offsets[i] < offsets[i - 1])
                throw new ArgumentException("轮廓分段必须单调递增。", nameof(matchOffsets));
        var count = 0;
        foreach (var item in items)
        {
            ArgumentNullException.ThrowIfNull(item);
            count = checked(count + item.Points.Count);
        }
        Contours = Array.AsReadOnly(items);
        MatchOffsets = Array.AsReadOnly(offsets);
        PointCount = count;
    }

    public IReadOnlyList<ImageContour> Contours { get; }
    public IReadOnlyList<int> MatchOffsets { get; }
    public int MatchCount => MatchOffsets.Count - 1;
    public int PointCount { get; }
}
