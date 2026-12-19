using Junevy.Imaging.Annotation;
using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Junevy.Imaging.Wpf.Rendering;

/// <summary>
/// 控件库的纯原生 WPF 冻结默认画刷与主题画刷兜底绑定助手：
/// 当宿主应用级资源字典提供 <c>Theme.Brush.*</c> 键时，通过附加依赖属性承接 <c>SetResourceReference</c> 自动跟随宿主深浅主题；
/// 当外部项目未加载任何主题字典（或资源键缺失/被移除）时，自动回落到这里的默认画刷，确保零第三方 UI 库依赖即可正常显示与命中。
/// </summary>
internal static class DefaultBrushes
{
    public static readonly Brush Contour = Freeze(Color.FromRgb(0x25, 0x89, 0xFF));
    public static readonly Brush RoiKeep = EditorShapeStyle.Brush(OverlayPalette.RoiKeep, 255);
    public static readonly Brush RoiReject = EditorShapeStyle.Brush(OverlayPalette.RoiReject, 255);
    public static readonly Brush MeasureShape = Freeze(Color.FromRgb(0xF5, 0x9E, 0x0B));
    public static readonly Brush Crosshair = Freeze(Color.FromRgb(0x25, 0x89, 0xFF));
    public static readonly Brush HandleFill = Freeze(Color.FromRgb(0xFF, 0xFF, 0xFF));
    public static readonly Brush HandleStroke = Freeze(Color.FromRgb(0x25, 0x89, 0xFF));
    public static readonly Brush RotateArc = Freeze(Color.FromRgb(0xF5, 0x9E, 0x0B));
    public static readonly Brush ProbeBackground = Freeze(Color.FromArgb(0xE6, 0x1F, 0x24, 0x2B));
    public static readonly Brush ProbeBorder = Freeze(Color.FromRgb(0x4B, 0x55, 0x63));
    public static readonly Brush ProbeForeground = Freeze(Color.FromRgb(0xF3, 0xF4, 0xF6));

    // WPF 中对 Shape.Stroke/Fill 直接调用 SetResourceReference 会在 Local 槽位写入 ResourceReferenceExpression；
    // 资源缺失时 Local 表达式返回 UnsetValue，会直接回退到元数据默认值 null 而跳过 Style.Setters。
    // 因此通过专用附加属性承接动态资源解析，并在回调中将 null 回落到冻结默认画刷。
    private static readonly DependencyProperty ThemeStrokeProperty = DependencyProperty.RegisterAttached(
        "ThemeStroke", typeof(Brush), typeof(DefaultBrushes),
        new PropertyMetadata(null, OnThemeStrokeChanged));

    private static readonly DependencyProperty FallbackStrokeProperty = DependencyProperty.RegisterAttached(
        "FallbackStroke", typeof(Brush), typeof(DefaultBrushes),
        new PropertyMetadata(null));

    private static readonly DependencyProperty ThemeFillProperty = DependencyProperty.RegisterAttached(
        "ThemeFill", typeof(Brush), typeof(DefaultBrushes),
        new PropertyMetadata(null, OnThemeFillChanged));

    private static readonly DependencyProperty FallbackFillProperty = DependencyProperty.RegisterAttached(
        "FallbackFill", typeof(Brush), typeof(DefaultBrushes),
        new PropertyMetadata(null));

    /// <summary>绑定图形描边到宿主主题资源键，资源缺失或移除时自动回落到 <paramref name="fallback"/>。</summary>
    public static void BindThemeStroke(Shape shape, string resourceKey, Brush fallback)
    {
        shape.SetValue(FallbackStrokeProperty, fallback);
        shape.SetResourceReference(ThemeStrokeProperty, resourceKey);
        shape.Stroke = shape.GetValue(ThemeStrokeProperty) as Brush ?? fallback;
    }

    /// <summary>绑定图形填充到宿主主题资源键，资源缺失或移除时自动回落到 <paramref name="fallback"/>。</summary>
    public static void BindThemeFill(Shape shape, string resourceKey, Brush fallback)
    {
        shape.SetValue(FallbackFillProperty, fallback);
        shape.SetResourceReference(ThemeFillProperty, resourceKey);
        shape.Fill = shape.GetValue(ThemeFillProperty) as Brush ?? fallback;
    }

    private static void OnThemeStrokeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Shape shape)
            shape.Stroke = e.NewValue as Brush ?? d.GetValue(FallbackStrokeProperty) as Brush;
    }

    private static void OnThemeFillChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is Shape shape)
            shape.Fill = e.NewValue as Brush ?? d.GetValue(FallbackFillProperty) as Brush;
    }

    private static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
