using System.Windows;
using System.Windows.Media;
using Junevy.Imaging.Annotation;
using Junevy.Imaging.Frame;
using Junevy.Imaging.ROI;
using Junevy.Imaging.Wpf.Scene;
using RectGeometry = Junevy.Imaging.ROI.RectangleGeometry;
using MediaGeometry = System.Windows.Media.Geometry;

namespace Junevy.Imaging.Wpf.Rendering;

/// <summary>
/// 场景矢量叠加层：绘制轮廓（<see cref="ImageContourSet"/>）、轮廓类图形叠加、ROI 以及测量形状/卡尺预览。
/// <para>
/// 几何只在场景或画刷变化时（<see cref="OnRender"/>）按图像坐标构建一次；平移缩放只改共享的
/// <see cref="viewTransform"/>，由 WPF 合成重新投影，不回到 UI 线程重建几何。变换挂在几何上
/// （<see cref="MediaGeometry.Transform"/>）而不是 <c>PushTransform</c>：前者先变换几何再描边，线宽保持恒定屏幕像素。
/// </para>
/// <para>坐标约定：几何值、轮廓与 ROI 都是像素中心坐标（像素 c 的中心在 c），映射见 <see cref="SceneViewMapping"/>。</para>
/// </summary>
internal sealed class SceneVectorLayer : FrameworkElement
{
    // 视野变化不重画：只更新 viewTransform（见类注释）。
    public static readonly DependencyProperty ImagePartProperty = DependencyProperty.Register(
        nameof(ImagePart), typeof(Rect), typeof(SceneVectorLayer),
        new FrameworkPropertyMetadata(Rect.Empty, (d, _) => ((SceneVectorLayer)d).UpdateViewTransform()));

    public static readonly DependencyProperty SceneProperty = DependencyProperty.Register(
        nameof(Scene), typeof(ImageScene), typeof(SceneVectorLayer),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DefaultContourBrushProperty = DependencyProperty.Register(
        nameof(DefaultContourBrush), typeof(Brush), typeof(SceneVectorLayer),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RoiKeepBrushProperty = DependencyProperty.Register(
        nameof(RoiKeepBrush), typeof(Brush), typeof(SceneVectorLayer),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RoiRejectBrushProperty = DependencyProperty.Register(
        nameof(RoiRejectBrush), typeof(Brush), typeof(SceneVectorLayer),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MeasureShapeBrushProperty = DependencyProperty.Register(
        nameof(MeasureShapeBrush), typeof(Brush), typeof(SceneVectorLayer),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    // 区域绘制的半透明内部填充不透明度（约 28%），既能明显区分于仅边框的 ROI，又不遮挡底图细节。
    private const byte RoiFillAlpha = 0x48;

    // 按 (AnnotationColor, lineWidth) 缓存冻结 Pen；主题 Pen 与半透明填充画刷按引用缓存，画刷换了键就换了。
    private readonly Dictionary<(AnnotationColor Color, int Width, byte Opacity), Pen> dataPens = [];
    private readonly Dictionary<(Brush Brush, double Width), Pen> themePens = [];
    private readonly Dictionary<Brush, Brush> themeFillBrushes = [];

    // 所有几何共用的图像→控件变换（可变、不冻结），平移缩放时只改它的 Matrix。
    private readonly MatrixTransform viewTransform = new();

    public SceneVectorLayer()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    public Rect ImagePart
    {
        get => (Rect)GetValue(ImagePartProperty);
        set => SetValue(ImagePartProperty, value);
    }

    public ImageScene? Scene
    {
        get => (ImageScene?)GetValue(SceneProperty);
        set => SetValue(SceneProperty, value);
    }

    public Brush? DefaultContourBrush
    {
        get => (Brush?)GetValue(DefaultContourBrushProperty);
        set => SetValue(DefaultContourBrushProperty, value);
    }

    public Brush? RoiKeepBrush
    {
        get => (Brush?)GetValue(RoiKeepBrushProperty);
        set => SetValue(RoiKeepBrushProperty, value);
    }

    public Brush? RoiRejectBrush
    {
        get => (Brush?)GetValue(RoiRejectBrushProperty);
        set => SetValue(RoiRejectBrushProperty, value);
    }

    public Brush? MeasureShapeBrush
    {
        get => (Brush?)GetValue(MeasureShapeBrushProperty);
        set => SetValue(MeasureShapeBrushProperty, value);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        UpdateViewTransform();
    }

    private void UpdateViewTransform()
    {
        if (SceneViewMapping.TryCreate(ImagePart, ActualWidth, ActualHeight, out var mapping))
            viewTransform.Matrix = mapping.PixelCenterToView;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (Scene is not { } scene) return;
        UpdateViewTransform();

        // 1. 节点输出轮廓（默认使用主题轮廓画刷，2px）
        if (scene.Contours.Count > 0 && GetThemePen(DefaultContourBrush, 2.0) is { } contourPen)
        {
            for (var i = 0; i < scene.Contours.Count; i++)
                DrawContours(dc, scene.Contours[i].Contours, contourPen);
        }

        // 2. 图形叠加里的轮廓项（使用数据自身颜色与线宽）
        for (var i = 0; i < scene.Annotations.Count; i++)
        {
            var items = scene.Annotations[i].Items;
            for (var j = 0; j < items.Count; j++)
            {
                if (items[j] is ContourAnnotation { Opacity: > 0 } contour)
                    DrawContours(dc, contour.Contours.Contours, GetDataPen(contour.Color, contour.LineWidth, contour.Opacity));
            }
        }

        // 3. ROI（仅绘制已启用的项；Keep = Success，Reject = Danger；FillRois 为 true 时内部半透明填充以区分区域绘制）
        if (scene.Rois is { Count: > 0 } rois)
        {
            var keepPen = GetThemePen(RoiKeepBrush, 1.0);
            var rejectPen = GetThemePen(RoiRejectBrush, 1.0);
            var keepFill = scene.FillRois ? GetThemeFillBrush(RoiKeepBrush) : null;
            var rejectFill = scene.FillRois ? GetThemeFillBrush(RoiRejectBrush) : null;
            foreach (var roi in rois)
            {
                if (!roi.Enabled) continue;
                var isReject = roi.Purpose == RoiPurpose.Reject;
                var pen = isReject ? rejectPen : keepPen;
                var fill = isReject ? rejectFill : keepFill;
                if (scene.Styles?.ForRoi(roi) is { } style)
                {
                    pen = style.StrokeOpacity == 0 ? null : GetDataPen(style.Stroke!.Value, style.LineWidth, style.StrokeOpacity);
                    fill = style.FillOpacity == 0 ? null : GetDataPen(style.Fill!.Value, 1, style.FillOpacity).Brush;
                }
                if ((pen is not null || fill is not null) && CreateRoiGeometry(roi.Geometry) is { } geometry)
                    Draw(dc, geometry, pen, fill);
            }
        }

        // 4. 测量形状与卡尺预览轮廓
        for (var i = 0; i < scene.OverlayContours.Count; i++)
        {
            var overlay = scene.OverlayContours[i];
            var pen = overlay.ExplicitColor is { } explicitColor
                ? GetDataPen(explicitColor, Math.Max(1, (int)Math.Round(overlay.LineWidth)))
                : GetThemePen(ResolveBrush(overlay.BrushRole), overlay.LineWidth);
            if (pen is not null)
                DrawContours(dc, overlay.Contours.Contours, pen);
        }
    }

    private Brush? ResolveBrush(SceneBrushRole role) => role switch
    {
        SceneBrushRole.MeasureShape => MeasureShapeBrush ?? DefaultContourBrush,
        SceneBrushRole.RoiKeep => RoiKeepBrush ?? DefaultContourBrush,
        SceneBrushRole.RoiReject => RoiRejectBrush ?? DefaultContourBrush,
        _ => DefaultContourBrush,
    };

    private Pen? GetThemePen(Brush? brush, double thickness)
    {
        if (brush is null) return null;
        var key = (brush, thickness);
        if (themePens.TryGetValue(key, out var pen)) return pen;
        // 换主题后旧画刷不再出现：键数超过画刷角色数的几倍时整体清掉，避免长期累积。
        if (themePens.Count >= 32) themePens.Clear();
        pen = CreatePen(brush, thickness);
        themePens[key] = pen;
        return pen;
    }

    private Pen GetDataPen(AnnotationColor color, int lineWidth, byte opacity = 255)
    {
        var key = (color, Math.Max(1, lineWidth), opacity);
        if (dataPens.TryGetValue(key, out var pen)) return pen;
        if (dataPens.Count >= 256) dataPens.Clear();
        var brush = EditorShapeStyle.Brush(color, opacity);
        pen = CreatePen(brush, key.Item2);
        dataPens[key] = pen;
        return pen;
    }

    private static Pen CreatePen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        if (pen.CanFreeze) pen.Freeze();
        return pen;
    }

    private Brush? GetThemeFillBrush(Brush? brush)
    {
        if (brush is null) return null;
        if (themeFillBrushes.TryGetValue(brush, out var cached)) return cached;
        if (themeFillBrushes.Count >= 16) themeFillBrushes.Clear();

        Brush fill;
        if (brush is SolidColorBrush solid)
        {
            var c = solid.Color;
            fill = new SolidColorBrush(Color.FromArgb(RoiFillAlpha, c.R, c.G, c.B));
        }
        else
        {
            var cloned = brush.Clone();
            cloned.Opacity = RoiFillAlpha / 255.0;
            fill = cloned;
        }
        if (fill.CanFreeze) fill.Freeze();
        themeFillBrushes[brush] = fill;
        return fill;
    }

    /// <summary>几何按像素中心图像坐标构建，挂上共享视图变换后绘制（不冻结：变换要随视野变化）。</summary>
    private void Draw(DrawingContext dc, MediaGeometry geometry, Pen? pen, Brush? fill = null)
    {
        geometry.Transform = viewTransform;
        dc.DrawGeometry(fill, pen, geometry);
    }

    private void DrawContours(DrawingContext dc, IReadOnlyList<ImageContour> contours, Pen pen)
    {
        if (contours.Count == 0) return;
        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            for (var i = 0; i < contours.Count; i++)
            {
                var pts = contours[i].Points;
                if (pts.Count < 2) continue;
                ctx.BeginFigure(new Point(pts[0].X, pts[0].Y), isFilled: false, isClosed: false);
                for (var p = 1; p < pts.Count; p++)
                    ctx.LineTo(new Point(pts[p].X, pts[p].Y), isStroked: true, isSmoothJoin: false);
            }
        }

        Draw(dc, geometry, pen);
    }

    private static MediaGeometry? CreateRoiGeometry(RoiGeometry geometry)
    {
        switch (geometry)
        {
            case RectGeometry rect:
                return new System.Windows.Media.RectangleGeometry(
                    new Rect(new Point(rect.Left, rect.Top), new Point(rect.Right, rect.Bottom)));
            case CircleGeometry circle:
                return new EllipseGeometry(new Point(circle.CenterX, circle.CenterY), circle.Radius, circle.Radius);
            case CustomRoiGeometry:
            case PolygonGeometry:
            {
                var path = new StreamGeometry { FillRule = FillRule.EvenOdd };
                using var context = path.Open();
                var points = geometry is PolygonGeometry p ? p.Vertices : ((CustomRoiGeometry)geometry).Outline;
                if (points.Count < 3) throw new ArgumentException("自定义轮廓至少需要三个顶点。");
                context.BeginFigure(new Point(points[0].X, points[0].Y), isFilled: true, isClosed: true);
                for (var i = 1; i < points.Count; i++)
                    context.LineTo(new Point(points[i].X, points[i].Y), true, false);
                return path;
            }
            case RotatedRectangleGeometry rotated:
            {
                var cos = Math.Cos(rotated.AngleRadians);
                var sin = Math.Sin(rotated.AngleRadians);
                Point Corner(double lx, double ly)
                    => new(rotated.CenterX + cos * lx + sin * ly, rotated.CenterY - sin * lx + cos * ly);

                var sg = new StreamGeometry();
                using (var ctx = sg.Open())
                {
                    // 闭合轮廓允许填充，实际是否填充由 FillRois 对应的画刷决定。
                    ctx.BeginFigure(Corner(-rotated.HalfWidth, -rotated.HalfHeight), isFilled: true, isClosed: true);
                    ctx.LineTo(Corner(rotated.HalfWidth, -rotated.HalfHeight), true, false);
                    ctx.LineTo(Corner(rotated.HalfWidth, rotated.HalfHeight), true, false);
                    ctx.LineTo(Corner(-rotated.HalfWidth, rotated.HalfHeight), true, false);
                }
                return sg;
            }
            default:
                return null;
        }
    }
}
