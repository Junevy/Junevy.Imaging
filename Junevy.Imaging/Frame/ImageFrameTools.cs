using System.Buffers;
using System.Diagnostics.CodeAnalysis;

namespace Junevy.Imaging.Frame;

/// <summary>图像布局校验和显式复制，不依赖节点、UI 或 HALCON。</summary>
public static class ImageFrameTools
{
    /// <summary>Mono8 校验：单通道、逐行紧密排列（Stride == Width）。</summary>
    public static bool ValidateMono8Image(IImageFrame? image, [NotNullWhen(false)] out string? msg)
        => Validate(image is { PixelFormat: ImagePixelFormat.Mono8 } && IsPacked(image),
            "Image 必须是有效且紧密排列的 Mono8 图像。", out msg);

    /// <summary>Rgb24/Bgr24 校验：3 通道、逐行紧密排列（Stride == Width*3）。</summary>
    public static bool ValidateRgbImage(IImageFrame? image, [NotNullWhen(false)] out string? msg)
        => Validate(image is { PixelFormat: ImagePixelFormat.Rgb24 or ImagePixelFormat.Bgr24 } && IsPacked(image),
            "Image 必须是有效且紧密排列的 Rgb24/Bgr24 图像。", out msg);

    // 紧密排列：行间没有填充，长度恰好是 行字节 × 行数。
    private static bool IsPacked(IImageFrame image)
        => image.Width > 0 && image.Height > 0
           && image.Stride == (long)image.Width * image.PixelFormat.BytesPerPixel()
           && image.Length == (long)image.Stride * image.Height;

    private static bool Validate(bool valid, string error, out string msg)
    {
        msg = valid ? string.Empty : error;
        return valid;
    }

    /// <summary>调用方保证指针指向足够的 Mono8 像素，且在复制结束前有效。</summary>
    public static IImageFrame CopyMono8(IntPtr ptr, int width, int height, CancellationToken token = default)
        => CopyPixels(ptr, width, height, width, ImagePixelFormat.Mono8, token);

    /// <summary>
    /// 把三个紧密排列的 8 位平面（R、G、B，各 width × height 字节，如 HALCON 三通道图像的通道指针）
    /// 交错复制成紧密排列的 Rgb24 自有帧。直接写进帧的内存、只复制一次，不经过整幅的交错中间图。
    /// 调用方保证三个指针在复制结束前有效。
    /// </summary>
    public static unsafe IImageFrame CopyRgbPlanes(
        IntPtr red,
        IntPtr green,
        IntPtr blue,
        int width,
        int height,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (red == IntPtr.Zero || green == IntPtr.Zero || blue == IntPtr.Zero)
            throw new ArgumentException("图像指针不能为空。");
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var rowBytes = checked(width * 3);
        var size = checked(rowBytes * height);
        IMemoryOwner<byte>? owner = OwnedImageMemory.Allocate(size);
        try
        {
            var destination = owner.Memory.Span[..size];
            byte* r = (byte*)red, g = (byte*)green, b = (byte*)blue;
            for (var row = 0; row < height; row++)
            {
                // 每行检查一次取消：大图的交错是毫秒级的逐像素循环，不必逐像素检查。
                token.ThrowIfCancellationRequested();
                var line = destination.Slice(row * rowBytes, rowBytes);
                var offset = (long)row * width;
                for (var column = 0; column < width; column++)
                {
                    line[column * 3] = r[offset + column];
                    line[column * 3 + 1] = g[offset + column];
                    line[column * 3 + 2] = b[offset + column];
                }
            }

            var frame = PooledImageFrame.Create(owner, width, height, rowBytes, ImagePixelFormat.Rgb24, size);
            owner = null; // 成功后由 frame 管理，失败或取消仍由 finally 释放。
            return frame;
        }
        finally { owner?.Dispose(); }
    }

    /// <summary>
    /// 把源缓冲（行尾可带填充）按行复制成紧密排列的自有帧（Stride = Width × 每像素字节数）。
    /// 调用方保证指针在复制结束前有效，且至少有 sourceStride × (height − 1) + 行字节数 个字节。
    /// </summary>
    public static unsafe IImageFrame CopyPixels(
        IntPtr ptr,
        int width,
        int height,
        int sourceStride,
        ImagePixelFormat format,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (ptr == IntPtr.Zero) throw new ArgumentException("图像指针不能为空。", nameof(ptr));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var rowBytes = checked(width * format.BytesPerPixel());
        ArgumentOutOfRangeException.ThrowIfLessThan(sourceStride, rowBytes);
        var size = checked(rowBytes * height);
        IMemoryOwner<byte>? owner = OwnedImageMemory.Allocate(size);
        try
        {
            var destination = owner.Memory.Span[..size];
            var source = (byte*)ptr;
            if (sourceStride == rowBytes)
            {
                new ReadOnlySpan<byte>(source, size).CopyTo(destination);
            }
            else
            {
                for (var row = 0; row < height; row++)
                    new ReadOnlySpan<byte>(source + (long)row * sourceStride, rowBytes)
                        .CopyTo(destination.Slice(row * rowBytes, rowBytes));
            }

            token.ThrowIfCancellationRequested();
            var frame = PooledImageFrame.Create(owner, width, height, rowBytes, format, size);
            owner = null; // 成功后由 frame 管理，失败或取消仍由 finally 释放。
            return frame;
        }
        finally { owner?.Dispose(); }
    }
}
