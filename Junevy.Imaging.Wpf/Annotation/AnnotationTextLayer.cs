using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Junevy.Imaging.Annotation;

namespace Junevy.Imaging.Wpf.Annotation;

/// <summary>
/// 叠在图像窗口上方的矢量文字层：把 <see cref="TextAnnotation"/> 按屏幕分辨率画出来，任何缩放下都清晰。
/// <para>换算：屏幕 = (图像边缘坐标 − ImagePart 原点) × 控件尺寸 / ImagePart 尺寸；字号 = em × 同一比例，
/// 所以字随图像缩放，位置、大小与通过 <see cref="IAnnotationTextRasterizer"/> 烧入的效果图一致。</para>
/// <para>灰度抗锯齿：透明层上用 ClearType 会出彩色毛边；Ideal 排版让字形随缩放连续变化，不按整像素跳。
/// 不可命中，缩放平移、ROI 编辑照常落在下面的窗口上。文字颜色是叠加数据，属于图像内容，不是界面颜色。</para>
/// <para>只在 UI 线程使用；<see cref="Texts"/> 是托管不可变值，持有它不握 native 资源。</para>
/// </summary>
public sealed class AnnotationTextLayer : FrameworkElement
{
    /// <summary>可见的图像范围（像素边缘坐标，像素 c 占 [c, c+1)）；宽或高不为正时不画。</summary>
    public static readonly DependencyProperty ImagePartProperty = DependencyProperty.Register(
        nameof(ImagePart), typeof(Rect), typeof(AnnotationTextLayer),
        new FrameworkPropertyMetadata(Rect.Empty, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>要画的文字，按顺序画（后画的在上）。</summary>
    public static readonly DependencyProperty TextsProperty = DependencyProperty.Register(
        nameof(Texts), typeof(IReadOnlyList<TextAnnotation>), typeof(AnnotationTextLayer),
        new FrameworkPropertyMetadata(Array.Empty<TextAnnotation>(), FrameworkPropertyMetadataOptions.AffectsRender));

    // 屏幕字号小于它（DIP）就不画：看不见，还要付排版的代价。
    private const double MinScreenEm = 1;

    private static readonly Typeface Typeface = new(TextAnnotation.FontFamily);

    // 同一种颜色共用一支冻结的画刷：连续运行时每轮重画，不为每个字新建画刷。
    private readonly Dictionary<AnnotationColor, Brush> brushes = [];

    public AnnotationTextLayer()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Grayscale);
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
    }

    public Rect ImagePart
    {
        get => (Rect)GetValue(ImagePartProperty);
        set => SetValue(ImagePartProperty, value);
    }

    public IReadOnlyList<TextAnnotation>? Texts
    {
        get => (IReadOnlyList<TextAnnotation>?)GetValue(TextsProperty);
        set => SetValue(TextsProperty, value);
    }

    /// <summary>图像边缘坐标换算到本层坐标（DIP）；视野无效时返回 false。给宿主与测试核对位置用。</summary>
    public bool TryMapToLayer(double x, double y, out Point point)
    {
        point = default;
        var part = ImagePart;
        if (part.IsEmpty || part.Width <= 0 || part.Height <= 0 || ActualWidth <= 0 || ActualHeight <= 0) return false;
        point = new Point((x - part.X) * ActualWidth / part.Width, (y - part.Y) * ActualHeight / part.Height);
        return true;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (Texts is not { Count: > 0 } texts) return;
        var part = ImagePart;
        if (part.IsEmpty || part.Width <= 0 || part.Height <= 0 || ActualWidth <= 0 || ActualHeight <= 0) return;

        var scaleX = ActualWidth / part.Width;
        var scaleY = ActualHeight / part.Height;
        var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (var text in texts)
        {
            var em = text.EmPixels * scaleY;
            if (em < MinScreenEm) continue;
            var x = (text.Left - part.X) * scaleX;
            var y = (text.Top - part.Y) * scaleY;
            if (IsOutside(text.Text, em, x, y)) continue;

            var formatted = new FormattedText(text.Text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                Typeface, em, BrushOf(text.Color), pixelsPerDip);
            drawingContext.DrawText(formatted, new Point(x, y));
        }
    }

    // 粗剔视野外的字，不建 FormattedText（上百个字符框放大看局部时，大多数在视野外）。
    // 上界宽 = 字数 × 1.1 em（最宽的中文与 W 都不到 1 em）、高 = 行数 × 1.5 em（行高约 1.32 em），只会多画、不会漏画。
    private bool IsOutside(string text, double em, double x, double y)
    {
        if (x >= ActualWidth || y >= ActualHeight) return true;
        var lines = 1;
        foreach (var c in text)
            if (c == '\n') lines++;
        return x + text.Length * em * 1.1 < 0 || y + lines * em * 1.5 < 0;
    }

    private Brush BrushOf(AnnotationColor color)
    {
        if (brushes.TryGetValue(color, out var brush)) return brush;
        brush = new SolidColorBrush(Color.FromRgb(color.Red, color.Green, color.Blue));
        brush.Freeze();
        brushes[color] = brush;
        return brush;
    }
}
