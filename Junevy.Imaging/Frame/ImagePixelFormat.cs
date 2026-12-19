namespace Junevy.Imaging.Frame;

/// <summary>
/// Describes the byte layout of a workflow image frame. The enum is kept
/// independent from camera SDK pixel-format enums so non-camera producers do
/// not acquire a vendor dependency.
/// </summary>
public enum ImagePixelFormat
{
    Mono8,
    Mono16,
    Rgb24,
    Bgr24
}

/// <summary>每种像素格式的字节布局只在这里决定。</summary>
public static class ImagePixelFormatLayout
{
    public static int BytesPerPixel(this ImagePixelFormat format)
        => format switch
        {
            ImagePixelFormat.Mono8 => 1,
            ImagePixelFormat.Mono16 => 2,
            ImagePixelFormat.Rgb24 or ImagePixelFormat.Bgr24 => 3,
            _ => throw new ArgumentOutOfRangeException(nameof(format))
        };
}
