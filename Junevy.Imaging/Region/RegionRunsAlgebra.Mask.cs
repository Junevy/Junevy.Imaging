using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Junevy.Imaging.Region;

public static partial class RegionRunsAlgebra
{
    /// <summary>
    /// 从 8 位掩膜读出行程：非 0 像素属于区域。掩膜是一块 <paramref name="width"/>×<paramref name="height"/> 的子图
    /// （行跨度 <paramref name="stride"/>，允许行尾填充），左上角位于图像坐标 (<paramref name="originRow"/>, <paramref name="originColumn"/>)，
    /// 输出行程按图像坐标给出并已规范化。
    /// <para>
    /// 逐行按 32/16 像素一块取命中位图、按位找段的起止（与 灰度阈值扫描 同一个扫描，区间 [1, 255]），
    /// 向量化并自带标量回退，符合分册 07 对自写像素扫描的要求（不逐像素调用）。
    /// 算子只把外接框那一块栅格化，因此这里的掩膜通常远小于整图。
    /// </para>
    /// </summary>
    public static ImageRuns FromMask(
        ReadOnlySpan<byte> mask,
        int width,
        int height,
        int stride,
        int originRow = 0,
        int originColumn = 0)
    {
        ValidateMaskLayout(mask.Length, width, height, stride);
        if (width == 0 || height == 0)
            return ImageRuns.Empty;
        _ = checked(originRow + height - 1);
        _ = checked(originColumn + width - 1);

        // 非 0 即命中 = 区间 [1, 255]：与阈值共用同一个位图扫描（FromGrayRange）。
        var builder = new RunsBuilder(height);
        for (var y = 0; y < height; y++)
            ScanRange(ref builder, mask.Slice(y * stride, width), originRow + y, originColumn, 1, 255);
        return builder.Build();
    }

    /// <summary>
    /// 把行程画进 8 位掩膜（<see cref="FromMask"/> 的逆运算）：落在掩膜内的像素写 <paramref name="value"/>，掩膜外的部分裁掉，
    /// 其余像素不改动（调用方负责先清零）。按段 <see cref="Span{T}.Fill"/>，向量化写入。
    /// </summary>
    public static void ToMask(
        ImageRuns runs,
        Span<byte> mask,
        int width,
        int height,
        int stride,
        int originRow = 0,
        int originColumn = 0,
        byte value = 255)
    {
        ArgumentNullException.ThrowIfNull(runs);
        ValidateMaskLayout(mask.Length, width, height, stride);
        var r = runs.Rows; var c1 = runs.ColumnStarts; var c2 = runs.ColumnEnds;
        for (var i = 0; i < runs.Count; i++)
        {
            var y = (long)r[i] - originRow;
            if (y < 0 || y >= height)
            {
                continue;
            }

            var start = Math.Max((long)c1[i] - originColumn, 0);
            var end = Math.Min((long)c2[i] - originColumn, width - 1);
            if (start > end)
            {
                continue;
            }

            mask.Slice((int)y * stride + (int)start, (int)(end - start + 1)).Fill(value);
        }
    }

    /// <summary>
    /// 把行程<b>以外</b>的像素写成 <paramref name="value"/>（输出帧"域外置 0"用）：<paramref name="pixels"/> 是整张
    /// <paramref name="width"/>×<paramref name="height"/> 图像（行跨度 <paramref name="stride"/> 字节，每像素
    /// <paramref name="bytesPerPixel"/> 字节），行程按图像坐标给出，超出图像的部分忽略。
    /// 逐行按段之间的空隙 <see cref="Span{T}.Fill"/>，向量化写入；多字节像素的每个字节都写 <paramref name="value"/>。
    /// </summary>
    /// <param name="runs">必须已规范化（按行、列有序且互不重叠，<see cref="Normalize"/> 的输出）；乱序时抛 <see cref="ArgumentException"/>。</param>
    public static void FillOutside(
        ImageRuns runs,
        Span<byte> pixels,
        int width,
        int height,
        int stride,
        int bytesPerPixel,
        byte value = 0)
    {
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytesPerPixel);
        var rowBytes = checked(width * bytesPerPixel);
        ValidateMaskLayout(pixels.Length, rowBytes, height, stride);
        var r = runs.Rows; var c1 = runs.ColumnStarts; var c2 = runs.ColumnEnds;
        var i = 0;
        long previousRow = long.MinValue, previousEnd = long.MinValue;
        for (var y = 0; y < height; y++)
        {
            var line = pixels.Slice(y * stride, rowBytes);
            var cursor = 0; // 本行下一个待写的列
            for (; i < runs.Count && r[i] <= y; i++)
            {
                if (r[i] < previousRow || (r[i] == previousRow && c1[i] <= previousEnd))
                {
                    throw new ArgumentException("行程必须已规范化（按行、列有序且互不重叠）。", nameof(runs));
                }

                previousRow = r[i];
                previousEnd = c2[i];
                if (r[i] < y)
                {
                    continue; // 图像上方的行
                }

                var start = (int)Math.Clamp((long)c1[i], 0, width);
                var end = (int)Math.Clamp((long)c2[i] + 1, 0, width); // 不含
                if (start > cursor)
                {
                    line.Slice(cursor * bytesPerPixel, (start - cursor) * bytesPerPixel).Fill(value);
                }

                cursor = Math.Max(cursor, end);
            }

            if (cursor < width)
            {
                line[(cursor * bytesPerPixel)..].Fill(value);
            }
        }
    }

    internal static void ValidateMaskLayout(int length, int width, int height, int stride)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        if (stride < width)
        {
            throw new ArgumentOutOfRangeException(nameof(stride), stride, "掩膜行跨度不能小于宽度。");
        }

        // 最后一行只需要 width 个字节，允许缓冲区不带最后一行的行尾填充。
        var required = height == 0 ? 0 : (long)(height - 1) * stride + width;
        if (length < required)
        {
            throw new ArgumentException($"掩膜缓冲区长度 {length} 小于 {width}x{height}（行跨度 {stride}）所需的 {required} 字节。");
        }
    }

    /// <summary>
    /// 扫描一段像素，把落在 [min, max] 内的连续段追加为行程（列号加 <paramref name="columnOffset"/>）。
    /// <para>
    /// 写法（与 HALCON <c>threshold</c> 一样直接产出行程，不经掩膜）：每次取 32 个（或 16 个）像素，
    /// 用 <c>(v - min) &lt;= (max - min)</c> 的无符号比较得到命中位图，与"上一位"异或得到状态翻转位，
    /// 再用 <see cref="BitOperations.TrailingZeroCount(uint)"/> 逐个取翻转位置作为段的起止。
    /// 每块固定一次比较与一次取符号位，每个段两次位运算，与段的长短无关：长段（工件图）整块跳过，
    /// 短段密集（噪声图）也不像 <c>IndexOfAnyInRange</c> 那样每段付一次调用与向量化起步开销。
    /// 无 SIMD 时走标量回退（分册 07）。
    /// </para>
    /// </summary>
    internal static void ScanRange(ref RunsBuilder builder, ReadOnlySpan<byte> segment, int row, int columnOffset, byte min, byte max)
    {
        ref var origin = ref MemoryMarshal.GetReference(segment);
        var length = segment.Length;
        var range = (byte)(max - min);
        var x = 0;
        var start = -1; // >= 0 表示正处于一段命中之中，值为段起点

        if (Vector256.IsHardwareAccelerated && length >= Vector256<byte>.Count)
        {
            var vMin = Vector256.Create(min);
            var vRange = Vector256.Create(range);
            for (; x <= length - Vector256<byte>.Count; x += Vector256<byte>.Count)
            {
                var v = Vector256.LoadUnsafe(ref origin, (nuint)x);
                var hits = Vector256.LessThanOrEqual(v - vMin, vRange).ExtractMostSignificantBits();
                EmitTransitions(ref builder, hits, uint.MaxValue, start >= 0 ? 1u : 0u, x, row, columnOffset, ref start);
            }
        }

        if (Vector128.IsHardwareAccelerated && length - x >= Vector128<byte>.Count)
        {
            var vMin = Vector128.Create(min);
            var vRange = Vector128.Create(range);
            for (; x <= length - Vector128<byte>.Count; x += Vector128<byte>.Count)
            {
                var v = Vector128.LoadUnsafe(ref origin, (nuint)x);
                var hits = Vector128.LessThanOrEqual(v - vMin, vRange).ExtractMostSignificantBits();
                EmitTransitions(ref builder, hits, 0xFFFFu, start >= 0 ? 1u : 0u, x, row, columnOffset, ref start);
            }
        }

        // 尾部与无 SIMD 的标量回退。
        for (; x < length; x++)
        {
            var hit = (byte)(Unsafe.Add(ref origin, x) - min) <= range;
            if (hit)
            {
                if (start < 0) start = x;
            }
            else if (start >= 0)
            {
                builder.Add(row, columnOffset + start, columnOffset + x - 1);
                start = -1;
            }
        }

        if (start >= 0)
            builder.Add(row, columnOffset + start, columnOffset + length - 1);
    }

    /// <summary>
    /// 一块命中位图（第 i 位 = 第 <paramref name="blockStart"/>+i 个像素命中）里的段起止。
    /// <paramref name="carry"/> 是块前一像素是否命中；翻转位 = (hits ^ ((hits &lt;&lt; 1) | carry)) &amp; <paramref name="blockMask"/>
    /// （16 位的块要截掉移出块外的那一位，否则块末像素命中会被当成第 16 位的翻转）。
    /// <para>
    /// 翻转位必然"起、止"交替出现：块首若处于段中，第一个翻转是上一段的终点；之后成对取出（起、止）直接写一段，
    /// 不逐位判断是起还是止，也不逐段检查容量与相邻合并（同一行内扫描出的段彼此不相邻）。噪声图上每段约 10 ns → 约 3 ns。
    /// </para>
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EmitTransitions(ref RunsBuilder builder, uint hits, uint blockMask, uint carry, int blockStart, int row, int columnOffset, ref int start)
    {
        var flips = (hits ^ ((hits << 1) | carry)) & blockMask;
        if (flips == 0)
            return;

        // 一块至多 32 个翻转、16 段（再加跨块收尾的一段）。
        builder.EnsureCapacity(17);
        var origin = columnOffset + blockStart;
        if (start >= 0)
        {
            builder.AppendUnchecked(row, columnOffset + start, origin + BitOperations.TrailingZeroCount(flips) - 1);
            start = -1;
            flips &= flips - 1;
        }

        while (flips != 0)
        {
            var first = BitOperations.TrailingZeroCount(flips);
            flips &= flips - 1;
            if (flips == 0)
            {
                start = blockStart + first; // 段延续到下一块
                return;
            }

            builder.AppendUnchecked(row, origin + first, origin + BitOperations.TrailingZeroCount(flips) - 1);
            flips &= flips - 1;
        }
    }
}
