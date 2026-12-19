using Junevy.Imaging.Geometry;

namespace Junevy.Imaging.Frame;

/// <summary>Immutable image-space polyline. Coordinates use x=column, y=row.
/// Owns managed values only; renderers choose display colors independently.</summary>
public sealed class ImageContour
{
    public ImageContour(IEnumerable<(double X, double Y)> points)
        : this((points ?? throw new ArgumentNullException(nameof(points))).ToArray()) { }

    public IReadOnlyList<(double X, double Y)> Points { get; }

    // 公开入口都经这里：坐标有限性只在此校验，数组由本对象独占。
    private ImageContour((double X, double Y)[] ownedPoints)
    {
        foreach (var (x, y) in ownedPoints)
            if (!double.IsFinite(x) || !double.IsFinite(y))
                throw new ArgumentException("Contour coordinates must be finite.");
        Points = Array.AsReadOnly(ownedPoints);
    }

    /// <summary>按像素中心坐标变换模型轮廓，直接写入结果独占的点数组。</summary>
    public static ImageContour FromCoordinates(ReadOnlySpan<double> rows, ReadOnlySpan<double> columns,
        AffineTransform2D transform)
    {
        if (rows.Length != columns.Length) throw new ArgumentException("Contour coordinate counts differ.");
        var points = new (double X, double Y)[rows.Length];
        for (var i = 0; i < points.Length; i++)
            points[i] = transform.TransformPoint(columns[i], rows[i]);
        return new ImageContour(points);
    }

    /// <summary>HALCON 风格的行、列坐标：行为 Y、列为 X。</summary>
    public static ImageContour FromCoordinates(ReadOnlySpan<double> rows, ReadOnlySpan<double> columns)
    {
        if (rows.Length != columns.Length) throw new ArgumentException("Contour coordinate counts differ.");
        var points = new (double X, double Y)[rows.Length];
        for (var i = 0; i < points.Length; i++)
            points[i] = (columns[i], rows[i]);
        return new ImageContour(points);
    }
}
