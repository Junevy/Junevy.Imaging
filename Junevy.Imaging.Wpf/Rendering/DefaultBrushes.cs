using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Junevy.Imaging.Wpf.Rendering;

/// <summary>
/// 控件库的纯原生 WPF 冻结默认画刷与手柄兜底样式：
/// 当宿主应用级资源字典提供 <c>Theme.Brush.*</c> 键时，通过 <c>SetResourceReference</c> 自动跟随宿主深浅主题；
/// 当外部项目未加载任何主题字典时，自动回落到这里的默认画刷，确保零第三方 UI 库依赖即可正常显示。
/// </summary>
internal static class DefaultBrushes
{
    public static readonly Brush Contour = Freeze(Color.FromRgb(0x25, 0x89, 0xFF));
    public static readonly Brush RoiKeep = Freeze(Color.FromRgb(0x22, 0xC5, 0x5E));
    public static readonly Brush RoiReject = Freeze(Color.FromRgb(0xEF, 0x44, 0x44));
    public static readonly Brush MeasureShape = Freeze(Color.FromRgb(0xF5, 0x9E, 0x0B));
    public static readonly Brush Crosshair = Freeze(Color.FromRgb(0x25, 0x89, 0xFF));
    public static readonly Brush HandleFill = Freeze(Color.FromRgb(0xFF, 0xFF, 0xFF));
    public static readonly Brush HandleStroke = Freeze(Color.FromRgb(0x25, 0x89, 0xFF));
    public static readonly Brush RotateArc = Freeze(Color.FromRgb(0xF5, 0x9E, 0x0B));
    public static readonly Brush ProbeBackground = Freeze(Color.FromArgb(0xE6, 0x1F, 0x24, 0x2B));
    public static readonly Brush ProbeBorder = Freeze(Color.FromRgb(0x4B, 0x55, 0x63));
    public static readonly Brush ProbeForeground = Freeze(Color.FromRgb(0xF3, 0xF4, 0xF6));

    // WPF 属性优先级：SetResourceReference（命中资源时）> Style.Setters（资源缺失时的兜底默认值）。
    public static readonly Style HandleStyle = CreateStyle(typeof(Rectangle),
        (Shape.FillProperty, HandleFill),
        (Shape.StrokeProperty, HandleStroke));

    public static readonly Style RotateArcStyle = CreateStyle(typeof(Path),
        (Shape.StrokeProperty, RotateArc));

    public static readonly Style MeasureEllipseStyle = CreateStyle(typeof(Ellipse),
        (Shape.StrokeProperty, MeasureShape));

    public static readonly Style MeasurePathStyle = CreateStyle(typeof(Path),
        (Shape.StrokeProperty, MeasureShape));

    public static readonly Style MeasureLineStyle = CreateStyle(typeof(Line),
        (Shape.StrokeProperty, MeasureShape));

    private static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Style CreateStyle(Type targetType, params (DependencyProperty Property, object Value)[] setters)
    {
        var style = new Style(targetType);
        foreach (var (property, value) in setters)
            style.Setters.Add(new Setter(property, value));
        style.Seal();
        return style;
    }
}
