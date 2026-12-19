using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Junevy.Imaging.Frame;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Junevy.Imaging.Wpf.Rendering;

/// <summary>
/// 共享的屏幕栅格视口光栅化器：工作流与示教共用，
/// 仅按屏幕分辨率栅格化当前可见区域，复用 <see cref="WriteableBitmap"/> 与列/行查找表，
/// 平移缩放期间不产生每帧大对象堆分配。
/// </summary>
internal sealed class ViewportRasterizer : IDisposable
{
    public const int MaxRasterSide = 4096;

    /// <summary>单次栅格化计算出的视口采样参数，全部为值类型。</summary>
    public readonly record struct RasterPlan(
        int Left,
        int Top,
        int Right,
        int Bottom,
        int AreaWidth,
        int AreaHeight,
        int RasterWidth,
        int RasterHeight);

    /// <summary>直接向锁定后的 Bgra32 后台缓冲写入像素的委托。</summary>
    public unsafe delegate void BufferWriter(
        byte* backBuffer,
        int backBufferStride,
        RasterPlan plan,
        ReadOnlyMemory<int> sourceColumns,
        ReadOnlyMemory<int> sourceRows);

    private DrawingGroup? drawing = new();
    private WriteableBitmap? bitmap;
    // 每个输出列/行对应的原图坐标；一次渲染算一遍，复用数组，最多 MaxRasterSide 项。
    private int[] sourceColumns = [];
    private int[] sourceRows = [];

    public ViewportRasterizer() => Image = new DrawingImage(drawing);

    public DrawingImage Image { get; private set; }

    public int RasterPixelCount => bitmap is null ? 0 : bitmap.PixelWidth * bitmap.PixelHeight;

    /// <summary>供单元测试读取当前光栅后台位图以校验边界像素。</summary>
    internal WriteableBitmap? CurrentBitmap => bitmap;

    /// <summary>最近一次成功光栅化覆盖的图像边缘坐标范围；清空或无可见内容时为 <see cref="Rect.Empty"/>。</summary>
    internal Rect DrawnBounds { get; private set; } = Rect.Empty;

    /// <summary>清空调色板绘制内容（不释放自身，可继续用于下一帧）。</summary>
    public void Clear()
    {
        if (drawing is null) return;
        using var context = drawing.Open();
        bitmap = null;
        DrawnBounds = Rect.Empty;
    }

    /// <summary>
    /// 按给定内容边界与可见矩形计算屏幕栅格计划，复用后台位图并调用 <paramref name="writer"/> 填充像素。
    /// 内容边界允许带非零偏移（例如独立浏览区域时按 <see cref="Junevy.Imaging.Region.RegionBounds"/> 定位）。
    /// </summary>
    /// <param name="maxScale">
    /// 光栅相对原图的最大采样倍率。只画原图像素的调用方传 1：放大时按原图分辨率栅格化、由 WPF 最近邻放大，像素最少；
    /// 需要恒定屏幕线宽的叠加（区域 2px 轮廓）传 <see cref="double.PositiveInfinity"/>，放大时按屏幕分辨率栅格化。
    /// 两种情况下光栅像素都不超过可见视口的设备像素数（另受 <see cref="MaxRasterSide"/> 约束），内存不随放大倍率增长。
    /// </param>
    public unsafe bool Render(Rect contentBounds, Rect visible, double screenScale, double maxScale, BufferWriter writer)
    {
        using var context = (drawing ?? throw new ObjectDisposedException(nameof(ViewportRasterizer))).Open();
        // 透明底保证 DrawingImage 的范围始终是完整内容区域，与当前可见区域无关。
        if (!contentBounds.IsEmpty && contentBounds.Width > 0 && contentBounds.Height > 0)
            context.DrawRectangle(Brushes.Transparent, null, contentBounds);

        visible.Intersect(contentBounds);
        if (visible.IsEmpty || visible.Width <= 0 || visible.Height <= 0)
        {
            bitmap = null;
            DrawnBounds = Rect.Empty;
            return false;
        }

        var contentLeft = (int)Math.Floor(contentBounds.Left);
        var contentTop = (int)Math.Floor(contentBounds.Top);
        var contentRight = (int)Math.Ceiling(contentBounds.Right);
        var contentBottom = (int)Math.Ceiling(contentBounds.Bottom);

        var left = Math.Max(contentLeft, (int)Math.Floor(visible.Left));
        var top = Math.Max(contentTop, (int)Math.Floor(visible.Top));
        var right = Math.Min(contentRight, (int)Math.Ceiling(visible.Right));
        var bottom = Math.Min(contentBottom, (int)Math.Ceiling(visible.Bottom));
        var areaWidth = right - left;
        var areaHeight = bottom - top;
        if (areaWidth <= 0 || areaHeight <= 0)
        {
            bitmap = null;
            DrawnBounds = Rect.Empty;
            return false;
        }

        var scale = Math.Clamp(screenScale, .001, Math.Max(.001, maxScale));
        var width = Math.Clamp((int)Math.Ceiling(areaWidth * scale), 1, MaxRasterSide);
        var height = Math.Clamp((int)Math.Ceiling(areaHeight * scale), 1, MaxRasterSide);
        if (bitmap is null || bitmap.PixelWidth != width || bitmap.PixelHeight != height)
            bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);

        if (sourceColumns.Length < width) sourceColumns = new int[width];
        if (sourceRows.Length < height) sourceRows = new int[height];

        var columns = sourceColumns.AsSpan(0, width);
        for (var x = 0; x < width; x++)
            columns[x] = Math.Min(right - 1, left + (int)((x + .5) * areaWidth / width));

        var rows = sourceRows.AsSpan(0, height);
        for (var y = 0; y < height; y++)
            rows[y] = Math.Min(bottom - 1, top + (int)((y + .5) * areaHeight / height));

        var plan = new RasterPlan(left, top, right, bottom, areaWidth, areaHeight, width, height);
        var columnsMem = sourceColumns.AsMemory(0, width);
        var rowsMem = sourceRows.AsMemory(0, height);
        bitmap.Lock();
        try
        {
            writer((byte*)bitmap.BackBuffer, bitmap.BackBufferStride, plan, columnsMem, rowsMem);
            bitmap.AddDirtyRect(new Int32Rect(0, 0, width, height));
        }
        finally
        {
            bitmap.Unlock();
        }

        var drawn = new Rect(left, top, areaWidth, areaHeight);
        DrawnBounds = drawn;
        context.DrawImage(bitmap, drawn);
        return true;
    }

    /// <summary>
    /// 把列连续源图像一行像素（1:1 或无轮廓放大按原图分辨率光栅化）写入 Bgra32 输出行，使用 SIMD 批量展开。
    /// </summary>
    public static void BlitContiguousImageRow(
        Span<uint> output,
        ReadOnlySpan<byte> framePixels,
        int sourceRow,
        int startColumn,
        int stride,
        ImagePixelFormat format)
    {
        var width = output.Length;
        if (width == 0) return;

        switch (format)
        {
            case ImagePixelFormat.Mono8:
            {
                var src = framePixels.Slice(sourceRow * stride + startColumn, width);
                ref byte srcRef = ref MemoryMarshal.GetReference(src);
                ref uint dstRef = ref MemoryMarshal.GetReference(output);
                int x = 0;
                if (Ssse3.IsSupported && width >= 16)
                {
                    // 一次加载 16 个灰度字节，经 4 次字节重排写出 16 个 Bgra32 像素（恰好 64 字节完整缓存行）。
                    var s0 = Vector128.Create((byte)0, 0, 0, 0x80, 1, 1, 1, 0x80, 2, 2, 2, 0x80, 3, 3, 3, 0x80);
                    var s1 = Vector128.Create((byte)4, 4, 4, 0x80, 5, 5, 5, 0x80, 6, 6, 6, 0x80, 7, 7, 7, 0x80);
                    var s2 = Vector128.Create((byte)8, 8, 8, 0x80, 9, 9, 9, 0x80, 10, 10, 10, 0x80, 11, 11, 11, 0x80);
                    var s3 = Vector128.Create((byte)12, 12, 12, 0x80, 13, 13, 13, 0x80, 14, 14, 14, 0x80, 15, 15, 15, 0x80);
                    var alpha = Vector128.Create(0xFF000000u).AsByte();
                    int limit = width - 16;
                    for (; x <= limit; x += 16)
                    {
                        var v = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcRef, x));
                        (Ssse3.Shuffle(v, s0) | alpha).AsUInt32().StoreUnsafe(ref Unsafe.Add(ref dstRef, x));
                        (Ssse3.Shuffle(v, s1) | alpha).AsUInt32().StoreUnsafe(ref Unsafe.Add(ref dstRef, x + 4));
                        (Ssse3.Shuffle(v, s2) | alpha).AsUInt32().StoreUnsafe(ref Unsafe.Add(ref dstRef, x + 8));
                        (Ssse3.Shuffle(v, s3) | alpha).AsUInt32().StoreUnsafe(ref Unsafe.Add(ref dstRef, x + 12));
                    }
                }
                for (; x < width; x++)
                {
                    uint g = Unsafe.Add(ref srcRef, x);
                    Unsafe.Add(ref dstRef, x) = 0xFF000000u | (g << 16) | (g << 8) | g;
                }
                break;
            }

            case ImagePixelFormat.Rgb24:
            {
                var src = framePixels.Slice(sourceRow * stride + startColumn * 3, width * 3);
                ref byte srcRef = ref MemoryMarshal.GetReference(src);
                ref uint dstRef = ref MemoryMarshal.GetReference(output);
                int x = 0;
                if (Ssse3.IsSupported && width >= 6)
                {
                    // 每次读取 16 字节（覆盖 4 像素 = 12 字节 + 4 字节安全余量），保证不越界。
                    var shuffle = Vector128.Create(
                        (byte)2, 1, 0, 0x80,
                        5, 4, 3, 0x80,
                        8, 7, 6, 0x80,
                        11, 10, 9, 0x80);
                    var alpha = Vector128.Create(0xFF000000u).AsByte();
                    int limit = width - 6;
                    for (; x <= limit; x += 4)
                    {
                        var v = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcRef, x * 3));
                        var bgra = Ssse3.Shuffle(v, shuffle) | alpha;
                        bgra.AsUInt32().StoreUnsafe(ref Unsafe.Add(ref dstRef, x));
                    }
                }
                for (; x < width; x++)
                {
                    var idx = x * 3;
                    Unsafe.Add(ref dstRef, x) = 0xFF000000u
                        | ((uint)Unsafe.Add(ref srcRef, idx) << 16)
                        | ((uint)Unsafe.Add(ref srcRef, idx + 1) << 8)
                        | Unsafe.Add(ref srcRef, idx + 2);
                }
                break;
            }

            case ImagePixelFormat.Bgr24:
            {
                var src = framePixels.Slice(sourceRow * stride + startColumn * 3, width * 3);
                ref byte srcRef = ref MemoryMarshal.GetReference(src);
                ref uint dstRef = ref MemoryMarshal.GetReference(output);
                int x = 0;
                if (Ssse3.IsSupported && width >= 6)
                {
                    var shuffle = Vector128.Create(
                        (byte)0, 1, 2, 0x80,
                        3, 4, 5, 0x80,
                        6, 7, 8, 0x80,
                        9, 10, 11, 0x80);
                    var alpha = Vector128.Create(0xFF000000u).AsByte();
                    int limit = width - 6;
                    for (; x <= limit; x += 4)
                    {
                        var v = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcRef, x * 3));
                        var bgra = Ssse3.Shuffle(v, shuffle) | alpha;
                        bgra.AsUInt32().StoreUnsafe(ref Unsafe.Add(ref dstRef, x));
                    }
                }
                for (; x < width; x++)
                {
                    var idx = x * 3;
                    Unsafe.Add(ref dstRef, x) = 0xFF000000u
                        | ((uint)Unsafe.Add(ref srcRef, idx + 2) << 16)
                        | ((uint)Unsafe.Add(ref srcRef, idx + 1) << 8)
                        | Unsafe.Add(ref srcRef, idx);
                }
                break;
            }

            default:
                output.Clear();
                break;
        }
    }

    /// <summary>把源图像一行像素采样写入 Bgra32 输出行，支持 Mono8、Rgb24 与 Bgr24。</summary>
    public static void BlitImageRow(
        Span<uint> output,
        ReadOnlySpan<int> sourceColumns,
        ReadOnlySpan<byte> framePixels,
        int sourceRow,
        int stride,
        ImagePixelFormat format)
    {
        var rowOffset = sourceRow * stride;
        switch (format)
        {
            case ImagePixelFormat.Mono8:
                var gray = framePixels.Slice(rowOffset, stride);
                for (var x = 0; x < output.Length; x++)
                {
                    uint g = gray[sourceColumns[x]];
                    output[x] = 0xFF000000u | (g << 16) | (g << 8) | g;
                }
                break;

            case ImagePixelFormat.Rgb24:
                var rgb = framePixels.Slice(rowOffset, stride);
                for (var x = 0; x < output.Length; x++)
                {
                    var idx = sourceColumns[x] * 3;
                    output[x] = 0xFF000000u
                        | ((uint)rgb[idx] << 16)
                        | ((uint)rgb[idx + 1] << 8)
                        | rgb[idx + 2];
                }
                break;

            case ImagePixelFormat.Bgr24:
                var bgr = framePixels.Slice(rowOffset, stride);
                for (var x = 0; x < output.Length; x++)
                {
                    var idx = sourceColumns[x] * 3;
                    output[x] = 0xFF000000u
                        | ((uint)bgr[idx + 2] << 16)
                        | ((uint)bgr[idx + 1] << 8)
                        | bgr[idx];
                }
                break;

            default:
                output.Clear();
                break;
        }
    }

    /// <summary>颜色转 Bgra32（内存中按 B、G、R、A 字节序，uint 为 0xAARRGGBB）。</summary>
    public static uint ToBgra32(Color color)
        => ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;

    /// <summary>把半透明源色 alpha 混合到不透明 Bgra32 目标像素上。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public static uint BlendOverOpaque(uint dstBgra, byte r, byte g, byte b, byte alpha)
    {
        if (alpha == 0) return dstBgra;
        if (alpha == 255) return 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
        var inv = 255 - alpha;
        var dr = (int)((dstBgra >> 16) & 255);
        var dg = (int)((dstBgra >> 8) & 255);
        var db = (int)(dstBgra & 255);
        var nr = (dr * inv + r * alpha + 127) / 255;
        var ng = (dg * inv + g * alpha + 127) / 255;
        var nb = (db * inv + b * alpha + 127) / 255;
        return 0xFF000000u | ((uint)nr << 16) | ((uint)ng << 8) | (uint)nb;
    }

    // Releasing references needs no dispatcher access; never mutate a displayed DrawingGroup here.
    public void Dispose()
    {
        drawing = null;
        bitmap = null;
        DrawnBounds = Rect.Empty;
        Image = null!;
    }
}
