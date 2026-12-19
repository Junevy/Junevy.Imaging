using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Windows;
using System.Windows.Media;
using Junevy.Imaging.Annotation;
using Junevy.Imaging.Editing;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Region;

namespace Junevy.Imaging.Wpf.Rendering;

/// <summary>
/// 场景光栅层呈现器：基于共享的 <see cref="ViewportRasterizer"/> 按屏幕栅格一次合成底图、
/// 处理域（2px 屏幕轮廓与域外压暗）、结果区域（逐对象按分到的数据色画 2px 屏幕轮廓或实心填充）与填充类图形叠加。
/// <para>
/// 内存与性能纪律：不展开原图分辨率掩膜；大视口按行带并行合成（外层行带并行、行带内按图层推进，
/// 轮廓采用拉式边界判定），每个工作线程仅从 <see cref="ArrayPool{T}.Shared"/> 复用 1 份 4 行窗口缓冲，
/// 渲染在 UI 线程同步等待所有行带完成后才 <c>Unlock</c> 位图，不向工作线程暴露任何 WPF 对象。
/// </para>
/// </summary>
internal sealed class SceneRasterPresenter : IDisposable
{
    /// <summary>光栅输出像素数达到此阈值时启用行带并行；小图直接串行以避免并行调度开销。</summary>
    internal const int ParallelPixelThreshold = 500_000;

    internal readonly record struct FilledLayer(IndexedImageRuns Runs, AnnotationColor Color, byte Opacity);

    private readonly record struct PreparedRegion(
        IndexedImageRuns Runs,
        uint Color,
        int X0,
        int X1,
        int Y0,
        int Y1,
        int OutX1,
        int OutY1,
        bool Fill,
        bool DimOutside,
        byte Opacity = 255);

    private readonly record struct PreparedFilled(
        IndexedImageRuns Runs,
        AnnotationColor Color,
        uint OpaqueBgra,
        byte Opacity,
        int Y0,
        int Y1);

    private readonly struct RenderContext
    {
        public required nint BackBufferAddr { get; init; }
        public required int BackBufferStride { get; init; }
        public required ViewportRasterizer.RasterPlan Plan { get; init; }
        public required bool Reduced { get; init; }
        public required ReadOnlyMemory<int> Columns { get; init; }
        public required ReadOnlyMemory<int> Rows { get; init; }
        public required bool HasFrame { get; init; }
        public required ReadOnlyMemory<byte> FrameMemory { get; init; }
        public required int FrameWidth { get; init; }
        public required int FrameStride { get; init; }
        public required ImagePixelFormat FrameFormat { get; init; }
        public required bool UseBinaryEditor { get; init; }
        public required ReadOnlyMemory<byte> BrushMask { get; init; }
        public required ReadOnlyMemory<byte> EffectiveBits { get; init; }
        public required EditorRaster? SerialCustomEditor { get; init; }
        public required PreparedRegion[] RegionLayers { get; init; }
        public required int RegionLayerCount { get; init; }
        public required PreparedFilled[] FilledLayers { get; init; }
        public required int FilledLayerCount { get; init; }
    }

    private readonly ViewportRasterizer rasterizer = new();

    public DrawingImage Image => rasterizer.Image;

    public int RasterPixelCount => rasterizer.RasterPixelCount;

    internal System.Windows.Media.Imaging.WriteableBitmap? CurrentBitmap => rasterizer.CurrentBitmap;

    internal Rect DrawnBounds => rasterizer.DrawnBounds;

    public void Clear() => rasterizer.Clear();

    /// <summary>
    /// 按给定内容范围、可见视野与屏幕缩放比栅格化一帧。
    /// <paramref name="frame"/> 为 null 时（独立浏览区域）以透明底绘制区域。
    /// </summary>
    public unsafe bool Render(
        IImageFrame? frame,
        Rect contentBounds,
        Rect visible,
        double screenScale,
        SceneOverlayLoader.Overlays overlays,
        bool fillRegions,
        EditorRaster? editor = null)
    {
        if (contentBounds.IsEmpty || contentBounds.Width <= 0 || contentBounds.Height <= 0)
        {
            rasterizer.Clear();
            return false;
        }

        IImageFrameLease? lease = null;
        try
        {
            ReadOnlyMemory<byte> frameMemory = default;
            var frameWidth = 0;
            var frameStride = 0;
            var format = ImagePixelFormat.Mono8;
            if (frame is not null)
            {
                try
                {
                    lease = frame.AcquireLease();
                    frameMemory = lease.Memory;
                    frameWidth = frame.Width;
                    frameStride = frame.Stride;
                    format = frame.PixelFormat;
                }
                catch (ObjectDisposedException)
                {
                    // 底图已随上一轮结果退休：跳过本次绘制，避免崩溃。
                    rasterizer.Clear();
                    return false;
                }
            }

            // 区域轮廓要在任意缩放下恒为 2 个屏幕像素（D6），放大时必须按屏幕分辨率栅格化；
            // 没有轮廓要画时只画原图像素，按原图分辨率栅格化即可，像素最少。
            var domainRuns = overlays.Domain;
            var regionRuns = overlays.Regions;
            var filledAnnotations = overlays.Filled;
            var hasOutline = overlays.NeedsScreenOutline(fillRegions);
            var maxScale = hasOutline ? double.PositiveInfinity : 1;
            var domainBgra = ToOpaqueBgra(OverlayPalette.Domain);
            var hasFrame = lease is not null;

            // 在 UI 线程提前解包编辑光栅：MaskBrushEditor 的 Memory 与 EffectiveBits 可安全并发只读；
            // 其他自定义 IMaskEditTarget 线程语义未知，保持串行。
            var useBinaryEditor = false;
            ReadOnlyMemory<byte> brushMask = default;
            ReadOnlyMemory<byte> effectiveBits = default;
            EditorRaster? serialCustomEditor = null;
            if (hasFrame && editor is { } edit && (edit.Target is not null || !edit.EffectiveBits.IsEmpty))
            {
                if (edit.Target is not null and not MaskBrushEditor)
                {
                    serialCustomEditor = edit;
                }
                else
                {
                    useBinaryEditor = true;
                    brushMask = edit.Target is MaskBrushEditor binary ? binary.Memory : default;
                    effectiveBits = edit.EffectiveBits;
                }
            }

            return rasterizer.Render(contentBounds, visible, screenScale, maxScale,
                (backBuffer, backBufferStride, plan, columnsMem, rowsMem) =>
                {
                    var reduced = plan.RasterWidth < plan.AreaWidth || plan.RasterHeight < plan.AreaHeight;
                    var columnsSpan = columnsMem.Span;
                    var rowsSpan = rowsMem.Span;

                    var maxRegionCount = domainRuns.Count + regionRuns.Count;
                    var preparedRegions = maxRegionCount > 0
                        ? ArrayPool<PreparedRegion>.Shared.Rent(maxRegionCount)
                        : [];
                    var preparedFilled = filledAnnotations.Count > 0
                        ? ArrayPool<PreparedFilled>.Shared.Rent(filledAnnotations.Count)
                        : [];

                    try
                    {
                        var regionCount = 0;
                        for (var i = 0; i < domainRuns.Count; i++)
                        {
                            if (TryPrepareRegion(domainRuns[i], domainBgra, fill: false, dimOutside: hasFrame,
                                    plan, reduced, columnsSpan, rowsSpan, out var item))
                                preparedRegions[regionCount++] = item;
                        }

                        for (var i = 0; i < regionRuns.Count; i++)
                        {
                            var layer = regionRuns[i];
                            if (TryPrepareRegion(layer.Runs, ToOpaqueBgra(layer.Color), fill: fillRegions || layer.Solid, dimOutside: false,
                                    plan, reduced, columnsSpan, rowsSpan, out var item))
                                preparedRegions[regionCount++] = item with { Opacity = layer.Opacity };
                        }

                        var filledCount = 0;
                        for (var i = 0; i < filledAnnotations.Count; i++)
                        {
                            var layer = filledAnnotations[i];
                            if (layer.Runs.IsEmpty || layer.Opacity == 0) continue;
                            var fy0 = LowerBound(rowsSpan, layer.Runs.MinRow);
                            var fy1 = UpperBound(rowsSpan, layer.Runs.MaxRow) - 1;
                            if (fy0 > fy1) continue;
                            preparedFilled[filledCount++] = new PreparedFilled(
                                layer.Runs, layer.Color, ToOpaqueBgra(layer.Color), layer.Opacity, fy0, fy1);
                        }

                        var ctx = new RenderContext
                        {
                            BackBufferAddr = (nint)backBuffer,
                            BackBufferStride = backBufferStride,
                            Plan = plan,
                            Reduced = reduced,
                            Columns = columnsMem,
                            Rows = rowsMem,
                            HasFrame = hasFrame,
                            FrameMemory = frameMemory,
                            FrameWidth = frameWidth,
                            FrameStride = frameStride,
                            FrameFormat = format,
                            UseBinaryEditor = useBinaryEditor,
                            BrushMask = brushMask,
                            EffectiveBits = effectiveBits,
                            SerialCustomEditor = serialCustomEditor,
                            RegionLayers = preparedRegions,
                            RegionLayerCount = regionCount,
                            FilledLayers = preparedFilled,
                            FilledLayerCount = filledCount,
                        };

                        var totalPixels = (long)plan.RasterWidth * plan.RasterHeight;
                        var maxParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
                        var canParallel = serialCustomEditor is null
                            && maxParallelism > 1
                            && totalPixels >= ParallelPixelThreshold
                            && plan.RasterHeight >= maxParallelism * 2;

                        if (!canParallel)
                        {
                            var scratchSize = (plan.RasterWidth + 2) * 4;
                            var scratch = ArrayPool<byte>.Shared.Rent(scratchSize);
                            try
                            {
                                RenderBand(in ctx, 0, plan.RasterHeight - 1, scratch);
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(scratch);
                            }
                        }
                        else
                        {
                            // 拆成并行度的 4 倍行带以平衡混合架构 CPU 快慢核负载；每个工作线程仅复用 1 份 4 行窗口。
                            var bandCount = Math.Min(plan.RasterHeight, maxParallelism * 4);
                            var scratchSize = (plan.RasterWidth + 2) * 4;
                            var options = new ParallelOptions { MaxDegreeOfParallelism = maxParallelism };

                            Parallel.For(
                                0,
                                bandCount,
                                options,
                                localInit: () => ArrayPool<byte>.Shared.Rent(scratchSize),
                                body: (band, _, scratch) =>
                                {
                                    var bandY0 = (int)((long)band * plan.RasterHeight / bandCount);
                                    var bandY1 = (int)((long)(band + 1) * plan.RasterHeight / bandCount) - 1;
                                    if (bandY0 <= bandY1)
                                        RenderBand(in ctx, bandY0, bandY1, scratch);
                                    return scratch;
                                },
                                localFinally: scratch => ArrayPool<byte>.Shared.Return(scratch));
                        }
                    }
                    finally
                    {
                        if (preparedRegions.Length > 0)
                            ArrayPool<PreparedRegion>.Shared.Return(preparedRegions, clearArray: true);
                        if (preparedFilled.Length > 0)
                            ArrayPool<PreparedFilled>.Shared.Return(preparedFilled, clearArray: true);
                    }
                });
        }
        finally
        {
            lease?.Dispose();
        }
    }

    private static bool TryPrepareRegion(
        IndexedImageRuns runs,
        uint color,
        bool fill,
        bool dimOutside,
        ViewportRasterizer.RasterPlan plan,
        bool reduced,
        ReadOnlySpan<int> columns,
        ReadOnlySpan<int> rows,
        out PreparedRegion prepared)
    {
        if (runs.IsEmpty && !dimOutside)
        {
            prepared = default;
            return false;
        }

        int x0, x1, y0, y1;
        if (dimOutside)
        {
            // 带域图像的域外也需要着色，不能按区域包围框裁掉。空域自然得到整幅暗化。
            x0 = y0 = 0;
            x1 = plan.RasterWidth - 1;
            y1 = plan.RasterHeight - 1;
        }
        else if (reduced)
        {
            int left = Math.Max(plan.Left, runs.MinColumn), right = Math.Min(plan.Right - 1, runs.MaxColumn);
            int top = Math.Max(plan.Top, runs.MinRow), bottom = Math.Min(plan.Bottom - 1, runs.MaxRow);
            if (left > right || top > bottom)
            {
                prepared = default;
                return false;
            }

            x0 = (int)((long)(left - plan.Left) * plan.RasterWidth / plan.AreaWidth);
            x1 = (int)(((long)(right + 1 - plan.Left) * plan.RasterWidth - 1) / plan.AreaWidth);
            y0 = (int)((long)(top - plan.Top) * plan.RasterHeight / plan.AreaHeight);
            y1 = (int)(((long)(bottom + 1 - plan.Top) * plan.RasterHeight - 1) / plan.AreaHeight);
        }
        else
        {
            x0 = LowerBound(columns, runs.MinColumn);
            x1 = UpperBound(columns, runs.MaxColumn) - 1;
            y0 = LowerBound(rows, runs.MinRow);
            y1 = UpperBound(rows, runs.MaxRow) - 1;
            if (x0 > x1 || y0 > y1)
            {
                prepared = default;
                return false;
            }
        }

        var outX1 = fill ? x1 : Math.Min(x1 + 1, plan.RasterWidth - 1);
        var outY1 = fill ? y1 : Math.Min(y1 + 1, plan.RasterHeight - 1);
        prepared = new PreparedRegion(runs, color, x0, x1, y0, y1, outX1, outY1, fill, dimOutside);
        return true;
    }

    /// <summary>
    /// 渲染单个行带 <c>[bandY0..bandY1]</c>：依次执行底图 → 处理域 → 相交结果区域 → 相交填充叠加。
    /// 不同行带互不重叠，可无锁并行。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void RenderBand(in RenderContext ctx, int bandY0, int bandY1, byte[] scratch)
    {
        var buffer = (byte*)ctx.BackBufferAddr;
        var backStride = ctx.BackBufferStride;
        var plan = ctx.Plan;
        var width = plan.RasterWidth;
        var columns = ctx.Columns.Span;
        var rows = ctx.Rows.Span;

        // 1. 底图（或编辑器底图 / 透明清零）
        if (ctx.HasFrame)
        {
            var frameSpan = ctx.FrameMemory.Span;
            var frameStride = ctx.FrameStride;
            if (ctx.UseBinaryEditor)
            {
                var frameWidth = ctx.FrameWidth;
                var maskSpan = ctx.BrushMask.Span;
                var effectiveSpan = ctx.EffectiveBits.Span;
                var packedStride = BinaryMaskBitmap.Stride(frameWidth);
                for (var y = bandY0; y <= bandY1; y++)
                {
                    var dst = new Span<uint>(buffer + (nint)y * backStride, width);
                    var srcY = rows[y];
                    var gray = frameSpan.Slice(srcY * frameStride, frameWidth);
                    var maskRow = maskSpan.IsEmpty ? default : maskSpan.Slice(srcY * frameWidth, frameWidth);
                    var effectiveRow = effectiveSpan.IsEmpty ? default : effectiveSpan.Slice(srcY * packedStride, packedStride);
                    EditorRaster.RenderBinaryRow(dst, columns, gray, maskRow, effectiveRow);
                }
            }
            else if (ctx.SerialCustomEditor is { } edit)
            {
                var frameWidth = ctx.FrameWidth;
                for (var y = bandY0; y <= bandY1; y++)
                {
                    var dst = new Span<uint>(buffer + (nint)y * backStride, width);
                    var srcY = rows[y];
                    edit.BlendRow(dst, columns, frameSpan.Slice(srcY * frameStride, frameWidth), srcY, frameWidth);
                }
            }
            else
            {
                var format = ctx.FrameFormat;
                if (plan.RasterWidth == plan.AreaWidth)
                {
                    var startCol = plan.Left;
                    for (var y = bandY0; y <= bandY1; y++)
                    {
                        var dst = new Span<uint>(buffer + (nint)y * backStride, width);
                        ViewportRasterizer.BlitContiguousImageRow(dst, frameSpan, rows[y], startCol, frameStride, format);
                    }
                }
                else
                {
                    for (var y = bandY0; y <= bandY1; y++)
                    {
                        var dst = new Span<uint>(buffer + (nint)y * backStride, width);
                        ViewportRasterizer.BlitImageRow(dst, columns, frameSpan, rows[y], frameStride, format);
                    }
                }
            }
        }
        else
        {
            for (var y = bandY0; y <= bandY1; y++)
                new Span<uint>(buffer + (nint)y * backStride, width).Clear();
        }

        // 2 & 3. 处理域与结果区域（按图层行范围过滤，仅处理与本行带相交的图层）
        var regions = ctx.RegionLayers;
        var regionCount = ctx.RegionLayerCount;
        for (var i = 0; i < regionCount; i++)
        {
            ref readonly var layer = ref regions[i];
            if (layer.OutY1 < bandY0 || layer.Y0 > bandY1) continue;
            DrawRegionBand(buffer, backStride, plan, ctx.Reduced, ctx.HasFrame, columns, rows, in layer, bandY0, bandY1, scratch);
        }

        // 4. 填充类图形叠加（按次序，支持不透明度混合）
        var filled = ctx.FilledLayers;
        var filledCount = ctx.FilledLayerCount;
        if (filledCount > 0)
        {
            var maskSpan = scratch.AsSpan(0, width);
            for (var i = 0; i < filledCount; i++)
            {
                ref readonly var layer = ref filled[i];
                if (layer.Y1 < bandY0 || layer.Y0 > bandY1) continue;
                var fy0 = Math.Max(layer.Y0, bandY0);
                var fy1 = Math.Min(layer.Y1, bandY1);
                DrawFilledAnnotationBand(buffer, backStride, width, fy0, fy1, columns, rows, in layer, maskSpan);
            }
        }
    }

    // 使用 16 位精确移位恒等式 ((v + 128) + ((v + 128) >> 8)) >> 8 == (v + 127) / 255，一次混合 8 个不透明 Bgra32 像素。
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Blend8OverOpaque(ref uint target, Vector256<ushort> vInv, Vector256<ushort> vSrc)
    {
        ref byte bytes = ref Unsafe.As<uint, byte>(ref target);
        var raw = Vector256.LoadUnsafe(ref bytes);
        var (lo, hi) = Vector256.Widen(raw);
        var uLo = lo * vInv + vSrc;
        var uHi = hi * vInv + vSrc;
        var rLo = (uLo + (uLo >>> 8)) >>> 8;
        var rHi = (uHi + (uHi >>> 8)) >>> 8;
        Vector256.Narrow(rLo, rHi).StoreUnsafe(ref bytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void DrawSolidBand(byte* buffer, int stride, ViewportRasterizer.RasterPlan plan,
        bool reduced, bool opaqueTarget, ReadOnlySpan<int> columns, ReadOnlySpan<int> rows, in PreparedRegion layer,
        int startY, int endY, byte[] scratch)
    {
        var runs = layer.Runs;
        var color = layer.Color;
        var x0 = layer.X0;
        var wSpan = layer.X1 - x0 + 1;
        // 每个行带只分派一次，实心覆盖与半透明混色各自走独立热循环。
        if (layer.Opacity != 255)
        {
            var alpha = layer.Opacity;
            var cov = scratch.AsSpan(0, wSpan);
            if (opaqueTarget)
            {
                byte r = (byte)(color >> 16), g = (byte)(color >> 8), b = (byte)color;
                var vInv = Vector256.Create((ushort)(255 - alpha));
                ushort pb = (ushort)(b * alpha + 128), pg = (ushort)(g * alpha + 128),
                    pr = (ushort)(r * alpha + 128), pa = (ushort)(255 * alpha + 128);
                var vSrc = Vector256.Create(pb, pg, pr, pa, pb, pg, pr, pa, pb, pg, pr, pa, pb, pg, pr, pa);
                for (var y = startY; y <= endY; y++)
                {
                    SampleRow(runs, plan, reduced, columns, rows, x0, y, cov);
                    var dst = new Span<uint>(buffer + (nint)y * stride, plan.RasterWidth);
                    int k = 0;
                    if (Vector256.IsHardwareAccelerated)
                    {
                        for (; k <= wSpan - 32; k += 32)
                        {
                            var samples = Vector256.LoadUnsafe(ref cov[k]);
                            uint mask = ~Vector256.Equals(samples, Vector256<byte>.Zero).ExtractMostSignificantBits();
                            if (mask == 0) continue;
                            if (mask == uint.MaxValue)
                            {
                                ref uint target = ref dst[x0 + k];
                                Blend8OverOpaque(ref target, vInv, vSrc);
                                Blend8OverOpaque(ref Unsafe.Add(ref target, 8), vInv, vSrc);
                                Blend8OverOpaque(ref Unsafe.Add(ref target, 16), vInv, vSrc);
                                Blend8OverOpaque(ref Unsafe.Add(ref target, 24), vInv, vSrc);
                            }
                            else
                            {
                                for (; mask != 0; mask &= mask - 1)
                                {
                                    int idx = x0 + k + System.Numerics.BitOperations.TrailingZeroCount(mask);
                                    dst[idx] = ViewportRasterizer.BlendOverOpaque(dst[idx], r, g, b, alpha);
                                }
                            }
                        }
                    }
                    for (; k < wSpan; k++)
                        if (cov[k] != 0)
                            dst[x0 + k] = ViewportRasterizer.BlendOverOpaque(dst[x0 + k], r, g, b, alpha);
                }
                return;
            }

            // 无底图直通 Alpha 路径：同样按 32 字节位掩码跳过全空块，仅处理被覆盖像素。
            for (var y = startY; y <= endY; y++)
            {
                SampleRow(runs, plan, reduced, columns, rows, x0, y, cov);
                var dst = new Span<uint>(buffer + (nint)y * stride, plan.RasterWidth);
                int k = 0;
                if (Vector256.IsHardwareAccelerated)
                {
                    for (; k <= wSpan - 32; k += 32)
                    {
                        var samples = Vector256.LoadUnsafe(ref cov[k]);
                        uint mask = ~Vector256.Equals(samples, Vector256<byte>.Zero).ExtractMostSignificantBits();
                        for (; mask != 0; mask &= mask - 1)
                        {
                            int idx = x0 + k + System.Numerics.BitOperations.TrailingZeroCount(mask);
                            dst[idx] = BlendRegion(dst[idx], color, alpha);
                        }
                    }
                }
                for (; k < wSpan; k++)
                    if (cov[k] != 0)
                        dst[x0 + k] = BlendRegion(dst[x0 + k], color, alpha);
            }
            return;
        }

        {
            var cov = scratch.AsSpan(0, wSpan);
            var solid = Vector256.Create(color);
            for (var y = startY; y <= endY; y++)
            {
                SampleRow(runs, plan, reduced, columns, rows, x0, y, cov);
                var dst = new Span<uint>(buffer + (nint)y * stride, plan.RasterWidth);
                // 连续覆盖和空白块直接批量处理，混合块仍按原始覆盖逐像素写入。
                int k = 0;
                if (Vector256.IsHardwareAccelerated)
                {
                    for (; k <= wSpan - 32; k += 32)
                    {
                        var samples = Vector256.LoadUnsafe(ref cov[k]);
                        uint mask = ~Vector256.Equals(samples, Vector256<byte>.Zero).ExtractMostSignificantBits();
                        if (mask == uint.MaxValue)
                        {
                            // k + 32 不超过覆盖宽度，连续写入四个 8 像素块，避免逐块调用 Span.Fill。
                            ref uint target = ref dst[x0 + k];
                            solid.StoreUnsafe(ref target);
                            solid.StoreUnsafe(ref target, 8);
                            solid.StoreUnsafe(ref target, 16);
                            solid.StoreUnsafe(ref target, 24);
                        }
                        else for (; mask != 0; mask &= mask - 1)
                            dst[x0 + k + System.Numerics.BitOperations.TrailingZeroCount(mask)] = color;
                    }
                }
                for (; k < wSpan; k++)
                    if (cov[k] != 0) dst[x0 + k] = color;
            }
        }
    }

    /// <summary>
    /// 在行带 <c>[bandY0..bandY1]</c> 内以“拉式”边界判定绘制单个区域图层：
    /// 仅在 <c>[x0..x1] × [y0..y1]</c> 内定义边界标志 <c>E</c>（外侧恒 0），输出像素 <c>(x, y)</c>
    /// 着色当且仅当 <c>E(x, y) | E(x−1, y) | E(x, y−1)</c> 成立，与现行推写法逐像素等价且无跨行带写入。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void DrawRegionBand(
        byte* buffer,
        int stride,
        ViewportRasterizer.RasterPlan plan,
        bool reduced,
        bool opaqueTarget,
        ReadOnlySpan<int> columns,
        ReadOnlySpan<int> rows,
        in PreparedRegion layer,
        int bandY0,
        int bandY1,
        byte[] scratch)
    {
        var runs = layer.Runs;
        var color = layer.Color;
        var startY = Math.Max(layer.Y0, bandY0);
        var endY = Math.Min(layer.OutY1, bandY1);
        if (startY > endY) return;

        // 空处理域：整行带直接压暗，无需任何覆盖采样或边界判断。
        if (runs.IsEmpty && layer.DimOutside)
        {
            for (var y = startY; y <= endY; y++)
                DimAll(new Span<uint>(buffer + (nint)y * stride, plan.RasterWidth));
            return;
        }

        var x0 = layer.X0;
        var x1 = layer.X1;
        var wSpan = x1 - x0 + 1;

        if (layer.Fill)
        {
            DrawSolidBand(buffer, stride, plan, reduced, opaqueTarget, columns, rows, layer, startY, endY, scratch);
            return;
        }

        var rowSize = wSpan + 2; // 左右各保留一格，判断视口边缘的真实邻居。
        var prev = scratch.AsSpan(0, rowSize);
        var curr = scratch.AsSpan(rowSize, rowSize);
        var next = scratch.AsSpan(rowSize * 2, rowSize);
        var prevEdge = scratch.AsSpan(rowSize * 3, wSpan);

        // 初始化进入 startY 时的状态：prev=cov(startY-1), curr=cov(startY), prevEdge=E(*, startY-1)（0x00 / 0xFF）。
        if (startY > layer.Y0)
        {
            SampleRow(runs, plan, reduced, columns, rows, x0 - 1, startY - 2, prev);
            SampleRow(runs, plan, reduced, columns, rows, x0 - 1, startY - 1, curr);
            SampleRow(runs, plan, reduced, columns, rows, x0 - 1, startY, next);
            ComputeEdgeRow(prev, curr, next, prevEdge);

            var tmp = prev;
            prev = curr;
            curr = next;
            next = tmp;
        }
        else
        {
            prevEdge.Clear();
            SampleRow(runs, plan, reduced, columns, rows, x0 - 1, startY - 1, prev);
            SampleRow(runs, plan, reduced, columns, rows, x0 - 1, startY, curr);
        }

        var y1 = layer.Y1;
        var hasRightExtra = layer.OutX1 > x1;
        var dimOutside = layer.DimOutside;

        for (var y = startY; y <= endY; y++)
        {
            var dst = new Span<uint>(buffer + (nint)y * stride, plan.RasterWidth);

            // 轮廓底部多出的第 y1+1 行：本行 E 全为 0，仅拉取上一行 y1 的向下加粗像素。
            if (y > y1)
            {
                PaintPrevEdgeOnly(dst.Slice(x0, wSpan), prevEdge, color);
                break;
            }

            if (dimOutside)
                DimOutside(dst, curr);

            SampleRow(runs, plan, reduced, columns, rows, x0 - 1, y + 1, next);

            var lastEdge = PaintPullOutlineRow(dst.Slice(x0, wSpan), prev, curr, next, prevEdge, color);
            if (hasRightExtra && lastEdge != 0)
                dst[x1 + 1] = color;

            var tmp = prev;
            prev = curr;
            curr = next;
            next = tmp;
        }
    }

    /// <summary>计算单行内边界标志（0x00 / 0xFF），供行带起点光晕初始化。</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void ComputeEdgeRow(
        ReadOnlySpan<byte> prev,
        ReadOnlySpan<byte> curr,
        ReadOnlySpan<byte> next,
        Span<byte> edge)
    {
        var wSpan = edge.Length;
        ref byte prevRef = ref MemoryMarshal.GetReference(prev);
        ref byte currRef = ref MemoryMarshal.GetReference(curr);
        ref byte nextRef = ref MemoryMarshal.GetReference(next);
        ref byte edgeRef = ref MemoryMarshal.GetReference(edge);
        int k = 0;

        if (Vector256.IsHardwareAccelerated && wSpan >= 32)
        {
            var zero = Vector256<byte>.Zero;
            int limit = wSpan - 32;
            for (; k <= limit; k += 32)
            {
                var vCurr = ~Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.Add(ref currRef, k + 1)), zero);
                if (vCurr == zero)
                {
                    zero.StoreUnsafe(ref Unsafe.Add(ref edgeRef, k));
                    continue;
                }

                var vCurrL = ~Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.Add(ref currRef, k)), zero);
                var vCurrR = ~Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.Add(ref currRef, k + 2)), zero);
                var vPrev = ~Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.Add(ref prevRef, k + 1)), zero);
                var vNext = ~Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.Add(ref nextRef, k + 1)), zero);
                var vEdge = Vector256.AndNot(vCurr, vCurrL & vCurrR & vPrev & vNext);
                vEdge.StoreUnsafe(ref Unsafe.Add(ref edgeRef, k));
            }
        }

        for (; k < wSpan; k++)
        {
            int i = k + 1;
            Unsafe.Add(ref edgeRef, k) =
                Unsafe.Add(ref currRef, i) != 0
                && (Unsafe.Add(ref currRef, i - 1) == 0
                    || Unsafe.Add(ref currRef, i + 1) == 0
                    || Unsafe.Add(ref prevRef, i) == 0
                    || Unsafe.Add(ref nextRef, i) == 0)
                    ? (byte)0xFF
                    : (byte)0;
        }
    }

    /// <summary>
    /// 拉式轮廓单行着色：批量计算 32 像素边界掩码 <c>curBits</c>，与上一列 <c>leftBits</c> 及上一行 <c>prevBits</c>
    /// 合并后只对命中的轮廓位写入颜色，99% 无轮廓区域整块跳过；返回最后一列的边界标志（0 或非 0）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static byte PaintPullOutlineRow(
        Span<uint> dst,
        ReadOnlySpan<byte> prev,
        ReadOnlySpan<byte> curr,
        ReadOnlySpan<byte> next,
        Span<byte> prevEdge,
        uint color)
    {
        var wSpan = prevEdge.Length;
        ref uint dstRef = ref MemoryMarshal.GetReference(dst);
        ref byte prevRef = ref MemoryMarshal.GetReference(prev);
        ref byte currRef = ref MemoryMarshal.GetReference(curr);
        ref byte nextRef = ref MemoryMarshal.GetReference(next);
        ref byte edgeRef = ref MemoryMarshal.GetReference(prevEdge);
        int k = 0;
        byte leftEdge = 0;

        if (Vector256.IsHardwareAccelerated && wSpan >= 32)
        {
            var zero = Vector256<byte>.Zero;
            int limit = wSpan - 32;
            for (; k <= limit; k += 32)
            {
                var vOldPrev = Vector256.LoadUnsafe(ref Unsafe.Add(ref edgeRef, k));
                var vCurr = ~Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.Add(ref currRef, k + 1)), zero);

                Vector256<byte> vCurEdge;
                if (vCurr == zero)
                {
                    vCurEdge = zero;
                    if (leftEdge == 0 && vOldPrev == zero)
                        continue;
                }
                else
                {
                    var vCurrL = ~Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.Add(ref currRef, k)), zero);
                    var vCurrR = ~Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.Add(ref currRef, k + 2)), zero);
                    var vPrev = ~Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.Add(ref prevRef, k + 1)), zero);
                    var vNext = ~Vector256.Equals(Vector256.LoadUnsafe(ref Unsafe.Add(ref nextRef, k + 1)), zero);
                    vCurEdge = Vector256.AndNot(vCurr, vCurrL & vCurrR & vPrev & vNext);
                }

                vCurEdge.StoreUnsafe(ref Unsafe.Add(ref edgeRef, k));
                uint curBits = Vector256.ExtractMostSignificantBits(vCurEdge);
                uint prevBits = Vector256.ExtractMostSignificantBits(vOldPrev);
                uint paintBits = curBits | (curBits << 1) | (leftEdge != 0 ? 1u : 0u) | prevBits;
                leftEdge = (byte)(curBits >> 31);

                while (paintBits != 0)
                {
                    int bit = BitOperations.TrailingZeroCount(paintBits);
                    Unsafe.Add(ref dstRef, k + bit) = color;
                    paintBits &= paintBits - 1;
                }
            }
        }

        for (; k < wSpan; k++)
        {
            int i = k + 1;
            byte curEdge =
                Unsafe.Add(ref currRef, i) != 0
                && (Unsafe.Add(ref currRef, i - 1) == 0
                    || Unsafe.Add(ref currRef, i + 1) == 0
                    || Unsafe.Add(ref prevRef, i) == 0
                    || Unsafe.Add(ref nextRef, i) == 0)
                    ? (byte)0xFF
                    : (byte)0;
            ref byte pe = ref Unsafe.Add(ref edgeRef, k);
            if ((curEdge | leftEdge | pe) != 0)
                Unsafe.Add(ref dstRef, k) = color;
            pe = curEdge;
            leftEdge = curEdge;
        }

        return leftEdge;
    }

    private static void PaintPrevEdgeOnly(Span<uint> dst, ReadOnlySpan<byte> prevEdge, uint color)
    {
        var wSpan = prevEdge.Length;
        ref uint dstRef = ref MemoryMarshal.GetReference(dst);
        ref byte edgeRef = ref MemoryMarshal.GetReference(prevEdge);
        int k = 0;

        if (Vector256.IsHardwareAccelerated && wSpan >= 32)
        {
            var zero = Vector256<byte>.Zero;
            int limit = wSpan - 32;
            for (; k <= limit; k += 32)
            {
                var vOldPrev = Vector256.LoadUnsafe(ref Unsafe.Add(ref edgeRef, k));
                if (vOldPrev == zero) continue;
                uint paintBits = Vector256.ExtractMostSignificantBits(vOldPrev);
                while (paintBits != 0)
                {
                    int bit = BitOperations.TrailingZeroCount(paintBits);
                    Unsafe.Add(ref dstRef, k + bit) = color;
                    paintBits &= paintBits - 1;
                }
            }
        }

        for (; k < wSpan; k++)
        {
            if (Unsafe.Add(ref edgeRef, k) != 0)
                Unsafe.Add(ref dstRef, k) = color;
        }
    }

    private static void DimOutside(Span<uint> pixels, ReadOnlySpan<byte> coverage)
    {
        // 域外保留三分之一亮度。对 0..255 全范围 (c * 171) >> 9 与 c / 3 逐位精确等价，彩色图保持原色相和不透明度。
        var len = pixels.Length;
        ref uint pxRef = ref MemoryMarshal.GetReference(pixels);
        ref byte covRef = ref Unsafe.Add(ref MemoryMarshal.GetReference(coverage), 1);
        int x = 0;

        if (Vector256.IsHardwareAccelerated && len >= 8)
        {
            var factor = Vector256.Create((ushort)171);
            var alphaMask = Vector256.Create(0xFF000000u).AsByte();
            int limit = len - 8;
            for (; x <= limit; x += 8)
            {
                var cov8 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref covRef, x));
                if (cov8 == 0UL)
                {
                    ref byte dstBytes = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref pxRef, x));
                    var vBytes = Vector256.LoadUnsafe(ref dstBytes);
                    var (lo, hi) = Vector256.Widen(vBytes);
                    lo = Vector256.ShiftRightLogical(lo * factor, 9);
                    hi = Vector256.ShiftRightLogical(hi * factor, 9);
                    var dimmed = Vector256.Narrow(lo, hi);
                    Vector256.ConditionalSelect(alphaMask, vBytes, dimmed).StoreUnsafe(ref dstBytes);
                    continue;
                }

                // 覆盖字节只取 0/1：8 字节全为 1 时整组全在域内，直接跳过。
                if (cov8 == 0x0101010101010101UL)
                    continue;

                for (int j = 0; j < 8; j++)
                {
                    if (Unsafe.Add(ref covRef, x + j) != 0) continue;
                    ref uint p = ref Unsafe.Add(ref pxRef, x + j);
                    p = DimPixel(p);
                }
            }
        }

        for (; x < len; x++)
        {
            if (Unsafe.Add(ref covRef, x) != 0) continue;
            ref uint p = ref Unsafe.Add(ref pxRef, x);
            p = DimPixel(p);
        }
    }

    private static void DimAll(Span<uint> pixels)
    {
        var len = pixels.Length;
        ref uint pxRef = ref MemoryMarshal.GetReference(pixels);
        int x = 0;

        if (Vector256.IsHardwareAccelerated && len >= 8)
        {
            var factor = Vector256.Create((ushort)171);
            var alphaMask = Vector256.Create(0xFF000000u).AsByte();
            int limit = len - 8;
            for (; x <= limit; x += 8)
            {
                ref byte dstBytes = ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref pxRef, x));
                var vBytes = Vector256.LoadUnsafe(ref dstBytes);
                var (lo, hi) = Vector256.Widen(vBytes);
                lo = Vector256.ShiftRightLogical(lo * factor, 9);
                hi = Vector256.ShiftRightLogical(hi * factor, 9);
                var dimmed = Vector256.Narrow(lo, hi);
                Vector256.ConditionalSelect(alphaMask, vBytes, dimmed).StoreUnsafe(ref dstBytes);
            }
        }

        for (; x < len; x++)
        {
            ref uint p = ref Unsafe.Add(ref pxRef, x);
            p = DimPixel(p);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint DimPixel(uint pixel)
    {
        var b = ((pixel & 255u) * 171u) >> 9;
        var g = (((pixel >> 8) & 255u) * 171u) >> 9;
        var r = (((pixel >> 16) & 255u) * 171u) >> 9;
        return (pixel & 0xFF000000u) | (r << 16) | (g << 8) | b;
    }

    private static void SampleRow(IndexedImageRuns runs, ViewportRasterizer.RasterPlan plan, bool reduced,
        ReadOnlySpan<int> columns, ReadOnlySpan<int> rows, int x, int y, Span<byte> mask)
    {
        if (reduced)
        {
            runs.FillCoverageRow(plan, x, y, mask);
            return;
        }

        int row = y < 0 ? plan.Top - 1 : y >= rows.Length ? plan.Bottom : rows[y];
        if (x < 0)
        {
            mask[0] = runs.Contains(row, plan.Left - 1) ? (byte)1 : (byte)0;
            mask = mask[1..];
            x++;
        }
        if (x + mask.Length > columns.Length)
        {
            mask[^1] = runs.Contains(row, plan.Right) ? (byte)1 : (byte)0;
            mask = mask[..^1];
        }
        runs.FillRowMask(row, columns.Slice(x, mask.Length), mask);
    }

    private static int UpperBound(ReadOnlySpan<int> sorted, int value)
        => value == int.MaxValue ? sorted.Length : LowerBound(sorted, value + 1);

    private static int LowerBound(ReadOnlySpan<int> sorted, int value)
    {
        int lo = 0, hi = sorted.Length;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (sorted[mid] < value) lo = mid + 1;
            else hi = mid;
        }

        return lo;
    }

    private static uint ToOpaqueBgra(AnnotationColor color)
        => 0xFF000000u | ((uint)color.Red << 16) | ((uint)color.Green << 8) | color.Blue;

    // 独立区域没有底图，Bgra32 保留直通 Alpha；有底图时沿用整数混色快路径。
    private static uint BlendRegion(uint dst, uint src, byte alpha)
    {
        int da = (int)(dst >> 24);
        if (da == 255)
            return ViewportRasterizer.BlendOverOpaque(dst, (byte)(src >> 16), (byte)(src >> 8), (byte)src, alpha);
        if (da == 0) return (src & 0xffffff) | ((uint)alpha << 24);
        int a = alpha * 255, b = da * (255 - alpha), total = a + b;
        uint Channel(int shift) => (uint)(((byte)(src >> shift) * a + (byte)(dst >> shift) * b + total / 2) / total);
        return ((uint)((total + 127) / 255) << 24) | (Channel(16) << 16) | (Channel(8) << 8) | Channel(0);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void DrawFilledAnnotationBand(
        byte* backBuffer,
        int backBufferStride,
        int width,
        int y0,
        int y1,
        ReadOnlySpan<int> columns,
        ReadOnlySpan<int> rows,
        in PreparedFilled layer,
        Span<byte> rowMask)
    {
        var runs = layer.Runs;
        var opacity = layer.Opacity;
        if (opacity == 255)
        {
            var opaqueBgra = layer.OpaqueBgra;
            for (var y = y0; y <= y1; y++)
            {
                runs.FillRowMask(rows[y], columns, rowMask);
                var dst = new Span<uint>(backBuffer + (nint)y * backBufferStride, width);
                for (var x = 0; x < width; x++)
                {
                    if (rowMask[x] != 0)
                        dst[x] = opaqueBgra;
                }
            }
        }
        else
        {
            var r = layer.Color.Red;
            var g = layer.Color.Green;
            var b = layer.Color.Blue;
            for (var y = y0; y <= y1; y++)
            {
                runs.FillRowMask(rows[y], columns, rowMask);
                var dst = new Span<uint>(backBuffer + (nint)y * backBufferStride, width);
                for (var x = 0; x < width; x++)
                {
                    if (rowMask[x] != 0)
                        dst[x] = ViewportRasterizer.BlendOverOpaque(dst[x], r, g, b, opacity);
                }
            }
        }
    }

    public void Dispose() => rasterizer.Dispose();
}
