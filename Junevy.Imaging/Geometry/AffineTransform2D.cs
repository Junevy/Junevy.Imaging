namespace Junevy.Imaging.Geometry;

/// <summary>
/// Immutable managed representation of a two-dimensional affine transform.
/// Image coordinates use x=column, y=row. x'=Sx*x+Shy*y+Tx,
/// y'=Shx*x+Sy*y+Ty. It owns no native resources.
/// <para>几何值（点、线段、圆、旋转矩形）的变换数学只在这里：消费者不自行判断刚体或相似，
/// 只有相似变换（等比缩放 + 旋转 + 平移，无错切、无镜像）能套到几何值上，其余一律抛 <see cref="ArgumentException"/>。
/// 注意结构体的 <c>default</c> 是全零矩阵而不是单位变换，它不是相似变换，<c>Apply</c> 会拒绝，不会静默把形状压到原点。</para>
/// <para>角度单位弧度，屏幕上逆时针为正（与 <see cref="Circle2D"/>、HALCON <c>vector_angle_to_rigid</c> 一致）：
/// 绕原点转 Δ 的刚体是 <c>Sx = Sy = cosΔ</c>、<c>Shy = sinΔ</c>、<c>Shx = −sinΔ</c>。</para>
/// </summary>
public readonly record struct AffineTransform2D(
    double Sx,
    double Shy,
    double Shx,
    double Sy,
    double Tx,
    double Ty)
{
    // 相似判定与求逆的相对容差：HALCON 与托管路径产出的矩阵只差浮点舍入，远小于它；错切、镜像的偏差远大于它。
    private const double RelativeTolerance = 1e-9;
    private const double SingularTolerance = 1e-12;

    /// <summary>单位变换（不移动任何东西）。</summary>
    public static AffineTransform2D Identity { get; } = new(1.0, 0.0, 0.0, 1.0, 0.0, 0.0);

    /// <summary>
    /// 把"基准位姿"变成"本次位姿"的相似变换：绕基准点按倍率缩放并转 Δ（角度差规范到 (-π, π]）再平移到本次位置，
    /// 与 HALCON <c>vector_angle_to_rigid</c> 同一约定（x = 列、y = 行）。
    /// </summary>
    public static AffineTransform2D FromPoses(double refX, double refY, double refAngle, double x, double y, double angle, double scale = 1)
    {
        GeometryValidation.Finite(refX, nameof(refX));
        GeometryValidation.Finite(refY, nameof(refY));
        GeometryValidation.Finite(refAngle, nameof(refAngle));
        GeometryValidation.Finite(x, nameof(x));
        GeometryValidation.Finite(y, nameof(y));
        GeometryValidation.Finite(angle, nameof(angle));

        var (sin, cos) = Math.SinCos(NormalizeAngle(angle - refAngle));
        GeometryValidation.Finite(scale, nameof(scale));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(scale);
        sin *= scale;
        cos *= scale;
        // x' = cos·(X−refX) + sin·(Y−refY) + x，y' = −sin·(X−refX) + cos·(Y−refY) + y，展开成线性部分与平移。
        return new AffineTransform2D(
            cos,
            sin,
            -sin,
            cos,
            x - (cos * refX) - (sin * refY),
            y + (sin * refX) - (cos * refY));
    }

    /// <summary>把角度规范到 (-π, π]（找直线的角度在 ±π 附近换号，匹配角度也可能是 [0, 2π)，求差前后都要规范）。</summary>
    public static double NormalizeAngle(double radians)
    {
        GeometryValidation.Finite(radians, nameof(radians));
        var wrapped = Math.IEEERemainder(radians, GeometryValidation.TwoPi);
        return wrapped <= -Math.PI ? wrapped + GeometryValidation.TwoPi : wrapped;
    }

    /// <summary>
    /// 旋转分量 <c>atan2(Shy, Sx)</c>，弧度 (-π, π]，屏幕逆时针为正；刚体与相似变换下即旋转角（一般仿射下只是近似）。
    /// 计算字段，不进序列化；相似判定与绑定路径的 <c>Transform.Angle</c> 都用它，公式只在这里。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public double Angle => Math.Atan2(Shy, Sx);

    /// <summary>六个分量都是有限数（全零默认值也算有限，是否可用另由 <see cref="TryGetSimilarity"/> 等判定）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsFinite => double.IsFinite(Sx) && double.IsFinite(Shy) && double.IsFinite(Shx)
        && double.IsFinite(Sy) && double.IsFinite(Tx) && double.IsFinite(Ty);

    public (double X, double Y) TransformPoint(double x, double y)
        => (Sx * x + Shy * y + Tx, Shx * x + Sy * y + Ty);

    /// <summary>一般仿射求逆；行列式相对矩阵量级接近 0（含全零默认值）时抛 <see cref="InvalidOperationException"/>。</summary>
    public AffineTransform2D Inverse()
    {
        var determinant = (Sx * Sy) - (Shy * Shx);
        var magnitude = (Sx * Sx) + (Shy * Shy) + (Shx * Shx) + (Sy * Sy);
        if (!double.IsFinite(determinant) || !(Math.Abs(determinant) > SingularTolerance * magnitude))
            throw new InvalidOperationException("仿射变换不可逆。");

        return new AffineTransform2D(
            Sy / determinant,
            -Shy / determinant,
            -Shx / determinant,
            Sx / determinant,
            ((Shy * Ty) - (Sy * Tx)) / determinant,
            ((Shx * Tx) - (Sx * Ty)) / determinant);
    }

    /// <summary>
    /// 是否为相似变换（等比缩放 + 旋转 + 平移，无错切、无镜像）；是则给出缩放比与旋转角（弧度，(-π, π]）。
    /// 不是（含全零默认值与含非有限分量）时两个输出为 1 与 0。
    /// </summary>
    public bool TryGetSimilarity(out double scale, out double rotation)
    {
        scale = 1.0;
        rotation = 0.0;
        var candidateScale = Math.Sqrt((Sx * Sx) + (Shy * Shy));
        if (!double.IsFinite(candidateScale) || !(candidateScale > 0.0)
            || !double.IsFinite(Sy) || !double.IsFinite(Shx) || !double.IsFinite(Tx) || !double.IsFinite(Ty))
            return false;

        var tolerance = RelativeTolerance * candidateScale;
        if (Math.Abs(Sy - Sx) > tolerance || Math.Abs(Shx + Shy) > tolerance)
            return false;

        scale = candidateScale;
        rotation = Angle;
        return true;
    }

    public Point2D Apply(Point2D point)
    {
        ArgumentNullException.ThrowIfNull(point);
        RequireSimilarity();
        var (x, y) = TransformPoint(point.X, point.Y);
        return new Point2D(x, y);
    }

    /// <summary>变换两个端点；方向（起点 → 终点）随之旋转，测量方向因此跟着工件转。</summary>
    public Segment2D Apply(Segment2D segment)
    {
        ArgumentNullException.ThrowIfNull(segment);
        RequireSimilarity();
        var (startX, startY) = TransformPoint(segment.StartX, segment.StartY);
        var (endX, endY) = TransformPoint(segment.EndX, segment.EndY);
        return new Segment2D(startX, startY, endX, endY);
    }

    /// <summary>圆心变换，起始角加旋转角（跨度不变），半径乘缩放比；整圆仍是整圆。</summary>
    public Circle2D Apply(Circle2D circle)
    {
        ArgumentNullException.ThrowIfNull(circle);
        var (scale, rotation) = RequireSimilarity();
        var (centerX, centerY) = TransformPoint(circle.CenterX, circle.CenterY);
        return new Circle2D(centerX, centerY, circle.Radius * scale, circle.StartAngle + rotation, circle.SweepAngle);
    }

    /// <summary>中心变换，转角加旋转角，两半轴乘缩放比。</summary>
    public RotatedRectangle2D Apply(RotatedRectangle2D rectangle)
    {
        ArgumentNullException.ThrowIfNull(rectangle);
        var (scale, rotation) = RequireSimilarity();
        var (centerX, centerY) = TransformPoint(rectangle.CenterX, rectangle.CenterY);
        return new RotatedRectangle2D(
            centerX,
            centerY,
            rectangle.AngleRadians + rotation,
            rectangle.HalfWidth * scale,
            rectangle.HalfHeight * scale);
    }

    /// <summary>按运行时类型分派到上面的重载；不认识的类型抛 <see cref="ArgumentException"/>。</summary>
    public object Apply(object shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        return shape switch
        {
            Point2D point => Apply(point),
            Segment2D segment => Apply(segment),
            Circle2D circle => Apply(circle),
            RotatedRectangle2D rectangle => Apply(rectangle),
            _ => throw new ArgumentException($"不支持变换的几何类型：{shape.GetType().Name}。", nameof(shape)),
        };
    }

    private (double Scale, double Rotation) RequireSimilarity()
        => TryGetSimilarity(out var scale, out var rotation)
            ? (scale, rotation)
            : throw new ArgumentException("仿射变换不是相似变换（等比缩放 + 旋转 + 平移），不能作用于几何值。");
}
