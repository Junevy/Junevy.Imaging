using System.Text.Json.Serialization;

namespace Junevy.Imaging.Geometry;

internal static class GeometryValidation
{
    public const double TwoPi = 2.0 * Math.PI;
    public const double FullCircleTolerance = 1e-9;

    public static double Finite(double value, string paramName)
        => double.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(paramName, value, "几何数值必须为有限浮点数。");

    public static double Positive(double value, string paramName)
        => Finite(value, paramName) > 0 ? value : throw new ArgumentOutOfRangeException(paramName, value, "几何尺寸必须大于 0。");
}

/// <summary>
/// 图像坐标系中的二维点（X = 列，Y = 行，单位为像素）。
/// 采用不可变引用类型避免值类型装箱与 <c>default</c> 绕过构造校验。
/// </summary>
public sealed record Point2D
{
    public Point2D(double x, double y)
    {
        X = GeometryValidation.Finite(x, nameof(x));
        Y = GeometryValidation.Finite(y, nameof(y));
    }

    public double X { get; }

    public double Y { get; }
}

/// <summary>
/// 图像坐标系中的有向线段（X = 列，Y = 行，单位为像素）。直线亦由两点确定，具体语义由消费节点解释。
/// </summary>
public sealed record Segment2D
{
    public Segment2D(double startX, double startY, double endX, double endY)
    {
        StartX = GeometryValidation.Finite(startX, nameof(startX));
        StartY = GeometryValidation.Finite(startY, nameof(startY));
        EndX = GeometryValidation.Finite(endX, nameof(endX));
        EndY = GeometryValidation.Finite(endY, nameof(endY));

        var dx = EndX - StartX;
        var dy = EndY - StartY;
        if (dx * dx + dy * dy <= 0.0)
            throw new ArgumentException("线段起点与终点不能重合。");
    }

    public double StartX { get; }

    public double StartY { get; }

    public double EndX { get; }

    public double EndY { get; }

    [JsonIgnore]
    public double Length
    {
        get
        {
            var dx = EndX - StartX;
            var dy = EndY - StartY;
            return Math.Sqrt((dx * dx) + (dy * dy));
        }
    }

    /// <summary>
    /// 方向角（起点 → 终点），弧度 (-π, π]，相对图像 X 轴、屏幕上逆时针为正（与 HALCON <c>angle_lx</c> 一致）。
    /// 方向是线段本身的性质，所以是计算字段而不是另一个输出。
    /// </summary>
    [JsonIgnore]
    public double Angle => Math.Atan2(-(EndY - StartY), EndX - StartX);
}

/// <summary>
/// 图像坐标系中的圆或圆弧（X = 列，Y = 行，角度单位为弧度、屏幕上逆时针为正）。
/// <para>使用 <c>(StartAngle, SweepAngle)</c> 表达圆弧，避免跨 0 弧度轴折回后与整圆混淆或丢失跨度；
/// 接近 <c>2π</c> 的跨度会在构造时统一规范为整圆（<c>StartAngle = 0</c>、<c>SweepAngle = 2π</c>）。</para>
/// </summary>
public sealed record Circle2D
{
    public Circle2D(double centerX, double centerY, double radius, double startAngle, double sweepAngle)
    {
        CenterX = GeometryValidation.Finite(centerX, nameof(centerX));
        CenterY = GeometryValidation.Finite(centerY, nameof(centerY));
        Radius = GeometryValidation.Positive(radius, nameof(radius));
        var normalizedStart = NormalizeAngleTwoPi(GeometryValidation.Finite(startAngle, nameof(startAngle)));
        var finiteSweep = GeometryValidation.Positive(sweepAngle, nameof(sweepAngle));
        if (finiteSweep > GeometryValidation.TwoPi + GeometryValidation.FullCircleTolerance)
            throw new ArgumentOutOfRangeException(nameof(sweepAngle), sweepAngle, "圆弧跨度不能超过 2π。");

        // 整圆在起始角上具有旋转对称性，归一化为 [0, 2π) 整圆可保证等价圆的相等性与计划戳稳定。
        if (finiteSweep >= GeometryValidation.TwoPi - GeometryValidation.FullCircleTolerance)
        {
            StartAngle = 0.0;
            SweepAngle = GeometryValidation.TwoPi;
        }
        else
        {
            StartAngle = normalizedStart;
            SweepAngle = finiteSweep;
        }
    }

    public double CenterX { get; }

    public double CenterY { get; }

    public double Radius { get; }

    public double StartAngle { get; }

    public double SweepAngle { get; }

    [JsonIgnore]
    public double EndAngle => StartAngle + SweepAngle;

    [JsonIgnore]
    public bool IsFullCircle => SweepAngle >= GeometryValidation.TwoPi - GeometryValidation.FullCircleTolerance;

    public static Circle2D Full(double centerX, double centerY, double radius)
        => new(centerX, centerY, radius, 0.0, GeometryValidation.TwoPi);

    /// <summary>从 HALCON 绘图对象等折回 mod 2π 的起止角还原圆弧（屏幕逆时针为正）。</summary>
    public static Circle2D FromStartEndAngles(double centerX, double centerY, double radius, double rawStartAngle, double rawEndAngle)
    {
        var start = NormalizeAngleTwoPi(GeometryValidation.Finite(rawStartAngle, nameof(rawStartAngle)));
        var end = NormalizeAngleTwoPi(GeometryValidation.Finite(rawEndAngle, nameof(rawEndAngle)));
        var sweep = end - start;
        if (sweep <= GeometryValidation.FullCircleTolerance)
            sweep += GeometryValidation.TwoPi;
        return new Circle2D(centerX, centerY, radius, start, sweep);
    }

    public static double NormalizeAngleTwoPi(double radians)
    {
        GeometryValidation.Finite(radians, nameof(radians));
        var wrapped = radians % GeometryValidation.TwoPi;
        if (wrapped < 0.0) wrapped += GeometryValidation.TwoPi;
        if (wrapped >= GeometryValidation.TwoPi) wrapped = 0.0;
        return wrapped;
    }
}

/// <summary>
/// 图像坐标系中的旋转矩形（对应 HALCON <c>rectangle2</c> 的中心、转角弧度与两半轴长度）。
/// </summary>
public sealed record RotatedRectangle2D
{
    public RotatedRectangle2D(double centerX, double centerY, double angleRadians, double halfWidth, double halfHeight)
    {
        CenterX = GeometryValidation.Finite(centerX, nameof(centerX));
        CenterY = GeometryValidation.Finite(centerY, nameof(centerY));
        AngleRadians = GeometryValidation.Finite(angleRadians, nameof(angleRadians));
        HalfWidth = GeometryValidation.Positive(halfWidth, nameof(halfWidth));
        HalfHeight = GeometryValidation.Positive(halfHeight, nameof(halfHeight));
    }

    public double CenterX { get; }

    public double CenterY { get; }

    public double AngleRadians { get; }

    public double HalfWidth { get; }

    public double HalfHeight { get; }
}
