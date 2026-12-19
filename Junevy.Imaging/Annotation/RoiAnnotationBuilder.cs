using Junevy.Imaging.Frame;
using Junevy.Imaging.ROI;

namespace Junevy.Imaging.Annotation;

/// <summary>
/// 将 <see cref="RoiSet"/> 或单个 <see cref="RoiGeometry"/> 采样为矢量轮廓叠加项，
/// 供 <see cref="ImageAnnotationBurner"/> 离屏烧入效果图使用。
/// </summary>
public static class RoiAnnotationBuilder
{
    public static AnnotationColor DefaultKeepColor => OverlayPalette.RoiKeep;
    public static AnnotationColor DefaultRejectColor => OverlayPalette.RoiReject;

    /// <summary>把启用的 ROI 集合转换为轮廓叠加项并追加到 <paramref name="target"/>。</summary>
    public static void AppendContours(
        RoiSet rois,
        ICollection<ImageAnnotation> target,
        AnnotationColor? keepColor = null,
        AnnotationColor? rejectColor = null,
        int lineWidth = 2)
    {
        ArgumentNullException.ThrowIfNull(rois);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lineWidth);

        var keep = keepColor ?? DefaultKeepColor;
        var reject = rejectColor ?? DefaultRejectColor;
        foreach (var roi in rois)
        {
            if (!roi.Enabled) continue;
            var contour = SampleContour(roi.Geometry);
            if (contour is null) continue;
            var color = roi.Purpose == RoiPurpose.Reject ? reject : keep;
            target.Add(new ContourAnnotation(new ImageContourSet([contour], [0, 1]), color, lineWidth));
        }
    }

    /// <summary>将单个 ROI 几何采样为闭合像素中心轮廓。</summary>
    public static ImageContour? SampleContour(RoiGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        switch (geometry)
        {
            case RectangleGeometry r:
                return new ImageContour([
                    (r.Left, r.Top), (r.Right, r.Top),
                    (r.Right, r.Bottom), (r.Left, r.Bottom),
                    (r.Left, r.Top)
                ]);

            case RotatedRectangleGeometry r:
            {
                var cos = Math.Cos(r.AngleRadians);
                var sin = Math.Sin(r.AngleRadians);
                (double X, double Y) Map(double lx, double ly)
                    => (r.CenterX + cos * lx + sin * ly, r.CenterY - sin * lx + cos * ly);
                var p0 = Map(-r.HalfWidth, -r.HalfHeight);
                return new ImageContour([
                    p0, Map(r.HalfWidth, -r.HalfHeight),
                    Map(r.HalfWidth, r.HalfHeight), Map(-r.HalfWidth, r.HalfHeight), p0
                ]);
            }

            case CustomRoiGeometry custom:
                var points = custom.Outline;
                if (points.Count < 3) throw new ArgumentException("自定义轮廓至少需要三个顶点。");
                return new ImageContour(points.Append(points[0]));

            case PolygonGeometry polygon:
                return new ImageContour(polygon.Vertices.Append(polygon.Vertices[0]));

            case CircleGeometry c:
            {
                const int segments = 72;
                var pts = new (double X, double Y)[segments + 1];
                for (var i = 0; i <= segments; i++)
                {
                    var angle = 2.0 * Math.PI * i / segments;
                    pts[i] = (c.CenterX + Math.Cos(angle) * c.Radius, c.CenterY - Math.Sin(angle) * c.Radius);
                }
                return new ImageContour(pts);
            }

            default:
                return null;
        }
    }
}
