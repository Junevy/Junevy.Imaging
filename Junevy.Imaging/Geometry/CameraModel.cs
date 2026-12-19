using System.Text.Json.Serialization;

namespace Junevy.Imaging.Geometry;

/// <summary>多项式的坐标单位、切向系数顺序和求值方向。旧方案默认使用 HALCON 模型。</summary>
public enum CameraDistortionModel { HalconPolynomial = 0, OpenCvBrownConrady = 1 }

/// <summary>
/// 相机镜头模型：负责原始像素与无畸变像素之间的双向换算。
/// <para>
/// 无畸变像素与原图共用同一套内参矩阵 K（坐标系不变，仅去除畸变），不包含物理单位尺度。
/// HALCON 多项式在米制畸变坐标上直接去畸变；OpenCV 五系数模型在归一化相机坐标上直接加畸变。反方向由 Newton 迭代求解。
/// </para>
/// </summary>
public sealed record CameraModel
{
    private const int MaxDistortIterations = 25;
    private const double DistortStopResidualPixels = 1e-9;
    private const double DistortAcceptResidualPixels = 1e-6;

    public CameraModel(
        double focus,
        double k1,
        double k2,
        double k3,
        double p1,
        double p2,
        double sx,
        double sy,
        double cx,
        double cy,
        int width,
        int height,
        bool estimated = false)
        : this(focus, k1, k2, k3, p1, p2, sx, sy, cx, cy, width, height, estimated, CameraDistortionModel.HalconPolynomial) { }

    [JsonConstructor]
    public CameraModel(double focus, double k1, double k2, double k3, double p1, double p2,
        double sx, double sy, double cx, double cy, int width, int height, bool estimated, CameraDistortionModel distortionModel)
    {
        if (!Enum.IsDefined(distortionModel)) throw new ArgumentOutOfRangeException(nameof(distortionModel));
        DistortionModel = distortionModel;
        Focus = GeometryValidation.Positive(focus, nameof(focus));
        K1 = GeometryValidation.Finite(k1, nameof(k1));
        K2 = GeometryValidation.Finite(k2, nameof(k2));
        K3 = GeometryValidation.Finite(k3, nameof(k3));
        P1 = GeometryValidation.Finite(p1, nameof(p1));
        P2 = GeometryValidation.Finite(p2, nameof(p2));
        Sx = GeometryValidation.Positive(sx, nameof(sx));
        Sy = GeometryValidation.Positive(sy, nameof(sy));
        Cx = GeometryValidation.Finite(cx, nameof(cx));
        Cy = GeometryValidation.Finite(cy, nameof(cy));
        if (width <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), width, "图像宽度必须大于 0。");
        if (height <= 0)
            throw new ArgumentOutOfRangeException(nameof(height), height, "图像高度必须大于 0。");

        Width = width;
        Height = height;
        Estimated = estimated;
    }

    public CameraDistortionModel DistortionModel { get; }
    private bool IsOpenCv => DistortionModel == CameraDistortionModel.OpenCvBrownConrady;
    private double ScaleX => IsOpenCv ? 1 / Fx : Sx;
    private double ScaleY => IsOpenCv ? 1 / Fy : Sy;
    private double TangentialX => IsOpenCv ? P2 : P1;
    private double TangentialY => IsOpenCv ? P1 : P2;

    public double Focus { get; }

    public double K1 { get; }

    public double K2 { get; }

    public double K3 { get; }

    public double P1 { get; }

    public double P2 { get; }

    public double Sx { get; }

    public double Sy { get; }

    public double Cx { get; }

    public double Cy { get; }

    public int Width { get; }

    public int Height { get; }

    /// <summary>单张标定模式求出的内参标为估计值（焦距与工作距离存在尺度耦合，仅适用于同一平面测尺寸）。</summary>
    public bool Estimated { get; }

    /// <summary>X 方向等效焦距（像素）：<c>Focus / Sx</c>。</summary>
    [JsonIgnore]
    public double Fx => Focus / Sx;

    /// <summary>Y 方向等效焦距（像素）：<c>Focus / Sy</c>。</summary>
    [JsonIgnore]
    public double Fy => Focus / Sy;

    /// <summary>原始像素 → 无畸变像素；产生非有限数值时返回 false。</summary>
    public bool TryUndistort(Point2D pixel, out Point2D undistorted)
    {
        ArgumentNullException.ThrowIfNull(pixel);
        if (!TryUndistort(pixel.X, pixel.Y, out var uCol, out var uRow))
        {
            undistorted = null!;
            return false;
        }

        undistorted = new Point2D(uCol, uRow);
        return true;
    }

    /// <summary>标量版本（列 x、行 y）：不创建 <see cref="Point2D"/>，供热循环使用；语义与点版本一致。</summary>
    public bool TryUndistort(double col, double row, out double uCol, out double uRow)
        => IsOpenCv ? TryInvertPolynomial(col, row, out uCol, out uRow) : TryPolynomial(col, row, out uCol, out uRow);

    private bool TryPolynomial(double col, double row, out double uCol, out double uRow)
    {
        var xd = (col - Cx) * ScaleX;
        var yd = (row - Cy) * ScaleY;
        var r2 = (xd * xd) + (yd * yd);
        var r4 = r2 * r2;
        var r6 = r4 * r2;
        var radial = 1.0 + (K1 * r2) + (K2 * r4) + (K3 * r6);

        // 镜头模型决定切向项顺序及坐标单位。
        var xu = (xd * radial) + (TangentialX * (r2 + (2.0 * xd * xd))) + (2.0 * TangentialY * xd * yd);
        var yu = (yd * radial) + (2.0 * TangentialX * xd * yd) + (TangentialY * (r2 + (2.0 * yd * yd)));

        uCol = (xu / ScaleX) + Cx;
        uRow = (yu / ScaleY) + Cy;
        return double.IsFinite(uCol) && double.IsFinite(uRow);
    }

    public Point2D Undistort(Point2D pixel)
        => TryUndistort(pixel, out var undistorted)
            ? undistorted
            : throw new ArgumentOutOfRangeException(nameof(pixel), "去畸变计算产生非有限像素坐标。");

    /// <summary>
    /// 无畸变像素 → 原始像素。
    /// 多项式模型在有效视场外可能非单调折叠，若迭代发散、雅可比奇异或残差未收敛到 1e-6 像素以内则返回 false。
    /// </summary>
    public bool TryDistort(Point2D undistorted, out Point2D distorted)
    {
        ArgumentNullException.ThrowIfNull(undistorted);
        if (!TryDistort(undistorted.X, undistorted.Y, out var dCol, out var dRow))
        {
            distorted = null!;
            return false;
        }

        distorted = new Point2D(dCol, dRow);
        return true;
    }

    /// <summary>标量版本（无畸变列、行 → 原始列、行）：不创建 <see cref="Point2D"/>，供热循环使用；语义与点版本一致。</summary>
    public bool TryDistort(double uCol, double uRow, out double dCol, out double dRow)
        => IsOpenCv ? TryPolynomial(uCol, uRow, out dCol, out dRow) : TryInvertPolynomial(uCol, uRow, out dCol, out dRow);

    private bool TryInvertPolynomial(double uCol, double uRow, out double dCol, out double dRow)
    {
        dCol = dRow = double.NaN;
        var xuTarget = (uCol - Cx) * ScaleX;
        var yuTarget = (uRow - Cy) * ScaleY;
        var xd = xuTarget;
        var yd = yuTarget;

        for (var iteration = 0; iteration < MaxDistortIterations; iteration++)
        {
            var r2 = (xd * xd) + (yd * yd);
            var r4 = r2 * r2;
            var r6 = r4 * r2;
            var radial = 1.0 + (K1 * r2) + (K2 * r4) + (K3 * r6);
            var dRadial = K1 + (2.0 * K2 * r2) + (3.0 * K3 * r4);

            var fx = (xd * radial) + (TangentialX * (r2 + (2.0 * xd * xd))) + (2.0 * TangentialY * xd * yd) - xuTarget;
            var fy = (yd * radial) + (2.0 * TangentialX * xd * yd) + (TangentialY * (r2 + (2.0 * yd * yd))) - yuTarget;
            if (!double.IsFinite(fx) || !double.IsFinite(fy))
            {
                return false;
            }

            var errX = fx / ScaleX;
            var errY = fy / ScaleY;
            if ((errX * errX) + (errY * errY) <= DistortStopResidualPixels * DistortStopResidualPixels)
                break;

            var j11 = radial + (2.0 * xd * xd * dRadial) + (6.0 * TangentialX * xd) + (2.0 * TangentialY * yd);
            var j12 = (2.0 * xd * yd * dRadial) + (2.0 * TangentialX * yd) + (2.0 * TangentialY * xd);
            var j22 = radial + (2.0 * yd * yd * dRadial) + (2.0 * TangentialX * xd) + (6.0 * TangentialY * yd);
            var det = (j11 * j22) - (j12 * j12);
            if (!double.IsFinite(det) || Math.Abs(det) <= 1e-24)
            {
                return false;
            }

            var stepX = ((j22 * fx) - (j12 * fy)) / det;
            var stepY = ((-j12 * fx) + (j11 * fy)) / det;
            xd -= stepX;
            yd -= stepY;
            if (!double.IsFinite(xd) || !double.IsFinite(yd))
            {
                return false;
            }
        }

        // 循环结束后复核最终残差，避免在折叠区刚好用完步数却未收敛。
        var finalR2 = (xd * xd) + (yd * yd);
        var finalR4 = finalR2 * finalR2;
        var finalRad = 1.0 + (K1 * finalR2) + (K2 * finalR4) + (K3 * finalR4 * finalR2);
        var finalFx = (xd * finalRad) + (TangentialX * (finalR2 + (2.0 * xd * xd))) + (2.0 * TangentialY * xd * yd) - xuTarget;
        var finalFy = (yd * finalRad) + (2.0 * TangentialX * xd * yd) + (TangentialY * (finalR2 + (2.0 * yd * yd))) - yuTarget;
        var finalErrX = finalFx / ScaleX;
        var finalErrY = finalFy / ScaleY;
        if (!double.IsFinite(finalErrX) || !double.IsFinite(finalErrY)
            || (finalErrX * finalErrX) + (finalErrY * finalErrY) > DistortAcceptResidualPixels * DistortAcceptResidualPixels)
        {
            return false;
        }

        dCol = (xd / ScaleX) + Cx;
        dRow = (yd / ScaleY) + Cy;
        return double.IsFinite(dCol) && double.IsFinite(dRow);
    }

    /// <summary>相机坐标系三维点 (xc, yc, zc)（米）投影到原始畸变像素坐标；位于相机后方或逆畸变不收敛时返回 false。</summary>
    public bool TryProjectCameraPoint(double xc, double yc, double zc, out Point2D pixel)
    {
        if (!double.IsFinite(xc) || !double.IsFinite(yc) || !double.IsFinite(zc) || zc <= 1e-12)
        {
            pixel = null!;
            return false;
        }

        var uCol = (Fx * (xc / zc)) + Cx;
        var uRow = (Fy * (yc / zc)) + Cy;
        if (!double.IsFinite(uCol) || !double.IsFinite(uRow))
        {
            pixel = null!;
            return false;
        }

        return TryDistort(new Point2D(uCol, uRow), out pixel);
    }
}
