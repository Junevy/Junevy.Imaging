using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using Junevy.Imaging.Annotation;
using Junevy.Imaging.Region;

namespace Junevy.Imaging.Text.Gdi;

/// <summary>
/// 文字的测量与栅格化（GDI+，<c>System.Drawing.Common</c> 用宿主自带的那一份）。节点用 <see cref="Measure"/> 排版、输出
/// <see cref="TextAnnotation"/>；图像窗口由 WPF 文字层按屏幕分辨率画字，只有效果图（烧入、编辑器离屏导出）
/// 经 <see cref="IAnnotationTextRasterizer"/> 在这里栅格化，所以节点的效果图与编辑器导出的效果图逐像素一致。
/// 放在这里而不是某个插件里：结果显示与字符识别都要在图上写字，插件之间不能互相引用；
/// 基础层 <c>Junevy.Imaging</c> 是跨平台的 net8.0，不能引用 GDI+，本层本来就只在 Windows 上、管显示。
/// 栅格化不需要 UI 线程（GDI+ 与线程无关），节点在执行时调用。
///
/// <para><b>抗锯齿</b>（<see cref="TextRenderingHint.AntiAliasGridFit"/>，灰度抗锯齿，不是 ClearType）：每个像素的覆盖率分成
/// <see cref="Opacities"/> 这几级，每级一份行程、画成一项半透明填充；字形内部是不透明的那一级。宿主实测单色字形（SingleBitPerPixel）
/// 放大看与存下来的效果图都是锯齿；分四级时边缘已经平滑，项数与行程仍少（多级更细，但每级一次窗口绘制、一份数组）。
/// 字体固定为微软雅黑（中英文都有）；机器上没有时 GDI+ 换成默认字体。</para>
///
/// <para><b>分配少</b>：画布、字体与行程缓冲按实例缓存，只在字号变化或文字更大时重建；每行文字每一级只为结果分配三个恰好大小的数组。
/// 画布只用文字框那一角，与图像大小无关。GDI+ 对象不能并发使用：节点实例的执行本来不并发，加锁让它不依赖这一点。</para>
/// </summary>
public sealed class TextRasterizer : IAnnotationTextRasterizer, IDisposable
{
    private const string FontFamilyName = TextAnnotation.FontFamily;

    /// <summary>覆盖率分级后的不透明度（从淡到浓），最后一级是不透明的字形内部。</summary>
    private static readonly byte[] Opacities = [64, 128, 192, 255];

    // 字形可能略超出测量框（悬挑、斜笔画），画布四周多留几个像素再扫描。
    private const int Pad = 2;

    // 覆盖率低于它的像素不画（肉眼看不出，画了只多出零碎的行程）。
    private const int MinCoverage = 32;

    // 覆盖率（alpha 0～255）→ 级别（-1 为不画）：按相邻两级的中点分界。只建一次。
    private static readonly sbyte[] LevelOf = BuildLevels();

    private readonly object gate = new();
    private readonly StringFormat format;
    private readonly List<int>[] rows = NewLists();
    private readonly List<int>[] starts = NewLists();
    private readonly List<int>[] ends = NewLists();
    private Bitmap canvas;
    private Graphics graphics;
    private Font? font;
    private int fontPixels;

    public TextRasterizer()
    {
        // 紧凑测量（不加 GDI+ 缺省的 1/6 em 边距），行尾空格也算宽度，用户写的空格才对得上位置。
        this.format = (StringFormat)StringFormat.GenericTypographic.Clone();
        this.format.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
        (this.canvas, this.graphics) = CreateCanvas(256, 64);
    }

    /// <summary>文字框的宽高（像素）。</summary>
    public (int Width, int Height) Measure(string text, int pixels)
    {
        lock (this.gate)
        {
            var size = this.graphics.MeasureString(text, this.FontOf(pixels), PointF.Empty, this.format);
            return ((int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height));
        }
    }

    /// <summary>烧入效果图与离屏导出用：按文字项的字号、位置与颜色栅格化（见下一个重载）。</summary>
    public void Rasterize(TextAnnotation text, ICollection<ImageAnnotation> output)
    {
        ArgumentNullException.ThrowIfNull(text);
        Rasterize(text.Text, text.EmPixels, text.Left, text.Top, text.Color, output);
    }

    /// <summary>
    /// 栅格化一行文字，左上角放在图像坐标 (<paramref name="left"/>, <paramref name="top"/>)，追加到 <paramref name="items"/>：
    /// 每个有像素的覆盖率级别一项半透明填充（字形内部那一级不透明）。各级互不重叠，追加顺序无所谓。
    /// 节点不直接调它：节点输出 <see cref="TextAnnotation"/>，显示由文字层画，烧入时才经接口栅格化。
    /// </summary>
    internal void Rasterize(string text, int pixels, int left, int top, AnnotationColor color, ICollection<ImageAnnotation> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        foreach (var (runs, opacity) in this.RasterizeLevels(text, pixels, left, top))
        {
            if (runs.Count > 0)
            {
                items.Add(new FilledAnnotation(runs, color, opacity));
            }
        }
    }

    private (ImageRuns Runs, byte Opacity)[] RasterizeLevels(string text, int pixels, int left, int top)
    {
        lock (this.gate)
        {
            var currentFont = this.FontOf(pixels);
            var size = this.graphics.MeasureString(text, currentFont, PointF.Empty, this.format);
            var width = (int)Math.Ceiling(size.Width) + Pad * 2;
            var height = (int)Math.Ceiling(size.Height) + Pad * 2;
            this.EnsureCanvas(width, height);

            this.graphics.CompositingMode = CompositingMode.SourceCopy;
            this.graphics.FillRectangle(Brushes.Transparent, 0, 0, width, height);
            this.graphics.CompositingMode = CompositingMode.SourceOver;
            this.graphics.DrawString(text, currentFont, Brushes.White, Pad, Pad, this.format);
            this.graphics.Flush(FlushIntention.Sync);

            for (var level = 0; level < Opacities.Length; level++)
            {
                this.rows[level].Clear();
                this.starts[level].Clear();
                this.ends[level].Clear();
            }

            var data = this.canvas.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                this.CollectRuns(data, width, height, left - Pad, top - Pad);
            }
            finally
            {
                this.canvas.UnlockBits(data);
            }

            var result = new (ImageRuns, byte)[Opacities.Length];
            for (var level = 0; level < result.Length; level++)
            {
                var runs = this.rows[level].Count == 0
                    ? ImageRuns.Empty
                    : new ImageRuns(CollectionsMarshal.AsSpan(this.rows[level]), CollectionsMarshal.AsSpan(this.starts[level]), CollectionsMarshal.AsSpan(this.ends[level]));
                result[level] = (runs, Opacities[level]);
            }

            return result;
        }
    }

    public void Dispose()
    {
        lock (this.gate)
        {
            this.graphics.Dispose();
            this.canvas.Dispose();
            this.font?.Dispose();
            this.font = null;
            this.format.Dispose();
        }
    }

    // 同一级的相邻像素连成段，一次扫描分到各级。
    private unsafe void CollectRuns(BitmapData data, int width, int height, int offsetX, int offsetY)
    {
        for (var y = 0; y < height; y++)
        {
            var line = (byte*)data.Scan0 + (long)y * data.Stride;
            var x = 0;
            while (x < width)
            {
                int level = LevelOf[line[x * 4 + 3]];
                var start = x;
                while (++x < width && LevelOf[line[x * 4 + 3]] == level)
                {
                }

                if (level < 0) continue;
                this.rows[level].Add(offsetY + y);
                this.starts[level].Add(offsetX + start);
                this.ends[level].Add(offsetX + x - 1);
            }
        }
    }

    private static sbyte[] BuildLevels()
    {
        var levels = new sbyte[256];
        for (var coverage = 0; coverage < levels.Length; coverage++)
        {
            sbyte level = -1;
            if (coverage >= MinCoverage)
            {
                level = 0;
                while (level < Opacities.Length - 1 && coverage >= (Opacities[level] + Opacities[level + 1]) / 2) level++;
            }

            levels[coverage] = level;
        }

        return levels;
    }

    private static List<int>[] NewLists() => [.. Enumerable.Range(0, Opacities.Length).Select(_ => new List<int>())];

    private Font FontOf(int pixels)
    {
        if (this.font is null || this.fontPixels != pixels)
        {
            this.font?.Dispose();
            this.font = new Font(FontFamilyName, pixels, FontStyle.Regular, GraphicsUnit.Pixel);
            this.fontPixels = pixels;
        }

        return this.font;
    }

    private void EnsureCanvas(int width, int height)
    {
        var (currentWidth, currentHeight) = (this.canvas.Width, this.canvas.Height);
        if (width <= currentWidth && height <= currentHeight) return;
        // 先记下旧尺寸再释放：释放后的位图读不出宽高。按 64 的倍数放大，字号慢慢变时不必每次都重建。
        this.graphics.Dispose();
        this.canvas.Dispose();
        (this.canvas, this.graphics) = CreateCanvas(
            Math.Max(currentWidth, (width + 63) / 64 * 64),
            Math.Max(currentHeight, (height + 63) / 64 * 64));
    }

    private static (Bitmap, Graphics) CreateCanvas(int width, int height)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppPArgb);
        var graphics = Graphics.FromImage(bitmap);
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        return (bitmap, graphics);
    }
}
