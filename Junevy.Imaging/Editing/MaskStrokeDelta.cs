namespace Junevy.Imaging.Editing;

/// <summary>原图坐标点，X 为列，Y 为行，不受显示缩放影响。</summary>
public readonly record struct ImagePoint(double X, double Y);

/// <summary>原图坐标下待更新的像素矩形；宽或高不为正即为空（default 是空矩形）。</summary>
public readonly record struct ImageDirtyRectangle(int X, int Y, int Width, int Height)
{
    public bool IsEmpty => Width <= 0 || Height <= 0;

    /// <summary>同时包住两个矩形的最小矩形；空矩形不参与。</summary>
    public ImageDirtyRectangle Union(ImageDirtyRectangle other)
    {
        if (IsEmpty) return other;
        if (other.IsEmpty) return this;
        var left = Math.Min(X, other.X);
        var top = Math.Min(Y, other.Y);
        return new(left, top,
            Math.Max(X + Width, other.X + other.Width) - left,
            Math.Max(Y + Height, other.Y + other.Height) - top);
    }
}

/// <summary>掩膜变更通知，只携带脏区域，不携带像素副本。</summary>
public sealed class MaskChangedEventArgs(ImageDirtyRectangle dirtyRectangle) : EventArgs
{
    public ImageDirtyRectangle DirtyRectangle { get; } = dirtyRectangle;
}

/// <summary>单个脏块修改前后的压缩位数据，由笔画历史拥有。</summary>
internal sealed record MaskTileDelta(ImageDirtyRectangle Bounds, byte[] Before, byte[] After);

/// <summary>一次笔画的变化块与像素计数，供历史预算和增量回放使用。</summary>
internal sealed record MaskStrokeDelta(MaskTileDelta[] Tiles, int ChangedPixels)
{
    public long ByteCount
    {
        get
        {
            long bytes = 0;
            foreach (var tile in Tiles) bytes += tile.Before.Length + tile.After.Length;
            return bytes;
        }
    }
}
