using Junevy.Imaging.Frame;
using Junevy.Imaging.Region;

namespace Junevy.Imaging.Annotation;

/// <summary>叠加颜色（8 位 RGB）。三个分量相等即灰色：灰度图配灰色叠加时效果图不必展开成彩色。</summary>
public readonly record struct AnnotationColor(byte Red, byte Green, byte Blue)
{
    public bool IsGray => Red == Green && Green == Blue;
}

/// <summary>
/// 一项图形叠加。只有三种（构造函数仅本程序集可见，显示与烧入按这三种分派，不会遇到第四种）：
/// <see cref="FilledAnnotation"/>（填充的行程：底框、区域、字符轮廓）、<see cref="ContourAnnotation"/>（折线）与
/// <see cref="TextAnnotation"/>（一段文字，显示时按屏幕分辨率画，烧入时才栅格化）。
/// </summary>
public abstract class ImageAnnotation
{
    private protected ImageAnnotation(AnnotationColor color) => Color = color;

    public AnnotationColor Color { get; }
}

/// <summary>
/// 按行程填充一种颜色，可以半透明：抗锯齿文字把边缘的覆盖率分成几级，每级一项、各带不透明度；
/// 图像窗口按 <c>set_rgba</c> 混合，烧入器按同一个不透明度混合，看到的与存下来的一致（取整可能差 1 个灰度级）。
/// </summary>
public sealed class FilledAnnotation : ImageAnnotation
{
    public const byte Opaque = 255;

    /// <summary>不透明度 1～255（255 为不透明）；0 等于不画，不是合法值。</summary>
    public FilledAnnotation(ImageRuns runs, AnnotationColor color, byte opacity = Opaque) : base(color)
    {
        Runs = runs ?? throw new ArgumentNullException(nameof(runs));
        ArgumentOutOfRangeException.ThrowIfZero(opacity);
        Opacity = opacity;
    }

    public ImageRuns Runs { get; }

    public byte Opacity { get; }
}

/// <summary>
/// 按线宽画轮廓折线。直接引用上游的 <see cref="ImageContourSet"/>：它是不可变的托管值，引用即可，不复制坐标。
/// </summary>
public sealed class ContourAnnotation : ImageAnnotation
{
    public const int MinLineWidth = 1;
    public const int MaxLineWidth = 50;

    public ContourAnnotation(ImageContourSet contours, AnnotationColor color, int lineWidth, byte opacity = 255) : base(color)
    {
        Contours = contours ?? throw new ArgumentNullException(nameof(contours));
        ArgumentOutOfRangeException.ThrowIfLessThan(lineWidth, MinLineWidth);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lineWidth, MaxLineWidth);
        LineWidth = lineWidth;
        Opacity = opacity;
    }

    public byte Opacity { get; }
    public ImageContourSet Contours { get; }

    public int LineWidth { get; }
}

/// <summary>
/// 一段文字：字体固定（<see cref="FontFamily"/>），字号与位置都在图像像素里，所以随图像缩放，与效果图上的大小、位置一致。
/// <para>不在节点里栅格化：图像窗口上方的 WPF 文字层按屏幕分辨率画它，任何缩放下都清晰；烧入效果图时由调用方给的
/// <see cref="IAnnotationTextRasterizer"/> 变成半透明填充（设计见 docs/superpowers/specs/2026-12-01-vector-annotation-text-design.md）。</para>
/// <para><b>文字永远在最上层</b>：显示时文字层盖在窗口的全部 HALCON 内容之上，烧入时先画完非文字项再画文字，两边层次一致。</para>
/// </summary>
public sealed class TextAnnotation : ImageAnnotation
{
    /// <summary>显示层与栅格化器共用的字体：两边是同一种，屏幕与效果图的字宽才一致（中英文都有）。</summary>
    public const string FontFamily = "Microsoft YaHei";

    /// <param name="text">非空；可以含换行（GDI+ 与 WPF 都按段落换行）。</param>
    /// <param name="emPixels">字号：图像像素下的 em，≥ 1。</param>
    /// <param name="left">文字框左上角，像素边缘坐标（像素 c 占 [c, c+1)），可以超出图像。</param>
    /// <param name="top">同上。</param>
    public TextAnnotation(string text, int emPixels, int left, int top, AnnotationColor color) : base(color)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        ArgumentOutOfRangeException.ThrowIfLessThan(emPixels, 1);
        Text = text;
        EmPixels = emPixels;
        Left = left;
        Top = top;
    }

    public string Text { get; }

    public int EmPixels { get; }

    public int Left { get; }

    public int Top { get; }
}

/// <summary>
/// 把文字项栅格化成填充项（按覆盖率分级、半透明）。基础层跨平台、没有字体渲染，所以烧入效果图时由调用方给出实现
/// （<c>Junevy.Imaging.Wpf</c> 的 <c>TextRasterizer</c>，GDI+）。实现须可在任何线程调用。
/// </summary>
public interface IAnnotationTextRasterizer
{
    /// <summary>把 <paramref name="text"/> 画成若干填充项，追加到 <paramref name="output"/>（各项互不重叠）。</summary>
    void Rasterize(TextAnnotation text, ICollection<ImageAnnotation> output);
}

/// <summary>
/// 一组图形叠加，按顺序画（后画的盖住先画的），文字项例外地总在最上层（见 <see cref="TextAnnotation"/>）。
/// 与 <see cref="ImageContourSet"/> 一样只含托管不可变值、不握 native 资源，所以节点输出它、结果存储持有它，图像窗口与运行界面只借用。
/// </summary>
public sealed class ImageAnnotationSet
{
    public static ImageAnnotationSet Empty { get; } = new([]);

    public ImageAnnotationSet(IEnumerable<ImageAnnotation> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var array = items.ToArray();
        var gray = true;
        var text = false;
        foreach (var item in array)
        {
            ArgumentNullException.ThrowIfNull(item, nameof(items));
            gray &= item is ContourAnnotation { Opacity: 0 } || item.Color.IsGray;
            text |= item is TextAnnotation;
        }

        Items = Array.AsReadOnly(array);
        IsGray = gray;
        HasText = text;
    }

    public IReadOnlyList<ImageAnnotation> Items { get; }

    /// <summary>全部颜色都是灰色（空集合也算，文字颜色也算在内）。</summary>
    public bool IsGray { get; }

    /// <summary>含文字项：烧入时需要 <see cref="IAnnotationTextRasterizer"/>。</summary>
    public bool HasText { get; }

    /// <summary>按顺序收集若干组叠加里的文字项（文字层与编辑器文字列表共用）；没有时返回空列表。</summary>
    public static IReadOnlyList<TextAnnotation> CollectTexts(IEnumerable<ImageAnnotationSet?>? sets)
    {
        List<TextAnnotation>? texts = null;
        foreach (var set in sets ?? [])
        {
            if (set is not { HasText: true }) continue;
            foreach (var item in set.Items)
                if (item is TextAnnotation text)
                    (texts ??= []).Add(text);
        }

        return texts is null ? [] : texts;
    }
}
