using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Junevy.Imaging.Editing;
using Junevy.Imaging.Geometry;
using Junevy.Imaging.Wpf.Rendering;
using Junevy.Imaging.ROI;
using ShapePath = System.Windows.Shapes.Path;

namespace Junevy.Imaging.Wpf.Tools;

/// <summary>测量圆交互几何（与 <see cref="Circle2D"/> 整圆一一对应）。</summary>
public sealed record MeasureCircleGeometry(double CenterX, double CenterY, double Radius) : EditorGeometry
{
    public static MeasureCircleGeometry FromCircle(Circle2D circle) => new(circle.CenterX, circle.CenterY, circle.Radius);
    public Circle2D ToCircle() => Circle2D.Full(CenterX, CenterY, Math.Max(1.0, Radius));
}

/// <summary>测量圆弧/扇形交互几何（与 <see cref="Circle2D"/> 非整圆一一对应）。</summary>
public sealed record MeasureArcGeometry(
    double CenterX,
    double CenterY,
    double Radius,
    double StartAngle,
    double SweepAngle) : EditorGeometry
{
    public static MeasureArcGeometry FromCircle(Circle2D arc)
        => new(arc.CenterX, arc.CenterY, arc.Radius, arc.StartAngle, arc.SweepAngle);

    public Circle2D ToCircle() => new(CenterX, CenterY, Math.Max(1.0, Radius), StartAngle, SweepAngle);
}

/// <summary>测量线段交互几何（保留起点→终点方向，决定卡尺测量极性）。</summary>
public sealed record MeasureSegmentGeometry(double StartX, double StartY, double EndX, double EndY) : EditorGeometry
{
    public static MeasureSegmentGeometry FromSegment(Segment2D segment)
        => new(segment.StartX, segment.StartY, segment.EndX, segment.EndY);

    public Segment2D ToSegment() => new(StartX, StartY, EndX, EndY);
}

/// <summary>
/// 测量形状（圆、圆弧、直线）的统一交互显示与拖动适配器（D8）：
/// 线宽与手柄尺寸按缩放反向缩放保持恒定屏幕像素；所有颜色经 <c>Theme.Brush.*</c> 引用；
/// 拖动过程中的瞬时非法几何（如线段两端重合、半径过小）保留上一份合法值。
/// </summary>
internal sealed class MeasureShapeGeometryAdapter : IEditorGeometryAdapter
{
    private const string HandleMove = "Move";
    private const string HandleRadius = "Radius";
    private const string HandleStartAngle = "StartAngle";
    private const string HandleEndAngle = "EndAngle";
    private const string HandleStartPoint = "StartPoint";
    private const string HandleEndPoint = "EndPoint";
    private const double MinRadius = 1.0;
    private const double MinSegmentLength = 1e-3;
    private const double MinSweepAngle = 1e-3;

    private sealed class MeasureVisual : Canvas
    {
        private readonly Action<string, MouseButtonEventArgs> beginDrag;
        private readonly Ellipse circleOutline = new();
        private readonly ShapePath arcOutline = new();
        private readonly Line segmentOutline = new();
        private readonly Line segmentHitLine = new();
        private readonly List<(string Handle, Rectangle Rect)> handles = [];
        private Type? activeType;

        public MeasureVisual(Action<string, MouseButtonEventArgs> beginDrag)
        {
            this.beginDrag = beginDrag;

            circleOutline.Style = DefaultBrushes.MeasureEllipseStyle;
            circleOutline.SetResourceReference(Shape.StrokeProperty, "Theme.Brush.Accent.Secondary");
            circleOutline.Fill = Brushes.Transparent;
            circleOutline.Cursor = Cursors.SizeAll;
            circleOutline.MouseDown += (_, args) => Press(HandleMove, args);

            arcOutline.Style = DefaultBrushes.MeasurePathStyle;
            arcOutline.SetResourceReference(Shape.StrokeProperty, "Theme.Brush.Accent.Secondary");
            arcOutline.Fill = Brushes.Transparent;
            arcOutline.Cursor = Cursors.SizeAll;
            arcOutline.MouseDown += (_, args) => Press(HandleMove, args);

            segmentHitLine.Stroke = Brushes.Transparent;
            segmentHitLine.Cursor = Cursors.SizeAll;
            segmentHitLine.MouseDown += (_, args) => Press(HandleMove, args);

            segmentOutline.Style = DefaultBrushes.MeasureLineStyle;
            segmentOutline.SetResourceReference(Shape.StrokeProperty, "Theme.Brush.Accent.Secondary");
            segmentOutline.IsHitTestVisible = false;
        }

        public void Update(EditorObject item, bool selected, bool canEdit, double scale)
        {
            scale = Math.Max(0.01, scale);
            var stroke = (selected ? 3.0 : 2.0) / scale;
            EnsureKind(item.Geometry.GetType(), selected && canEdit);

            switch (item.Geometry)
            {
                case MeasureCircleGeometry circle:
                    circleOutline.Width = circle.Radius * 2;
                    circleOutline.Height = circle.Radius * 2;
                    circleOutline.StrokeThickness = stroke;
                    SetLeft(circleOutline, circle.CenterX - circle.Radius);
                    SetTop(circleOutline, circle.CenterY - circle.Radius);
                    if (handles.Count == 1)
                        PlaceHandle(handles[0].Rect, circle.CenterX + circle.Radius, circle.CenterY, scale);
                    break;

                case MeasureArcGeometry arc:
                    arcOutline.Data = BuildArcGeometry(arc);
                    arcOutline.StrokeThickness = stroke;
                    if (handles.Count == 3)
                    {
                        var midAngle = arc.StartAngle + arc.SweepAngle * 0.5;
                        var endAngle = arc.StartAngle + arc.SweepAngle;
                        PlaceHandle(handles[0].Rect, arc.CenterX + Math.Cos(midAngle) * arc.Radius, arc.CenterY - Math.Sin(midAngle) * arc.Radius, scale);
                        PlaceHandle(handles[1].Rect, arc.CenterX + Math.Cos(arc.StartAngle) * arc.Radius, arc.CenterY - Math.Sin(arc.StartAngle) * arc.Radius, scale);
                        PlaceHandle(handles[2].Rect, arc.CenterX + Math.Cos(endAngle) * arc.Radius, arc.CenterY - Math.Sin(endAngle) * arc.Radius, scale);
                    }
                    break;

                case MeasureSegmentGeometry seg:
                    segmentHitLine.X1 = segmentOutline.X1 = seg.StartX;
                    segmentHitLine.Y1 = segmentOutline.Y1 = seg.StartY;
                    segmentHitLine.X2 = segmentOutline.X2 = seg.EndX;
                    segmentHitLine.Y2 = segmentOutline.Y2 = seg.EndY;
                    segmentHitLine.StrokeThickness = 12.0 / scale;
                    segmentOutline.StrokeThickness = stroke;
                    if (handles.Count == 2)
                    {
                        PlaceHandle(handles[0].Rect, seg.StartX, seg.StartY, scale);
                        PlaceHandle(handles[1].Rect, seg.EndX, seg.EndY, scale);
                    }
                    break;
            }
        }

        private void EnsureKind(Type type, bool showHandles)
        {
            var expectedHandleCount = !showHandles ? 0
                : type == typeof(MeasureCircleGeometry) ? 1
                : type == typeof(MeasureArcGeometry) ? 3
                : type == typeof(MeasureSegmentGeometry) ? 2 : 0;

            if (activeType == type && handles.Count == expectedHandleCount)
                return;

            Children.Clear();
            handles.Clear();
            activeType = type;

            if (type == typeof(MeasureCircleGeometry))
            {
                Children.Add(circleOutline);
                if (showHandles) AddHandle(HandleRadius, "拖动调整半径");
            }
            else if (type == typeof(MeasureArcGeometry))
            {
                Children.Add(arcOutline);
                if (showHandles)
                {
                    AddHandle(HandleRadius, "拖动调整半径");
                    AddHandle(HandleStartAngle, "拖动调整起始角");
                    AddHandle(HandleEndAngle, "拖动调整终止角");
                }
            }
            else if (type == typeof(MeasureSegmentGeometry))
            {
                Children.Add(segmentHitLine);
                Children.Add(segmentOutline);
                if (showHandles)
                {
                    AddHandle(HandleStartPoint, "拖动起点");
                    AddHandle(HandleEndPoint, "拖动终点");
                }
            }
        }

        private void AddHandle(string handleId, string tooltip)
        {
            var rect = new Rectangle { Cursor = Cursors.Cross, ToolTip = tooltip, Style = DefaultBrushes.HandleStyle };
            rect.SetResourceReference(Shape.FillProperty, "Theme.Brush.Background.App");
            rect.SetResourceReference(Shape.StrokeProperty, "Theme.Brush.Accent.Primary");
            rect.MouseDown += (_, args) => Press(handleId, args);
            SetZIndex(rect, 10);
            handles.Add((handleId, rect));
            Children.Add(rect);
        }

        private static void PlaceHandle(Rectangle rect, double cx, double cy, double scale)
        {
            var size = 8.0 / scale;
            rect.Width = rect.Height = size;
            rect.StrokeThickness = 1.5 / scale;
            SetLeft(rect, cx - size * 0.5);
            SetTop(rect, cy - size * 0.5);
        }

        private static StreamGeometry BuildArcGeometry(MeasureArcGeometry arc)
        {
            var sg = new StreamGeometry();
            using (var ctx = sg.Open())
            {
                // HALCON / Circle2D 角度逆时针为正（Y 向下，故 y = cy - sin(a) * r）。
                var startPt = new Point(arc.CenterX + Math.Cos(arc.StartAngle) * arc.Radius, arc.CenterY - Math.Sin(arc.StartAngle) * arc.Radius);
                var endAngle = arc.StartAngle + arc.SweepAngle;
                var endPt = new Point(arc.CenterX + Math.Cos(endAngle) * arc.Radius, arc.CenterY - Math.Sin(endAngle) * arc.Radius);
                var isLarge = Math.Abs(arc.SweepAngle) > Math.PI;
                var sweepDir = arc.SweepAngle >= 0 ? SweepDirection.Counterclockwise : SweepDirection.Clockwise;
                ctx.BeginFigure(startPt, isFilled: false, isClosed: false);
                ctx.ArcTo(endPt, new Size(arc.Radius, arc.Radius), 0, isLarge, sweepDir, isStroked: true, isSmoothJoin: false);
            }
            sg.Freeze();
            return sg;
        }

        private void Press(string handle, MouseButtonEventArgs args)
        {
            if (args.ChangedButton == MouseButton.Left)
                beginDrag(handle, args);
        }
    }

    public FrameworkElement CreateVisual(Action<string, MouseButtonEventArgs> beginDrag)
        => new MeasureVisual(beginDrag);

    public void UpdateVisual(FrameworkElement visual, EditorObject item, bool selected, bool canEdit, double scale)
        => ((MeasureVisual)visual).Update(item, selected, canEdit, scale);

    public EditorGeometry Drag(EditorGeometry original, string handle, ImagePoint start, ImagePoint current)
    {
        var dx = current.X - start.X;
        var dy = current.Y - start.Y;

        return original switch
        {
            MeasureCircleGeometry circle => DragCircle(circle, handle, dx, dy, current),
            MeasureArcGeometry arc => DragArc(arc, handle, dx, dy, current),
            MeasureSegmentGeometry seg => DragSegment(seg, handle, dx, dy, current),
            _ => original,
        };
    }

    private static MeasureCircleGeometry DragCircle(MeasureCircleGeometry circle, string handle, double dx, double dy, ImagePoint current)
    {
        if (handle == HandleRadius)
        {
            var r = double.Hypot(current.X - circle.CenterX, current.Y - circle.CenterY);
            return double.IsFinite(r) && r >= MinRadius ? circle with { Radius = r } : circle;
        }

        return circle with { CenterX = circle.CenterX + dx, CenterY = circle.CenterY + dy };
    }

    private static MeasureArcGeometry DragArc(MeasureArcGeometry arc, string handle, double dx, double dy, ImagePoint current)
    {
        switch (handle)
        {
            case HandleRadius:
            {
                var r = double.Hypot(current.X - arc.CenterX, current.Y - arc.CenterY);
                return double.IsFinite(r) && r >= MinRadius ? arc with { Radius = r } : arc;
            }
            case HandleStartAngle:
            {
                var endAngle = arc.StartAngle + arc.SweepAngle;
                var newStart = Math.Atan2(-(current.Y - arc.CenterY), current.X - arc.CenterX);
                var sweep = Circle2D.NormalizeAngleTwoPi(endAngle - newStart);
                if (sweep < MinSweepAngle || sweep > 2 * Math.PI - MinSweepAngle) return arc;
                return arc with { StartAngle = newStart, SweepAngle = sweep };
            }
            case HandleEndAngle:
            {
                var newEnd = Math.Atan2(-(current.Y - arc.CenterY), current.X - arc.CenterX);
                var sweep = Circle2D.NormalizeAngleTwoPi(newEnd - arc.StartAngle);
                if (sweep < MinSweepAngle || sweep > 2 * Math.PI - MinSweepAngle) return arc;
                return arc with { SweepAngle = sweep };
            }
            default:
                return arc with { CenterX = arc.CenterX + dx, CenterY = arc.CenterY + dy };
        }
    }

    private static MeasureSegmentGeometry DragSegment(MeasureSegmentGeometry seg, string handle, double dx, double dy, ImagePoint current)
    {
        var candidate = handle switch
        {
            HandleStartPoint => seg with { StartX = current.X, StartY = current.Y },
            HandleEndPoint => seg with { EndX = current.X, EndY = current.Y },
            _ => new MeasureSegmentGeometry(seg.StartX + dx, seg.StartY + dy, seg.EndX + dx, seg.EndY + dy),
        };

        // 拖动中的瞬时非法形状（两端重合）：保留上一份合法值。
        var len = double.Hypot(candidate.EndX - candidate.StartX, candidate.EndY - candidate.StartY);
        return double.IsFinite(len) && len >= MinSegmentLength ? candidate : seg;
    }
}
