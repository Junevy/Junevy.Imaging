using Junevy.Imaging.Annotation;
using Junevy.Imaging.Editing;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Junevy.Imaging.Wpf.Rendering;

/// <summary>基本图形和扩展轮廓共用画刷，拖动时仅更新线宽与状态。</summary>
internal sealed class EditorShapeStyle
{
    private static DoubleCollection CreateDash()
    {
        var result = new DoubleCollection([3, 2]);
        result.Freeze();
        return result;
    }

    private static readonly DoubleCollection DisabledDash = CreateDash();
    private static readonly OverlayStyle Default = new();
    private Shape? previous;
    private OverlayStyle? applied;

    public void Apply(Shape shape, EditorObject item, bool selected, bool canEdit, double scale)
    {
        var style = item.Style ?? Default;
        if (previous != shape || applied != style)
        {
            previous = shape;
            applied = style;
            var auto = OverlayPalette.RoiKeep;
            shape.Stroke = Brush(style.Stroke ?? auto, style.StrokeOpacity);
            // 透明内部也要能命中，供移动整个对象。
            shape.Fill = Brush(style.Fill ?? auto, style.FillOpacity);
        }
        shape.StrokeThickness = Math.Max(selected ? 2 : 1.25, style.LineWidth) / scale;
        shape.StrokeDashArray = item.Enabled ? null : DisabledDash;
        shape.Opacity = item.Enabled ? 1 : .35;
        shape.Cursor = canEdit ? Cursors.SizeAll : Cursors.Arrow;
    }

    internal static SolidColorBrush Brush(AnnotationColor c, byte opacity)
    {
        if (opacity == 0) return Brushes.Transparent;
        var brush = new SolidColorBrush(Color.FromArgb(opacity, c.Red, c.Green, c.Blue));
        brush.Freeze();
        return brush;
    }
}
