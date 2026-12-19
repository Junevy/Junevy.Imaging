namespace Junevy.Imaging.Region;

/// <summary>
/// 区域在图像像素坐标系下的轴对齐外接矩形（X = 列、Y = 行，闭区间语义）。
/// 空区域以 <see cref="Empty"/>（即 <c>default</c>，宽高为 0）表示。
/// </summary>
public readonly record struct RegionBounds(int Left, int Top, int Width, int Height)
{
    public static RegionBounds Empty => default;

    /// <summary>区域为空（宽或高小于等于 0）。</summary>
    public bool IsEmpty => Width <= 0 || Height <= 0;

    /// <summary>最右端包含的像素列索引（闭区间）；空矩形时为 <c>Left - 1</c>。</summary>
    public int Right => IsEmpty ? Left - 1 : Left + Width - 1;

    /// <summary>最底端包含的像素行索引（闭区间）；空矩形时为 <c>Top - 1</c>。</summary>
    public int Bottom => IsEmpty ? Top - 1 : Top + Height - 1;

    /// <summary>
    /// 由闭区间边界（top、left、bottom、right，与 HALCON <c>smallest_rectangle1</c> 一致）构造外接矩形；
    /// 下界小于上界或右界小于左界时返回 <see cref="Empty"/>。
    /// </summary>
    public static RegionBounds FromInclusive(int top, int left, int bottom, int right)
    {
        if (bottom < top || right < left)
        {
            return Empty;
        }

        return new RegionBounds(left, top, checked(right - left + 1), checked(bottom - top + 1));
    }
}
