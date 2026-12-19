using Junevy.Imaging.Frame;

namespace Junevy.Imaging.Geometry;

/// <summary>
/// 纯托管二维卡尺与几何轮廓构造器（零 native 句柄、零线程池争用），供 UI 拖动实时预览与计量结果批处理叠加共用。
/// 排布公式严格对齐 HALCON 24.11 <c>add_metrology_object_circle_measure</c> / <c>add_metrology_object_line_measure</c>：
/// 卡尺沿形状等距排开、两端各内缩半个卡尺宽度，矩形四角的点序与 <c>get_metrology_object_measures</c> 一致。
/// </summary>
public static class CaliperPreviewGeometry
{
    /// <summary>整圆至少的卡尺数（HALCON 下限）。</summary>
    public const int MinCircleCalipers = 3;

    /// <summary>圆弧至少的卡尺数（HALCON 下限）。</summary>
    public const int MinArcCalipers = 4;

    /// <summary>线段至少的卡尺数：HALCON 给 1 也会排成 2 个，这里直接要求 2，预览与执行才一致。</summary>
    public const int MinSegmentCalipers = 2;

    /// <summary>
    /// 按与 HALCON 计量模型一致的规则计算圆/圆弧的卡尺矩形及第 1 个卡尺的测量方向箭头（由圆心指向外侧）。
    /// 参数越界或圆弧跨度不足以容纳两端内缩时返回 <see cref="CaliperPreview.Empty"/>。
    /// </summary>
    public static CaliperPreview BuildCircleCalipers(Circle2D circle, int caliperCount, double caliperLength, double caliperWidth)
        => BuildCircleCalipers(circle, caliperCount, caliperLength, caliperWidth, reverse: false);

    public static CaliperPreview BuildCircleCalipers(Circle2D circle, int caliperCount, double caliperLength, double caliperWidth, bool reverse)
        => BuildPreview(CircleAxes(circle, caliperCount, caliperWidth, reverse), caliperCount, caliperLength, caliperWidth);

    /// <summary>按预览顺序枚举圆形卡尺的中心与向外测量方向，供后端直接采样。</summary>
    public static IEnumerable<((double X, double Y) Center, (double X, double Y) Normal)> CircleAxes(
        Circle2D circle, int caliperCount, double caliperWidth)
        => CircleAxes(circle, caliperCount, caliperWidth, reverse: false);

    public static IEnumerable<((double X, double Y) Center, (double X, double Y) Normal)> CircleAxes(
        Circle2D circle, int caliperCount, double caliperWidth, bool reverse)
    {
        ArgumentNullException.ThrowIfNull(circle);
        var isFull = circle.IsFullCircle;
        if (caliperCount < (isFull ? MinCircleCalipers : MinArcCalipers) || !double.IsFinite(caliperWidth) || caliperWidth <= 0)
            yield break;

        var radius = circle.Radius;
        var halfWidth = 0.5 * caliperWidth;

        double firstAngle;
        double angleStep;
        if (isFull)
        {
            firstAngle = 0.0;
            angleStep = GeometryValidation.TwoPi / caliperCount;
        }
        else
        {
            // HALCON 对圆弧两端各内缩 halfWidth / radius（即 measure_length2 / R）；剩余跨度不足 0 时不生成卡尺。
            var inset = halfWidth / radius;
            var usableSweep = circle.SweepAngle - (2.0 * inset);
            if (usableSweep <= 0.0)
                yield break;

            firstAngle = circle.StartAngle + inset;
            angleStep = usableSweep / (caliperCount - 1);
        }

        for (var i = 0; i < caliperCount; i++)
            yield return CirclePoint(circle, firstAngle + (i * angleStep), reverse);
    }

    /// <summary>
    /// 按与 HALCON 计量模型一致的规则计算线段的卡尺矩形及第 1 个卡尺的测量方向箭头。
    /// <para>测量方向是线段方向（起点 → 终点）在屏幕上顺时针转 90°，即"沿线段前进时的右手侧"（探针核对：
    /// 自上而下的竖线向左测，自左向右的横线向下测）；边缘极性按这个方向判定。</para>
    /// 参数越界或线段长度不足以容纳两端内缩时返回 <see cref="CaliperPreview.Empty"/>。
    /// </summary>
    public static CaliperPreview BuildSegmentCalipers(Segment2D segment, int caliperCount, double caliperLength, double caliperWidth)
        => BuildSegmentCalipers(segment, caliperCount, caliperLength, caliperWidth, reverse: false);

    public static CaliperPreview BuildSegmentCalipers(Segment2D segment, int caliperCount, double caliperLength, double caliperWidth, bool reverse)
        => BuildPreview(SegmentAxes(segment, caliperCount, caliperWidth, reverse), caliperCount, caliperLength, caliperWidth);

    /// <summary>按预览顺序枚举线段卡尺的中心与右手侧测量方向。</summary>
    public static IEnumerable<((double X, double Y) Center, (double X, double Y) Normal)> SegmentAxes(
        Segment2D segment, int caliperCount, double caliperWidth)
        => SegmentAxes(segment, caliperCount, caliperWidth, reverse: false);

    public static IEnumerable<((double X, double Y) Center, (double X, double Y) Normal)> SegmentAxes(
        Segment2D segment, int caliperCount, double caliperWidth, bool reverse)
    {
        ArgumentNullException.ThrowIfNull(segment);
        if (caliperCount < MinSegmentCalipers || !double.IsFinite(caliperWidth) || caliperWidth <= 0)
            yield break;

        var halfWidth = 0.5 * caliperWidth;
        var length = segment.Length;
        var usableLength = length - (2.0 * halfWidth);
        if (usableLength <= 0.0)
            yield break;

        var ux = (segment.EndX - segment.StartX) / length;
        var uy = (segment.EndY - segment.StartY) / length;
        var normal = reverse ? SegmentNormal(-ux, -uy) : SegmentNormal(ux, uy);
        var step = usableLength / (caliperCount - 1);

        for (var i = 0; i < caliperCount; i++)
        {
            var offset = halfWidth + (i * step);
            yield return ((segment.StartX + (offset * ux), segment.StartY + (offset * uy)), normal);
        }
    }

    private static CaliperPreview BuildPreview(
        IEnumerable<((double X, double Y) Center, (double X, double Y) Normal)> axes,
        int count, double length, double width)
    {
        if (!AreCaliperSizesValid(length, width))
            return CaliperPreview.Empty;
        using var axis = axes.GetEnumerator();
        if (!axis.MoveNext())
            return CaliperPreview.Empty;

        var (center, normal) = axis.Current;
        var arrow = BuildDirectionArrow(center, normal, length);
        var contours = new ImageContour[count];
        var index = 0;
        do
        {
            (center, normal) = axis.Current;
            contours[index++] = CaliperRectangle(center, normal, length / 2, width / 2);
        } while (axis.MoveNext());
        return new CaliperPreview(new ImageContourSet(contours, [0, count]), arrow);
    }

    /// <summary>线段的测量方向（单位向量）：方向 (ux, uy) 在屏幕上顺时针转 90°，与 HALCON 计量模型一致。</summary>
    public static (double X, double Y) SegmentNormal(double ux, double uy) => (-uy, ux);

    /// <summary>测量形状的基础轮廓（圆/圆弧采样折线、线段两点）；不认识的形状返回 <see langword="null"/>。</summary>
    public static ImageContour? SampleShapeContour(object? shape) => shape switch
    {
        Circle2D circle => SampleCircleContour(circle),
        Segment2D segment => new ImageContour([(segment.StartX, segment.StartY), (segment.EndX, segment.EndY)]),
        _ => null,
    };

    /// <summary>按弧长自适应采样圆或圆弧折线，用于结果叠加与预览渲染。</summary>
    public static ImageContour SampleCircleContour(Circle2D circle, int minSegments = 64, int maxSegments = 256)
    {
        ArgumentNullException.ThrowIfNull(circle);
        if (minSegments < 8) minSegments = 8;
        if (maxSegments < minSegments) maxSegments = minSegments;

        var segments = Math.Clamp((int)Math.Ceiling((circle.Radius * circle.SweepAngle) / 3.0), minSegments, maxSegments);
        var points = new (double X, double Y)[segments + 1];
        var isFull = circle.IsFullCircle;
        var step = circle.SweepAngle / segments;
        for (var i = 0; i < segments; i++)
        {
            var angle = circle.StartAngle + (i * step);
            var (sin, cos) = Math.SinCos(angle);
            points[i] = (circle.CenterX + (circle.Radius * cos), circle.CenterY - (circle.Radius * sin));
        }

        if (isFull)
        {
            points[segments] = points[0];
        }
        else
        {
            var (endSin, endCos) = Math.SinCos(circle.EndAngle);
            points[segments] = (circle.CenterX + (circle.Radius * endCos), circle.CenterY - (circle.Radius * endSin));
        }

        return new ImageContour(points);
    }

    /// <summary>为一批图像点生成 45° 斜十字折线，供同色合批放进单个 <see cref="ImageContourSet"/>。</summary>
    public static ImageContourSet BuildCrosses(ReadOnlySpan<(double X, double Y)> points, double halfSize = 3.0)
    {
        if (points.IsEmpty || !double.IsFinite(halfSize) || halfSize <= 0.0)
            return ImageContourSet.Empty;

        var contours = new ImageContour[points.Length * 2];
        for (var i = 0; i < points.Length; i++)
        {
            var (x, y) = points[i];
            contours[2 * i] = new ImageContour([(x - halfSize, y - halfSize), (x + halfSize, y + halfSize)]);
            contours[(2 * i) + 1] = new ImageContour([(x - halfSize, y + halfSize), (x + halfSize, y - halfSize)]);
        }

        return new ImageContourSet(contours, [0, contours.Length]);
    }

    private static bool AreCaliperSizesValid(double caliperLength, double caliperWidth)
        => double.IsFinite(caliperLength) && caliperLength > 0.0
            && double.IsFinite(caliperWidth) && caliperWidth > 0.0;

    /// <summary>圆上逆时针角 θ 处的点与径向（测量方向）单位向量；图像坐标 X=列、Y=行，径向为 (cosθ, -sinθ)。</summary>
    private static ((double X, double Y) Center, (double X, double Y) Normal) CirclePoint(Circle2D circle, double angle, bool reverse)
    {
        var (sin, cos) = Math.SinCos(angle);
        return ((circle.CenterX + (circle.Radius * cos), circle.CenterY - (circle.Radius * sin)), reverse ? (-cos, sin) : (cos, -sin));
    }

    /// <summary>
    /// 以测量方向 n 为长、其逆时针 90° 方向 t = (-n.Y, n.X) 为宽的卡尺矩形（闭合五点）。
    /// 点序 c+l-w、c-l-w、c-l+w、c+l+w 与 HALCON 返回的卡尺轮廓逐点一致（圆与线段同一规则）。
    /// </summary>
    private static ImageContour CaliperRectangle((double X, double Y) center, (double X, double Y) normal, double halfLength, double halfWidth)
    {
        var lx = halfLength * normal.X;
        var ly = halfLength * normal.Y;
        var wx = halfWidth * -normal.Y;
        var wy = halfWidth * normal.X;
        var (cx, cy) = center;
        var p0 = (cx + lx - wx, cy + ly - wy);
        return new ImageContour(
        [
            p0,
            (cx - lx - wx, cy - ly - wy),
            (cx - lx + wx, cy - ly + wy),
            (cx + lx + wx, cy + ly + wy),
            p0
        ]);
    }

    /// <summary>
    /// 在首个卡尺上沿测量方向画箭头（主干贯穿卡尺全长 + 双翼），提示边缘极性按哪个方向判定。
    /// 箭头长度按卡尺长度成比例（约 35%），不设固定上限：长卡尺或高分辨率图像上箭头也要显眼；
    /// 下限 6 像素保证短卡尺仍看得出是箭头，但不超过卡尺一半长度，避免箭头吞掉主干。
    /// </summary>
    private static ImageContourSet BuildDirectionArrow(
        (double X, double Y) center,
        (double X, double Y) normal,
        double caliperLength)
    {
        var halfLength = 0.5 * caliperLength;
        var (nx, ny) = normal;
        var tx = -ny;
        var ty = nx;
        var tail = (center.X - (halfLength * nx), center.Y - (halfLength * ny));
        var tipX = center.X + (halfLength * nx);
        var tipY = center.Y + (halfLength * ny);
        var headLength = Math.Min(Math.Max(caliperLength * 0.35, 6.0), halfLength);
        var headHalfWidth = headLength * 0.6;
        var baseCenterX = tipX - (headLength * nx);
        var baseCenterY = tipY - (headLength * ny);

        return new ImageContourSet(
        [
            new ImageContour([tail, (tipX, tipY)]),
            new ImageContour(
            [
                (baseCenterX + (headHalfWidth * tx), baseCenterY + (headHalfWidth * ty)),
                (tipX, tipY),
                (baseCenterX - (headHalfWidth * tx), baseCenterY - (headHalfWidth * ty))
            ])
        ], [0, 2]);
    }
}
