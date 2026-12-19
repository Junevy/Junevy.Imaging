namespace Junevy.Imaging.Wpf.Rendering;

/// <summary>
/// 把字节掩膜压成每像素 1 位的显示位图。位布局只在这里决定：
/// 每行 <see cref="Stride"/> 字节，行内高位在前（与 Indexed1 相同）。
/// </summary>
internal static class BinaryMaskBitmap
{
    internal static int Stride(int width) => (width + 7) / 8;

    /// <summary>目标缓冲区由调用方提供并可复用，至少 Stride(width) × height 字节。</summary>
    internal static void Pack(ReadOnlySpan<byte> source, int sourceStride, Span<byte> target, int width, int height)
    {
        var stride = Stride(width);
        target[..(stride * height)].Clear();
        for (var y = 0; y < height; y++)
        {
            var input = source.Slice(y * sourceStride, width);
            var output = target.Slice(y * stride, stride);
            for (var x = 0; x < width; x++)
                if (input[x] != 0) output[x >> 3] |= (byte)(128 >> (x & 7));
        }
    }

    /// <summary>读压缩后的一行里第 x 个像素。</summary>
    internal static bool IsSet(ReadOnlySpan<byte> packedRow, int x) => (packedRow[x >> 3] & (128 >> (x & 7))) != 0;
}
