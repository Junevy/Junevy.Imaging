using System.Text.Json.Serialization;

namespace Junevy.Imaging.Geometry;

/// <summary>
/// 不可变的二维单应性变换（3×3 行优先齐次矩阵）：
/// <c>w = H20*x + H21*y + H22</c>，<c>x' = (H00*x + H01*y + H02) / w</c>，<c>y' = (H10*x + H11*y + H12) / w</c>。
/// 仿射变换是其最后一行固定为 <c>(0, 0, 1)</c> 的特例；不持有原生资源。
/// </summary>
public sealed record Homography2D
{
    private const double SingularTolerance = 1e-12;
    private const double VanishingLineTolerance = 1e-12;

    public Homography2D(
        double h00,
        double h01,
        double h02,
        double h10,
        double h11,
        double h12,
        double h20,
        double h21,
        double h22)
    {
        H00 = GeometryValidation.Finite(h00, nameof(h00));
        H01 = GeometryValidation.Finite(h01, nameof(h01));
        H02 = GeometryValidation.Finite(h02, nameof(h02));
        H10 = GeometryValidation.Finite(h10, nameof(h10));
        H11 = GeometryValidation.Finite(h11, nameof(h11));
        H12 = GeometryValidation.Finite(h12, nameof(h12));
        H20 = GeometryValidation.Finite(h20, nameof(h20));
        H21 = GeometryValidation.Finite(h21, nameof(h21));
        H22 = GeometryValidation.Finite(h22, nameof(h22));
    }

    public static Homography2D Identity { get; } = new(1.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0);

    public double H00 { get; }

    public double H01 { get; }

    public double H02 { get; }

    public double H10 { get; }

    public double H11 { get; }

    public double H12 { get; }

    public double H20 { get; }

    public double H21 { get; }

    public double H22 { get; }

    /// <summary>3×3 矩阵行列式（派生量，不序列化：测量标定作为全局变量值随方案保存时只写九个分量）。</summary>
    [JsonIgnore]
    public double Determinant
        => (H00 * ((H11 * H22) - (H12 * H21)))
           - (H01 * ((H10 * H22) - (H12 * H20)))
           + (H02 * ((H10 * H21) - (H11 * H20)));

    /// <summary>由二维仿射构造等价单应性（最后一行 0, 0, 1）。</summary>
    public static Homography2D FromAffine(AffineTransform2D affine)
        => new(affine.Sx, affine.Shy, affine.Tx, affine.Shx, affine.Sy, affine.Ty, 0.0, 0.0, 1.0);

    /// <summary>
    /// 沿标定板坐标系 Z 轴平移 3×4 刚体变换矩阵（等价于 HALCON <c>set_origin_pose(pose, 0, 0, dzMeters)</c>）：
    /// <paramref name="homMat3d12"/> 为行优先 12 元素 <c>[r00,r01,r02,tx, r10,r11,r12,ty, r20,r21,r22,tz]</c>。
    /// 标定板 +Z 指向板内（背离相机），向相机方向偏移传负 <paramref name="dzMeters"/>。
    /// </summary>
    public static double[] OffsetHomMat3dAlongPlateZ(ReadOnlySpan<double> homMat3d12, double dzMeters)
    {
        if (homMat3d12.Length != 12)
            throw new ArgumentException("3D 位姿矩阵必须包含 12 个元素。", nameof(homMat3d12));
        GeometryValidation.Finite(dzMeters, nameof(dzMeters));

        var shifted = homMat3d12.ToArray();
        shifted[3] += dzMeters * shifted[2];
        shifted[7] += dzMeters * shifted[6];
        shifted[11] += dzMeters * shifted[10];
        return shifted;
    }

    /// <summary>
    /// 由相机模型与测量平面位姿矩阵（世界米 → 相机米，12 元素行优先）构造"无畸变像素 → 世界平面"单应性。
    /// 先求世界→无畸变像素 <c>M = K·[r1 r2 t]</c>，再求逆并按 <paramref name="worldScale"/>（默认 1000 转为毫米）缩放。
    /// </summary>
    public static Homography2D FromCameraPose(
        CameraModel camera,
        ReadOnlySpan<double> homMat3d12,
        double worldScale = 1000.0)
    {
        ArgumentNullException.ThrowIfNull(camera);
        if (homMat3d12.Length != 12)
            throw new ArgumentException("3D 位姿矩阵必须包含 12 个元素。", nameof(homMat3d12));
        GeometryValidation.Positive(worldScale, nameof(worldScale));

        var r00 = homMat3d12[0];
        var r01 = homMat3d12[1];
        var tx = homMat3d12[3];
        var r10 = homMat3d12[4];
        var r11 = homMat3d12[5];
        var ty = homMat3d12[7];
        var r20 = homMat3d12[8];
        var r21 = homMat3d12[9];
        var tz = homMat3d12[11];

        var fx = camera.Fx;
        var fy = camera.Fy;
        var cx = camera.Cx;
        var cy = camera.Cy;

        var worldToUndistorted = new Homography2D(
            (fx * r00) + (cx * r20), (fx * r01) + (cx * r21), (fx * tx) + (cx * tz),
            (fy * r10) + (cy * r20), (fy * r11) + (cy * r21), (fy * ty) + (cy * tz),
            r20, r21, tz);
        if (!worldToUndistorted.TryInvert(out var raw))
            throw new ArgumentException("相机与测量平面共面（位姿奇异），无法构造测量单应性。");

        var scaled = new Homography2D(
            raw.H00 * worldScale, raw.H01 * worldScale, raw.H02 * worldScale,
            raw.H10 * worldScale, raw.H11 * worldScale, raw.H12 * worldScale,
            raw.H20, raw.H21, raw.H22);
        return scaled.NormalizeSignAt(new Point2D(cx, cy));
    }

    /// <summary>
    /// 统一齐次矩阵整体符号：保证参考点处齐次分母 <c>w &gt; 0</c>，使正向变换可通过 <c>w &lt;= 0</c> 拒绝越过相机平面/消隐线的点。
    /// </summary>
    public Homography2D NormalizeSignAt(Point2D referencePoint)
    {
        ArgumentNullException.ThrowIfNull(referencePoint);
        var w = (H20 * referencePoint.X) + (H21 * referencePoint.Y) + H22;
        if (!double.IsFinite(w) || Math.Abs(w) <= 1e-18)
            return this;
        return w > 0.0
            ? this
            : new Homography2D(-H00, -H01, -H02, -H10, -H11, -H12, -H20, -H21, -H22);
    }

    /// <summary>二维投影变换求逆；矩阵奇异或相对病态时返回 false。</summary>
    public bool TryInvert(out Homography2D inverse)
    {
        var c00 = (H11 * H22) - (H12 * H21);
        var c01 = (H02 * H21) - (H01 * H22);
        var c02 = (H01 * H12) - (H02 * H11);
        var c10 = (H12 * H20) - (H10 * H22);
        var c11 = (H00 * H22) - (H02 * H20);
        var c12 = (H02 * H10) - (H00 * H12);
        var c20 = (H10 * H21) - (H11 * H20);
        var c21 = (H01 * H20) - (H00 * H21);
        var c22 = (H00 * H11) - (H01 * H10);

        var det = (H00 * c00) + (H01 * c10) + (H02 * c20);
        var row0Sq = (H00 * H00) + (H01 * H01) + (H02 * H02);
        var row1Sq = (H10 * H10) + (H11 * H11) + (H12 * H12);
        var row2Sq = (H20 * H20) + (H21 * H21) + (H22 * H22);
        var bound = Math.Sqrt(row0Sq * row1Sq * row2Sq);
        if (!double.IsFinite(det) || !double.IsFinite(bound) || Math.Abs(det) <= SingularTolerance * bound)
        {
            inverse = null!;
            return false;
        }

        var cand = new Homography2D(
            c00 / det, c01 / det, c02 / det,
            c10 / det, c11 / det, c12 / det,
            c20 / det, c21 / det, c22 / det);
        inverse = cand;
        return true;
    }

    /// <summary>
    /// 单应性映射；落在或越过消隐线（<c>w &lt;= eps</c>）或产生非有限坐标时返回 false。
    /// </summary>
    public bool TryTransformPoint(Point2D point, out Point2D transformed)
    {
        ArgumentNullException.ThrowIfNull(point);
        if (!TryTransformPoint(point.X, point.Y, out var x, out var y))
        {
            transformed = null!;
            return false;
        }

        transformed = new Point2D(x, y);
        return true;
    }

    /// <summary>
    /// 标量版本：不创建 <see cref="Point2D"/>，供逐像素生成映射图等热循环使用；语义与点版本一致。
    /// </summary>
    public bool TryTransformPoint(double px, double py, out double x, out double y)
    {
        var w = (H20 * px) + (H21 * py) + H22;
        var scale = Math.Abs(H20 * px) + Math.Abs(H21 * py) + Math.Abs(H22) + 1.0;
        if (!double.IsFinite(w) || w <= VanishingLineTolerance * scale)
        {
            x = y = double.NaN;
            return false;
        }

        x = ((H00 * px) + (H01 * py) + H02) / w;
        y = ((H10 * px) + (H11 * py) + H12) / w;
        return double.IsFinite(x) && double.IsFinite(y);
    }

    /// <summary>
    /// 在参考点处映射是否翻转手性（图像 Y 向下映射到机械坐标 Y 向上时为 true）。
    /// 投影矩阵局部雅可比行列式符号为 <c>sign(det(H) / w³)</c>。
    /// </summary>
    public bool IsOrientationReversed(Point2D point)
    {
        ArgumentNullException.ThrowIfNull(point);
        var w = (H20 * point.X) + (H21 * point.Y) + H22;
        var det = Determinant;
        return w >= 0.0 ? det < 0.0 : det > 0.0;
    }
}
