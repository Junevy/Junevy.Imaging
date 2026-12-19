using Junevy.Imaging.ROI;

namespace Junevy.Imaging.Editing;

public enum RoiDragHandle { Move, Left, Top, Right, Bottom, TopLeft, TopRight, BottomLeft, BottomRight, Radius, Rotate }

/// <summary>
/// 拖动手柄对基本 ROI 几何的作用。每次都从手势开始时的几何与起止点重新计算，
/// 不累积误差，也不带 WPF 状态。坐标为原图像素，X 为列、Y 为行。
/// </summary>
public static class RoiDragGeometry
{
    // 拖动后保留的最小尺寸：矩形边长 1 像素，圆半径 0.5 像素。
    private const double MinimumSide = 1, MinimumRadius = .5;

    public static RoiGeometry Apply(RoiGeometry geometry, RoiDragHandle handle,
        double startX, double startY, double x, double y)
    {
        double dx = x - startX, dy = y - startY;
        if (handle == RoiDragHandle.Move) return Move(geometry, dx, dy);
        return geometry switch
        {
            // 圆只有半径可调：任何非移动手柄都把半径设为指针到圆心的距离。
            CircleGeometry c => new CircleGeometry(c.CenterX, c.CenterY,
                Math.Max(MinimumRadius, Distance(x, y, c.CenterX, c.CenterY))),
            RotatedRectangleGeometry r when handle == RoiDragHandle.Rotate => Rotate(r, startX, startY, x, y),
            RotatedRectangleGeometry r => ResizeRotated(r, handle, dx, dy),
            RectangleGeometry r => Resize(r.Left, r.Top, r.Right, r.Bottom, handle, dx, dy),
            _ => geometry
        };
    }

    private static RoiGeometry Move(RoiGeometry geometry, double dx, double dy) => geometry switch
    {
        RectangleGeometry r => new RectangleGeometry(r.Left + dx, r.Top + dy, r.Right + dx, r.Bottom + dy),
        RotatedRectangleGeometry r => new RotatedRectangleGeometry(r.CenterX + dx, r.CenterY + dy, r.AngleRadians, r.HalfWidth, r.HalfHeight),
        CircleGeometry c => new CircleGeometry(c.CenterX + dx, c.CenterY + dy, c.Radius),
        _ => geometry
    };

    // 按指针绕中心转过的角度旋转；指针离中心太近时方向不稳定，保持不变。
    private static RoiGeometry Rotate(RotatedRectangleGeometry r, double startX, double startY, double x, double y)
    {
        if (Distance(x, y, r.CenterX, r.CenterY) < MinimumRadius) return r;
        var delta = Math.Atan2(y - r.CenterY, x - r.CenterX) - Math.Atan2(startY - r.CenterY, startX - r.CenterX);
        // Screen y grows down; HALCON phi grows counterclockwise.
        var angle = Math.IEEERemainder(r.AngleRadians - delta, 2 * Math.PI);
        return new RotatedRectangleGeometry(r.CenterX, r.CenterY, angle, r.HalfWidth, r.HalfHeight);
    }

    // 把位移转到矩形自己的坐标系里缩放，对边不动，再把新的中心转回原图坐标。
    private static RoiGeometry ResizeRotated(RotatedRectangleGeometry r, RoiDragHandle handle, double dx, double dy)
    {
        var cos = Math.Cos(r.AngleRadians);
        var sin = Math.Sin(r.AngleRadians);
        var localX = cos * dx - sin * dy;
        var localY = sin * dx + cos * dy;
        var bounds = Resize(-r.HalfWidth, -r.HalfHeight, r.HalfWidth, r.HalfHeight, handle, localX, localY);
        var cx = (bounds.Left + bounds.Right) / 2;
        var cy = (bounds.Top + bounds.Bottom) / 2;
        return new RotatedRectangleGeometry(
            r.CenterX + cos * cx + sin * cy,
            r.CenterY - sin * cx + cos * cy,
            r.AngleRadians,
            (bounds.Right - bounds.Left) / 2,
            (bounds.Bottom - bounds.Top) / 2);
    }

    // 手柄名里含哪条边就移动哪条边；每条边都不能越过对边。
    private static RectangleGeometry Resize(double left, double top, double right, double bottom,
        RoiDragHandle handle, double dx, double dy)
    {
        if (handle is RoiDragHandle.Left or RoiDragHandle.TopLeft or RoiDragHandle.BottomLeft)
            left = Math.Min(right - MinimumSide, left + dx);
        if (handle is RoiDragHandle.Right or RoiDragHandle.TopRight or RoiDragHandle.BottomRight)
            right = Math.Max(left + MinimumSide, right + dx);
        if (handle is RoiDragHandle.Top or RoiDragHandle.TopLeft or RoiDragHandle.TopRight)
            top = Math.Min(bottom - MinimumSide, top + dy);
        if (handle is RoiDragHandle.Bottom or RoiDragHandle.BottomLeft or RoiDragHandle.BottomRight)
            bottom = Math.Max(top + MinimumSide, bottom + dy);
        return new RectangleGeometry(left, top, right, bottom);
    }

    private static double Distance(double x1, double y1, double x2, double y2)
        => Math.Sqrt(Math.Pow(x1 - x2, 2) + Math.Pow(y1 - y2, 2));
}
