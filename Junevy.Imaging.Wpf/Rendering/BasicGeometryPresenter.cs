using Junevy.Imaging.Editing;
using Junevy.Imaging.ROI;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using RectGeometry = Junevy.Imaging.ROI.RectangleGeometry;
using ShapePath = System.Windows.Shapes.Path;

namespace Junevy.Imaging.Wpf.Rendering;

/// <summary>
/// 单个基本几何图元的保留式显示。拖动只改坐标，复用轮廓、手柄、画刷与旋转弧线。
/// 所有位置都是原图坐标；线宽与手柄尺寸除以缩放比例，在屏幕上保持固定大小。
/// </summary>
internal sealed class BasicGeometryPresenter(Canvas canvas, Action<EditorObject, RoiDragHandle, MouseButtonEventArgs> selected)
{
    // 八个缩放手柄在图形局部坐标里的位置（以半宽、半高为单位），从左上角顺时针。
    private static readonly (RoiDragHandle Handle, double X, double Y)[] ResizeHandles =
    [
        (RoiDragHandle.TopLeft, -1, -1), (RoiDragHandle.Top, 0, -1),
        (RoiDragHandle.TopRight, 1, -1), (RoiDragHandle.Right, 1, 0),
        (RoiDragHandle.BottomRight, 1, 1), (RoiDragHandle.Bottom, 0, 1),
        (RoiDragHandle.BottomLeft, -1, 1), (RoiDragHandle.Left, -1, 0)
    ];
    private static readonly DoubleCollection DisabledDash = CreateDash();

    private readonly List<Shape> handles = [];
    private readonly RotateTransform rotation = new();
    private Shape? outline;
    private EditorObject? current;
    // 当前这组手柄是为哪种形状建的；None 表示没有手柄（未选中或不可编辑）。
    private RoiShape handleKind;
    private uint? color;
    private uint? fillColor;
    private PathGeometry? arcGeometry;

    public void Update(EditorObject item, bool isSelected, bool canEdit, double scale)
    {
        canvas.Dispatcher.VerifyAccess();
        scale = Math.Max(.01, scale);
        current = item;
        var box = Box.Of(item.Geometry);
        var shape = EnsureOutline(item.Geometry is CircleGeometry);
        PlaceOutline(shape, box, item.Geometry is RotatedRectangleGeometry);
        StyleOutline(shape, item, isSelected, canEdit, scale);
        EnsureHandles(isSelected && canEdit ? ((RoiGeometry)item.Geometry).Shape : RoiShape.None);
        PlaceHandles(box, scale);
    }

    // 圆与矩形用不同的 Shape；类型不变时复用同一个轮廓对象。
    private Shape EnsureOutline(bool circle)
    {
        if (outline is not null && outline is Ellipse == circle) return outline;
        if (outline is not null) canvas.Children.Remove(outline);
        outline = circle ? new Ellipse() : new Rectangle();
        outline.MouseDown += (_, args) => Press(RoiDragHandle.Move, args);
        canvas.Children.Insert(0, outline);
        color = null;
        fillColor = null;
        return outline;
    }

    private void PlaceOutline(Shape shape, Box box, bool rotated)
    {
        shape.Width = box.HalfWidth * 2;
        shape.Height = box.HalfHeight * 2;
        Canvas.SetLeft(shape, box.CenterX - box.HalfWidth);
        Canvas.SetTop(shape, box.CenterY - box.HalfHeight);
        // HALCON phi 逆时针为正，WPF 旋转顺时针为正（屏幕 y 向下）。
        rotation.Angle = -box.Phi * 180 / Math.PI;
        rotation.CenterX = box.HalfWidth;
        rotation.CenterY = box.HalfHeight;
        shape.RenderTransform = rotated ? rotation : Transform.Identity;
    }

    private void StyleOutline(Shape shape, EditorObject item, bool isSelected, bool canEdit, double scale)
    {
        if (color != item.ColorArgb)
        {
            color = item.ColorArgb;
            var brush = new SolidColorBrush(Color.FromArgb(
                (byte)(item.ColorArgb >> 24), (byte)(item.ColorArgb >> 16), (byte)(item.ColorArgb >> 8), (byte)item.ColorArgb));
            brush.Freeze();
            shape.Stroke = brush;
        }
        shape.StrokeThickness = (isSelected ? 2 : 1.25) / scale;
        shape.StrokeDashArray = item.Enabled ? null : DisabledDash;
        shape.Opacity = item.Enabled ? 1 : .35;
        // FillArgb 为 0 时用透明填充（保证图形内部仍可点中）；非 0 时用半透明填充区分区域绘制与普通 ROI。
        if (fillColor != item.FillArgb)
        {
            fillColor = item.FillArgb;
            if (item.FillArgb == 0)
            {
                shape.Fill = Brushes.Transparent;
            }
            else
            {
                var fillBrush = new SolidColorBrush(Color.FromArgb(
                    (byte)(item.FillArgb >> 24), (byte)(item.FillArgb >> 16), (byte)(item.FillArgb >> 8), (byte)item.FillArgb));
                fillBrush.Freeze();
                shape.Fill = fillBrush;
            }
        }
        shape.Cursor = canEdit ? Cursors.SizeAll : Cursors.Arrow;
    }

    // 手柄只在形状种类变化时重建：圆 1 个半径手柄；矩形 8 个缩放手柄；旋转矩形再加旋转弧线。
    private void EnsureHandles(RoiShape kind)
    {
        if (kind == handleKind) return;
        foreach (var handle in handles) canvas.Children.Remove(handle);
        handles.Clear();
        arcGeometry = null;
        handleKind = kind;
        if (kind == RoiShape.None) return;
        if (kind == RoiShape.Circle)
        {
            AddSquare(RoiDragHandle.Radius);
            return;
        }

        foreach (var handle in ResizeHandles) AddSquare(handle.Handle);
        if (kind != RoiShape.Rectangle2) return;
        var figure = new PathFigure();
        figure.Segments.Add(new ArcSegment { SweepDirection = SweepDirection.Clockwise, IsStroked = true });
        arcGeometry = new PathGeometry([figure]);
        // 同一条弧画两遍：透明的宽线扩大可点中范围，告警色细线是看得见的部分。
        // 手柄颜色按主题画刷的键引用（不写颜色字面量）；本层不引用控件库，键由宿主的应用级主题提供。
        AddHandle(new ShapePath { Data = arcGeometry, Stroke = Brushes.Transparent, Cursor = Cursors.Hand }, RoiDragHandle.Rotate);
        var arc = new ShapePath { Data = arcGeometry, Cursor = Cursors.Hand, Style = DefaultBrushes.RotateArcStyle };
        arc.SetResourceReference(Shape.StrokeProperty, "Theme.Brush.Status.Warning");
        AddHandle(arc, RoiDragHandle.Rotate);
    }

    private void PlaceHandles(Box box, double scale)
    {
        if (handleKind == RoiShape.None) return;
        if (handleKind == RoiShape.Circle)
        {
            PlaceSquare(handles[0], new Point(box.CenterX + box.HalfWidth, box.CenterY), scale);
            return;
        }

        for (var i = 0; i < ResizeHandles.Length; i++)
            PlaceSquare(handles[i], box.Map(ResizeHandles[i].X * box.HalfWidth, ResizeHandles[i].Y * box.HalfHeight), scale);
        if (arcGeometry is null) return;
        // 旋转弧线贴在右下角外侧，半径 22 屏幕像素。
        var radius = 22 / scale;
        var figure = arcGeometry.Figures[0];
        var arc = (ArcSegment)figure.Segments[0];
        figure.StartPoint = box.Map(box.HalfWidth + radius, box.HalfHeight);
        arc.Point = box.Map(box.HalfWidth, box.HalfHeight + radius);
        arc.Size = new Size(radius, radius);
        arc.RotationAngle = -box.Phi * 180 / Math.PI;
        handles[ResizeHandles.Length].StrokeThickness = 14 / scale;
        handles[ResizeHandles.Length + 1].StrokeThickness = 3 / scale;
    }

    private static void PlaceSquare(Shape handle, Point centre, double scale)
    {
        var size = 8 / scale;
        handle.Width = handle.Height = size;
        handle.StrokeThickness = 1.5 / scale;
        Canvas.SetLeft(handle, centre.X - size / 2);
        Canvas.SetTop(handle, centre.Y - size / 2);
    }

    private void AddSquare(RoiDragHandle handle)
    {
        var square = new Rectangle
        {
            Cursor = Cursors.Cross,
            ToolTip = handle == RoiDragHandle.Radius ? "Drag to resize radius" : "Drag to resize",
            Style = DefaultBrushes.HandleStyle,
        };
        square.SetResourceReference(Shape.FillProperty, "Theme.Brush.Background.App");
        square.SetResourceReference(Shape.StrokeProperty, "Theme.Brush.Accent.Primary");
        AddHandle(square, handle);
    }

    private void AddHandle(Shape shape, RoiDragHandle handle)
    {
        shape.MouseDown += (_, args) => Press(handle, args);
        Panel.SetZIndex(shape, 10);
        handles.Add(shape);
        canvas.Children.Add(shape);
    }

    // 报告的总是当前显示的对象，而不是创建图元时的那个。
    private void Press(RoiDragHandle handle, MouseButtonEventArgs args)
    {
        if (args.ChangedButton == MouseButton.Left) selected(current!, handle, args);
    }

    private static DoubleCollection CreateDash()
    {
        var result = new DoubleCollection([3, 2]);
        result.Freeze();
        return result;
    }

    /// <summary>三种基本几何的统一描述：中心、半宽、半高与 HALCON 角度（非旋转矩形为 0）。</summary>
    private readonly record struct Box(double CenterX, double CenterY, double HalfWidth, double HalfHeight, double Phi)
    {
        public static Box Of(EditorGeometry geometry) => geometry switch
        {
            RectGeometry r => new((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2, (r.Right - r.Left) / 2, (r.Bottom - r.Top) / 2, 0),
            RotatedRectangleGeometry r => new(r.CenterX, r.CenterY, r.HalfWidth, r.HalfHeight, r.AngleRadians),
            CircleGeometry c => new(c.CenterX, c.CenterY, c.Radius, c.Radius, 0),
            _ => throw new ArgumentException("不支持的基础几何。")
        };

        /// <summary>图形局部坐标 → 原图坐标。</summary>
        public Point Map(double x, double y)
        {
            var cosine = Math.Cos(Phi);
            var sine = Math.Sin(Phi);
            return new(CenterX + cosine * x + sine * y, CenterY - sine * x + cosine * y);
        }
    }
}
