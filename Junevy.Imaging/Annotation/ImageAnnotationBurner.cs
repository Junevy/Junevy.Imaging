using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Region;

namespace Junevy.Imaging.Annotation;

/// <summary>
/// 把图形叠加画进像素，得到效果图。保存图片节点与结果显示节点共用：叠加怎样变成像素只在这里决定。
/// <para><b>不改源帧</b>：源帧归上游、只读（AGENTS §4），所以复制一份再画，这一次复制是效果图的下限。
/// 灰度图配灰色叠加仍是 Mono8（复制量最少）；灰度图上有彩色就展开成 Bgr24；彩色图保持原来的通道顺序。
/// 输出不带处理域：效果图给人看、存档，域外像素本来就是 0。</para>
/// <para><b>与显示同一份几何</b>：填充按行程、折线按点与线宽，图像窗口的叠加显示用的是同样的数据，存下来的与看到的一致；
/// 文字项在窗口里由 WPF 文字层按屏幕分辨率画，这里按同一字体、同一位置与字号栅格化，大小与位置一致、字形边缘按像素。
/// 半透明填充（抗锯齿文字的边缘）按 (底 × (255 − a) + 色 × a) / 255 四舍五入混合；折线不抗锯齿。</para>
/// <para>纯托管、不调 native，任何线程可用；半透明轮廓复用池化行索引与区间缓冲，空间随图像高度和区间数增长。</para>
/// </summary>
public static class ImageAnnotationBurner
{
    /// <summary>给定源格式与叠加时效果图的像素格式。</summary>
    public static ImagePixelFormat OutputFormat(ImagePixelFormat source, ImageAnnotationSet annotations)
        => source == ImagePixelFormat.Mono8 && !annotations.IsGray ? ImagePixelFormat.Bgr24 : source;

    /// <summary>
    /// 画出效果图，调用方拥有返回的帧。源帧须是紧密排列的 Mono8、Rgb24 或 Bgr24，否则抛 <see cref="ArgumentException"/>。
    /// <para>先按顺序画完非文字项，再按顺序画文字项（文字永远在最上层，与图像窗口的文字层一致）。
    /// 含文字时必须给 <paramref name="text"/>，否则抛 <see cref="ArgumentException"/>：不悄悄丢字。</para>
    /// </summary>
    public static IImageFrame Burn(IImageFrame source, ImageAnnotationSet annotations,
        IAnnotationTextRasterizer? text = null, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(annotations);
        if (!IsSupported(source, out var error)) throw new ArgumentException(error, nameof(source));
        if (annotations.HasText && text is null)
            throw new ArgumentException("叠加含文字，烧入需要文字栅格化器。", nameof(text));
        token.ThrowIfCancellationRequested();

        // 文字先栅格化（与像素无关，失败时还没分配效果图）；托管分配只是字形行程，随文字量变。
        List<ImageAnnotation>? glyphs = null;
        if (annotations.HasText)
        {
            glyphs = [];
            foreach (var item in annotations.Items)
                if (item is TextAnnotation label)
                    text!.Rasterize(label, glyphs);
            token.ThrowIfCancellationRequested();
        }

        var format = OutputFormat(source.PixelFormat, annotations);
        var stride = checked(source.Width * format.BytesPerPixel());
        var length = checked(stride * source.Height);
        IMemoryOwner<byte>? owner = OwnedImageMemory.Allocate(length);
        try
        {
            var pixels = owner.Memory.Span[..length];
            using (var lease = source.AcquireLease())
                CopyPixels(lease.Memory.Span[..source.Length], pixels, source.PixelFormat, format);
            token.ThrowIfCancellationRequested();

            var canvas = new Canvas(pixels, source.Width, source.Height, format, token);
            var items = annotations.Items;
            for (var i = 0; i < items.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                switch (items[i])
                {
                    case FilledAnnotation filled:
                        canvas.Fill(filled.Runs, filled.Color, filled.Opacity);
                        break;
                    case ContourAnnotation contour:
                        canvas.Draw(contour.Contours, contour.Color, contour.LineWidth, contour.Opacity);
                        break;
                }
            }

            foreach (var glyph in glyphs ?? [])
            {
                if (glyph is FilledAnnotation filled)
                    canvas.Fill(filled.Runs, filled.Color, filled.Opacity);
            }

            token.ThrowIfCancellationRequested();
            var frame = PooledImageFrame.Create(owner, source.Width, source.Height, stride, format, length);
            owner = null; // 成功后由帧管理，失败或取消仍由 finally 释放。
            return frame;
        }
        finally
        {
            owner?.Dispose();
        }
    }

    /// <summary>能不能画：紧密排列的 Mono8、Rgb24、Bgr24。</summary>
    public static bool IsSupported(IImageFrame source, out string error)
    {
        error = string.Empty;
        switch (source.PixelFormat)
        {
            case ImagePixelFormat.Mono8:
                return ImageFrameTools.ValidateMono8Image(source, out error!);
            case ImagePixelFormat.Rgb24 or ImagePixelFormat.Bgr24:
                return ImageFrameTools.ValidateRgbImage(source, out error!);
            default:
                error = $"效果图只支持 Mono8、Rgb24、Bgr24 图像，当前是 {source.PixelFormat}。";
                return false;
        }
    }

    private static void CopyPixels(ReadOnlySpan<byte> source, Span<byte> destination, ImagePixelFormat from, ImagePixelFormat to)
    {
        if (from == to) source.CopyTo(destination);
        else ExpandGray(source, destination);
    }

    // 灰度展开成三通道：SSSE3 每次 16 个像素（3 次 pshufb），其余逐个；探针测得 5MP 2.9 ms，主要受内存带宽限制。
    private static void ExpandGray(ReadOnlySpan<byte> gray, Span<byte> color)
    {
        var i = 0;
        if (Ssse3.IsSupported && gray.Length >= Vector128<byte>.Count)
        {
            var first = Vector128.Create((byte)0, 0, 0, 1, 1, 1, 2, 2, 2, 3, 3, 3, 4, 4, 4, 5);
            var second = Vector128.Create((byte)5, 5, 6, 6, 6, 7, 7, 7, 8, 8, 8, 9, 9, 9, 10, 10);
            var third = Vector128.Create((byte)10, 11, 11, 11, 12, 12, 12, 13, 13, 13, 14, 14, 14, 15, 15, 15);
            ref var source = ref MemoryMarshal.GetReference(gray);
            ref var target = ref MemoryMarshal.GetReference(color);
            for (; i <= gray.Length - Vector128<byte>.Count; i += Vector128<byte>.Count)
            {
                var value = Vector128.LoadUnsafe(ref source, (nuint)i);
                var offset = (nuint)i * 3;
                Ssse3.Shuffle(value, first).StoreUnsafe(ref target, offset);
                Ssse3.Shuffle(value, second).StoreUnsafe(ref target, offset + 16);
                Ssse3.Shuffle(value, third).StoreUnsafe(ref target, offset + 32);
            }
        }

        for (; i < gray.Length; i++)
        {
            var value = gray[i];
            var offset = i * 3;
            color[offset] = value;
            color[offset + 1] = value;
            color[offset + 2] = value;
        }
    }

    // 同一标注只混色一次。每行最近区间原地扩展，离散区间通过池化数组下标串联。
    private struct Coverage : IDisposable
    {
        private struct Segment { public int Left, Right, Next; }
        private readonly int[] heads;
        private Segment[] segments;
        private int count, first, last;

        public Coverage(int height)
        {
            heads = ArrayPool<int>.Shared.Rent(height);
            heads.AsSpan(0, height).Clear();
            segments = ArrayPool<Segment>.Shared.Rent(Math.Min(height + 1, 4096));
            first = height;
        }

        public void Add(int row, int left, int right)
        {
            int head = heads[row];
            if (head != 0)
            {
                ref var span = ref segments[head];
                if (left <= span.Right + 1 && right >= span.Left - 1)
                {
                    span.Left = Math.Min(left, span.Left);
                    span.Right = Math.Max(right, span.Right);
                    return;
                }
            }
            if (++count == segments.Length)
            {
                var grown = ArrayPool<Segment>.Shared.Rent(checked(count * 2));
                segments.CopyTo(grown, 0);
                ArrayPool<Segment>.Shared.Return(segments);
                segments = grown;
            }
            segments[count] = new Segment { Left = left, Right = right, Next = head };
            heads[row] = count;
            first = Math.Min(first, row);
            last = Math.Max(last, row);
        }

        public readonly void Paint(Canvas canvas, AnnotationColor color, byte alpha, CancellationToken token)
        {
            var pool = ArrayPool<(int Left, int Right)>.Shared;
            var sorted = pool.Rent(16);
            try
            {
                for (int y = first; y <= last; y++)
                {
                    if ((y & 255) == 0) token.ThrowIfCancellationRequested();
                    int n = 0;
                    for (int j = heads[y]; j != 0; j = segments[j].Next)
                    {
                        if (n == sorted.Length)
                        {
                            var grown = pool.Rent(checked(n * 2));
                            sorted.CopyTo(grown, 0);
                            pool.Return(sorted);
                            sorted = grown;
                        }
                        sorted[n++] = (segments[j].Left, segments[j].Right);
                    }
                    if (n == 0) continue;
                    if (n > 1) sorted.AsSpan(0, n).Sort();
                    var (left, right) = sorted[0];
                    for (int j = 1; j < n; j++)
                    {
                        if (sorted[j].Left > right + 1)
                        {
                            canvas.BlendRun(y, left, right, color, alpha);
                            left = sorted[j].Left;
                        }
                        right = Math.Max(right, sorted[j].Right);
                    }
                    canvas.BlendRun(y, left, right, color, alpha);
                }
            }
            finally { pool.Return(sorted); }
        }

        public readonly void Dispose()
        {
            ArrayPool<int>.Shared.Return(heads);
            ArrayPool<Segment>.Shared.Return(segments);
        }
    }

    /// <summary>效果图的像素：按格式写颜色，所有写入都裁到图像以内。</summary>
    private readonly ref struct Canvas(Span<byte> pixels, int width, int height, ImagePixelFormat format, CancellationToken token)
    {
        private readonly Span<byte> pixels = pixels;
        private readonly int bytesPerPixel = format.BytesPerPixel();
        private readonly bool bgr = format == ImagePixelFormat.Bgr24;

        public void Fill(ImageRuns runs, AnnotationColor color, byte opacity)
        {
            var rows = runs.Rows;
            var starts = runs.ColumnStarts;
            var ends = runs.ColumnEnds;
            if (opacity == FilledAnnotation.Opaque)
            {
                for (var i = 0; i < rows.Length; i++)
                {
                    if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                    FillRun(rows[i], starts[i], ends[i], color);
                }
                return;
            }

            for (var i = 0; i < rows.Length; i++)
            {
                if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                BlendRun(rows[i], starts[i], ends[i], color, opacity);
            }
        }

        // 半透明：逐字节向叠加色混合。灰度输出时三个分量相等，按一个通道算。
        public void BlendRun(int row, int start, int end, AnnotationColor color, byte opacity)
        {
            if (!TryClip(row, ref start, ref end)) return;
            var line = pixels.Slice((row * width + start) * bytesPerPixel, (end - start + 1) * bytesPerPixel);
            int keep = 255 - opacity, alpha = opacity;
            if (bytesPerPixel == 1)
            {
                var gray = color.Red * alpha;
                for (var i = 0; i < line.Length; i++) line[i] = (byte)((line[i] * keep + gray + 127) / 255);
                return;
            }

            var (c0, c1, c2) = bgr ? (color.Blue, color.Green, color.Red) : (color.Red, color.Green, color.Blue);
            int p0 = c0 * alpha, p1 = c1 * alpha, p2 = c2 * alpha;
            for (var i = 0; i < line.Length; i += 3)
            {
                line[i] = (byte)((line[i] * keep + p0 + 127) / 255);
                line[i + 1] = (byte)((line[i + 1] * keep + p1 + 127) / 255);
                line[i + 2] = (byte)((line[i + 2] * keep + p2 + 127) / 255);
            }
        }

        private bool TryClip(int row, ref int start, ref int end)
        {
            if ((uint)row >= (uint)height) return false;
            start = Math.Max(start, 0);
            end = Math.Min(end, width - 1);
            return start <= end;
        }

        /// <summary>
        /// 每条折线逐段画：段先裁到图像外扩半个线宽的矩形里（远在图外的点不会让循环跑上亿步），
        /// 再沿段每走一个像素盖一次圆形笔刷。少于两个点的轮廓不画，与图像窗口一致。
        /// </summary>
        public void Draw(ImageContourSet contours, AnnotationColor color, int lineWidth, byte opacity)
        {
            if (opacity == 0) return;
            if (opacity == 255)
            {
                Coverage unused = default;
                Stroke<Direct>(contours, color, lineWidth, ref unused);
                return;
            }
            var coverage = new Coverage(height);
            try
            {
                Stroke<Coverage>(contours, color, lineWidth, ref coverage);
                coverage.Paint(this, color, opacity, token);
            }
            finally { coverage.Dispose(); }
        }

        // 值类型泛型由 JIT 分别生成直接写入与收集覆盖的代码，像素循环没有运行时模式分支。
        private readonly struct Direct { }

        private void Stroke<T>(ImageContourSet contours, AnnotationColor color, int lineWidth, ref Coverage coverage) where T : struct
        {
            var brush = new Brush(lineWidth);
            Span<int> brushStarts = stackalloc int[lineWidth];
            Span<int> brushEnds = stackalloc int[lineWidth];
            brush.Spans(brushStarts, brushEnds);
            var margin = lineWidth;
            foreach (var contour in contours.Contours)
            {
                token.ThrowIfCancellationRequested();
                var points = contour.Points;
                for (var p = 1; p < points.Count; p++)
                {
                    if ((p & 255) == 0) token.ThrowIfCancellationRequested();
                    var (x0, y0) = points[p - 1];
                    var (x1, y1) = points[p];
                    if (!ClipSegment(ref x0, ref y0, ref x1, ref y1, -margin, -margin, width - 1 + margin, height - 1 + margin))
                        continue;
                    // 水平段的相邻采样必定连续，每行一次写完整区间，端点仍按像素中心取整。
                    if (y0 == y1)
                    {
                        int top = (int)Math.Floor(y0 + .5) + brush.Low;
                        int begin = (int)Math.Floor(Math.Min(x0, x1) + .5);
                        int end = (int)Math.Floor(Math.Max(x0, x1) + .5);
                        for (int b = 0; b < lineWidth; b++)
                        {
                            if (brushStarts[b] > brushEnds[b]) continue;
                            int left = begin + brushStarts[b], right = end + brushEnds[b];
                            if (typeof(T) == typeof(Direct)) FillRun(top + b, left, right, color);
                            else if (TryClip(top + b, ref left, ref right)) coverage.Add(top + b, left, right);
                        }
                        continue;
                    }
                    // 垂直段按圆形笔刷单峰性每行一次写出精确并集区间，免去 O(L·W²) 重复覆盖。
                    if (x0 == x1)
                    {
                        int col = (int)Math.Floor(x0 + .5);
                        int topY = (int)Math.Floor(Math.Min(y0, y1) + .5);
                        int bottomY = (int)Math.Floor(Math.Max(y0, y1) + .5);
                        int rowStart = Math.Max(0, topY + brush.Low);
                        int rowEnd = Math.Min(height - 1, bottomY + brush.Low + lineWidth - 1);
                        int mid = (lineWidth - 1) >> 1;
                        for (int r = rowStart; r <= rowEnd; r++)
                        {
                            if ((r & 2047) == 0) token.ThrowIfCancellationRequested();
                            int bMin = Math.Max(0, r - brush.Low - bottomY);
                            int bMax = Math.Min(lineWidth - 1, r - brush.Low - topY);
                            int best = Math.Clamp(mid, bMin, bMax);
                            if (brushStarts[best] > brushEnds[best]) continue;
                            int left = col + brushStarts[best], right = col + brushEnds[best];
                            if (typeof(T) == typeof(Direct)) FillRun(r, left, right, color);
                            else if (TryClip(r, ref left, ref right)) coverage.Add(r, left, right);
                        }
                        continue;
                    }
                    var dx = x1 - x0;
                    var dy = y1 - y0;
                    var steps = Math.Max(1, (int)Math.Ceiling(Math.Max(Math.Abs(dx), Math.Abs(dy))));
                    int prevX = 0, prevY = 0;
                    bool hasPrev = false;
                    for (var s = 0; s <= steps; s++)
                    {
                        if ((s & 2047) == 0) token.ThrowIfCancellationRequested();
                        var x = (int)Math.Floor(x0 + dx * s / steps + 0.5);
                        var y = (int)Math.Floor(y0 + dy * s / steps + 0.5);
                        if (hasPrev && x == prevX && y == prevY) continue;
                        if (hasPrev && lineWidth > 1)
                        {
                            // 仅写入相对上一步圆盘的新增边界像素，把宽线斜段从 O(L·W²) 降至 O(L·W)。
                            int stepY = y - prevY;
                            for (var b = 0; b < lineWidth; b++)
                            {
                                if (brushStarts[b] > brushEnds[b]) continue;
                                int row = y + brush.Low + b, left = x + brushStarts[b], right = x + brushEnds[b];
                                int prevB = b + stepY;
                                if ((uint)prevB < (uint)lineWidth && brushStarts[prevB] <= brushEnds[prevB])
                                {
                                    int prevLeft = prevX + brushStarts[prevB], prevRight = prevX + brushEnds[prevB];
                                    if (left >= prevLeft && right <= prevRight) continue;
                                    if (typeof(T) == typeof(Direct))
                                    {
                                        if (left < prevLeft) FillRun(row, left, Math.Min(right, prevLeft - 1), color);
                                        if (right > prevRight) FillRun(row, Math.Max(left, prevRight + 1), right, color);
                                        continue;
                                    }
                                }
                                if (typeof(T) == typeof(Direct)) FillRun(row, left, right, color);
                                else if (TryClip(row, ref left, ref right)) coverage.Add(row, left, right);
                            }
                        }
                        else
                        {
                            for (var b = 0; b < lineWidth; b++)
                                if (brushStarts[b] <= brushEnds[b])
                                {
                                    int row = y + brush.Low + b, left = x + brushStarts[b], right = x + brushEnds[b];
                                    if (typeof(T) == typeof(Direct)) FillRun(row, left, right, color);
                                    else if (TryClip(row, ref left, ref right)) coverage.Add(row, left, right);
                                }
                        }
                        prevX = x;
                        prevY = y;
                        hasPrev = true;
                    }
                }
            }
        }

        private void FillRun(int row, int start, int end, AnnotationColor color)
        {
            if (!TryClip(row, ref start, ref end)) return;

            var line = pixels.Slice((row * width + start) * bytesPerPixel, (end - start + 1) * bytesPerPixel);
            if (bytesPerPixel == 1)
            {
                // 只有全部颜色都是灰色时输出才是 Mono8，三个分量相等，取哪个都一样。
                line.Fill(color.Red);
                return;
            }

            var (c0, c1, c2) = bgr ? (color.Blue, color.Green, color.Red) : (color.Red, color.Green, color.Blue);
            for (var i = 0; i < line.Length; i += 3)
            {
                line[i] = c0;
                line[i + 1] = c1;
                line[i + 2] = c2;
            }
        }
    }

    /// <summary>
    /// 宽 w 像素的圆形笔刷：覆盖行、列偏移 [Low, Low + w − 1]，中心在这个范围的正中，半径 w/2。
    /// w = 1 是单个像素，w = 2 是 2×2，w = 3 是 3×3，更宽时四角逐渐收圆。
    /// </summary>
    private readonly struct Brush(int width)
    {
        public int Low { get; } = -(width - 1) / 2;

        /// <summary>每一行笔刷覆盖的列偏移（起点大于终点表示这一行为空）。</summary>
        public void Spans(Span<int> starts, Span<int> ends)
        {
            var high = Low + width - 1;
            var center = (Low + high) / 2.0;
            var radius = width / 2.0;
            for (var row = 0; row < width; row++)
            {
                var offset = Low + row - center;
                var half = Math.Sqrt(Math.Max(0, radius * radius - offset * offset));
                starts[row] = Math.Max(Low, (int)Math.Ceiling(center - half - 1e-9));
                ends[row] = Math.Min(high, (int)Math.Floor(center + half + 1e-9));
            }
        }
    }

    // Liang–Barsky：把线段裁到矩形里；整段在外返回 false。
    private static bool ClipSegment(ref double x0, ref double y0, ref double x1, ref double y1,
        double minX, double minY, double maxX, double maxY)
    {
        double t0 = 0, t1 = 1;
        var dx = x1 - x0;
        var dy = y1 - y0;
        if (!ClipEdge(-dx, x0 - minX, ref t0, ref t1) || !ClipEdge(dx, maxX - x0, ref t0, ref t1)
            || !ClipEdge(-dy, y0 - minY, ref t0, ref t1) || !ClipEdge(dy, maxY - y0, ref t0, ref t1))
            return false;

        var (startX, startY) = (x0, y0);
        x0 = startX + t0 * dx;
        y0 = startY + t0 * dy;
        x1 = startX + t1 * dx;
        y1 = startY + t1 * dy;
        return true;
    }

    private static bool ClipEdge(double p, double q, ref double t0, ref double t1)
    {
        if (p == 0) return q >= 0;
        var r = q / p;
        if (p < 0)
        {
            if (r > t1) return false;
            if (r > t0) t0 = r;
        }
        else
        {
            if (r < t0) return false;
            if (r < t1) t1 = r;
        }

        return true;
    }
}
