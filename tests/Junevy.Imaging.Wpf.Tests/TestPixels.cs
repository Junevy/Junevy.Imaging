using Junevy.Imaging.Frame;
using Junevy.Imaging.Mask;

namespace Junevy.Imaging.Wpf.Tests;

/// <summary>测试读取像素的入口：帧和掩膜只能经租约读取，这里在租约内复制一份供断言使用。</summary>
internal static class TestPixels
{
    public static ReadOnlyMemory<byte> Pixels(this IImageFrame frame)
    {
        using var lease = frame.AcquireLease();
        return lease.Memory.ToArray();
    }

    public static ReadOnlyMemory<byte> Pixels(this IImageMask mask)
    {
        using var lease = mask.AcquireLease();
        return lease.Memory.ToArray();
    }
}
