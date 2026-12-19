using System.Runtime.CompilerServices;
using Junevy.Imaging.Editing;

namespace Junevy.Imaging.Wpf.Rendering;

/// <summary>只在 UI 线程同步借用笔刷和预览位图。图像租约、视口采样与位图寿命统一由场景呈现器管理。</summary>
internal readonly record struct EditorRaster(IMaskEditTarget? Target, ReadOnlyMemory<byte> EffectiveBits)
{
    // 调色板下标：灰度占低 8 位，其上两位标记“已涂”和“在有效区域内”。
    private const int PaintedFlag = 256, EffectiveFlag = 512;

    /// <summary>
    /// 二值掩膜（或没有掩膜）时一个像素只有 灰度 × 已涂 × 有效区域 共 1024 种结果，
    /// 用 <see cref="Compose"/> 预先算好，逐像素查表，不做除法。
    /// </summary>
    private static readonly uint[] BinaryPalette = BuildBinaryPalette();

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void BlendRow(Span<uint> output, ReadOnlySpan<int> columns, ReadOnlySpan<byte> gray,
        int sourceY, int width)
    {
        var packedStride = BinaryMaskBitmap.Stride(width);
        var effective = EffectiveBits.IsEmpty ? default : EffectiveBits.Span.Slice(sourceY * packedStride, packedStride);
        if (Target is not null and not MaskBrushEditor)
            RenderTargetRow(output, columns, gray, Target, sourceY, effective);
        else
            RenderBinaryRow(output, columns, gray,
                Target is MaskBrushEditor binary ? binary.Memory.Span.Slice(sourceY * width, width) : default, effective);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void RenderBinaryRow(Span<uint> output, ReadOnlySpan<int> columns, ReadOnlySpan<byte> gray,
        ReadOnlySpan<byte> mask, ReadOnlySpan<byte> effective)
    {
        // 落笔后有效预览立即失效，连续笔画的热路径只需读灰度和二值掩膜。
        if (effective.IsEmpty && !mask.IsEmpty)
        {
            for (var x = 0; x < output.Length; x++)
            {
                int column = columns[x];
                output[x] = BinaryPalette[gray[column] | (mask[column] == 0 ? 0 : PaintedFlag)];
            }
            return;
        }
        for (var x = 0; x < output.Length; x++)
        {
            var column = columns[x];
            int index = gray[column];
            if (!mask.IsEmpty && mask[column] != 0) index |= PaintedFlag;
            if (!effective.IsEmpty && BinaryMaskBitmap.IsSet(effective, column)) index |= EffectiveFlag;
            output[x] = BinaryPalette[index];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void RenderTargetRow(Span<uint> output, ReadOnlySpan<int> columns, ReadOnlySpan<byte> gray,
        IMaskEditTarget target, int sourceY, ReadOnlySpan<byte> effective)
    {
        for (var x = 0; x < output.Length; x++)
        {
            var column = columns[x];
            output[x] = Compose(gray[column], target.GetDisplayColor(column, sourceY),
                !effective.IsEmpty && BinaryMaskBitmap.IsSet(effective, column));
        }
    }

    /// <summary>
    /// 一个显示像素的颜色只在这里决定：灰度先按掩膜显示色的 alpha 混合，
    /// 在有效区域内再整体压暗并偏绿。返回 Bgra32 像素值（内存顺序 B、G、R、A）。
    /// </summary>
    private static uint Compose(int gray, uint overlayArgb, bool effective)
    {
        int r = gray, g = gray, b = gray;
        var alpha = (int)(overlayArgb >> 24);
        if (alpha != 0)
        {
            r = (r * (255 - alpha) + (int)((overlayArgb >> 16) & 255) * alpha) / 255;
            g = (g * (255 - alpha) + (int)((overlayArgb >> 8) & 255) * alpha) / 255;
            b = (b * (255 - alpha) + (int)(overlayArgb & 255) * alpha) / 255;
        }
        if (effective)
        {
            r = r * 65 / 100;
            b = b * 65 / 100;
            g = (g * 65 + 255 * 35) / 100;
        }
        return 0xFF000000u | (uint)(r << 16) | (uint)(g << 8) | (uint)b;
    }

    private static uint[] BuildBinaryPalette()
    {
        var palette = new uint[1024];
        for (var index = 0; index < palette.Length; index++)
            palette[index] = Compose(index & 255,
                (index & PaintedFlag) != 0 ? MaskBrushEditor.PaintedColorArgb : 0u,
                (index & EffectiveFlag) != 0);
        return palette;
    }
}
