using System.Windows;
using System.Windows.Media;

namespace Junevy.Imaging.Wpf.Views;

/// <summary>
/// 图像控件中心固定的屏幕坐标十字准心层：不随图像平移/缩放移动，只作视觉参考。
/// 位于矢量/ROI 层之上、文字层之下（文字永远最上层），不参与命中测试。
/// 画刷与开关由 <see cref="ImageSceneView"/> 的主题依赖属性同步；尺寸变化时重绘，横纵线贯穿整个视口。
/// </summary>
internal sealed class CenterCrosshairLayer : FrameworkElement
{
    private const double LineThickness = 1.0;

    private bool show;
    private Brush? brush;

    public CenterCrosshairLayer()
    {
        IsHitTestVisible = false;
    }

    public bool Show
    {
        get => this.show;
        set
        {
            if (this.show == value) return;
            this.show = value;
            InvalidateVisual();
        }
    }

    public Brush? Brush
    {
        get => this.brush;
        set
        {
            if (ReferenceEquals(this.brush, value)) return;
            this.brush = value;
            InvalidateVisual();
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!this.show || this.brush is null) return;
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0) return;

        var cx = width * 0.5;
        var cy = height * 0.5;
        var pen = new Pen(this.brush, LineThickness);
        if (pen.CanFreeze) pen.Freeze();

        dc.DrawLine(pen, new Point(0, cy), new Point(width, cy));
        dc.DrawLine(pen, new Point(cx, 0), new Point(cx, height));
    }
}
