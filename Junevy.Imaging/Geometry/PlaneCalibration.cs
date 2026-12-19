using System.Text.Json.Serialization;

namespace Junevy.Imaging.Geometry;

/// <summary>测量标定来源种类；持久化枚举值不得改动。</summary>
public enum CalibrationKind
{
    /// <summary>相机标定板平面（内参 + 标定板参考面位姿，单位 mm）。</summary>
    CameraPlane = 0,

    /// <summary>N 点标定平面（像素/无畸变像素 → 世界平面单应性）。</summary>
    NPoint = 1,
}

/// <summary>
/// 测量标定值（不可变引用类型）：自带拟合时用过的可选镜头模型（<see cref="Lens"/>）与平面单应性（<see cref="PixelToWorldMatrix"/>）。
/// <para>
/// 下游几何节点与坐标转换只接这一个值，内部自动按"原始像素 → 镜头去畸变（若有）→ 单应性 H → 世界坐标"换算，
/// 杜绝拿原始像素配已去畸变单应性的错配。不持有原生资源，worker 线程直接调用。
/// </para>
/// </summary>
public sealed record PlaneCalibration
{
    public PlaneCalibration(
        CameraModel? lens,
        Homography2D pixelToWorldMatrix,
        string unit,
        CalibrationKind kind)
    {
        ArgumentNullException.ThrowIfNull(pixelToWorldMatrix);
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "未知的标定来源种类。");
        if (!pixelToWorldMatrix.TryInvert(out var inverse))
            throw new ArgumentException("测量标定的平面单应性矩阵不可逆。", nameof(pixelToWorldMatrix));

        // 为逆向矩阵挑选视场内一点统一齐次分母符号，避免整体取反后在正常视野内 w <= 0 被拒。
        var referencePixel = lens is not null ? new Point2D(lens.Cx, lens.Cy) : new Point2D(0.0, 0.0);
        if (pixelToWorldMatrix.TryTransformPoint(referencePixel, out var referenceWorld)
            || pixelToWorldMatrix.TryTransformPoint(new Point2D(1.0, 1.0), out referenceWorld))
        {
            inverse = inverse.NormalizeSignAt(referenceWorld);
        }

        Lens = lens;
        PixelToWorldMatrix = pixelToWorldMatrix;
        WorldToPixelMatrix = inverse;
        Unit = string.IsNullOrWhiteSpace(unit) ? "mm" : unit.Trim();
        Kind = kind;
    }

    public CameraModel? Lens { get; }

    public Homography2D PixelToWorldMatrix { get; }

    /// <summary>世界平面 → 无畸变像素（或原始像素）单应性矩阵，构造时预求逆缓存。</summary>
    [JsonIgnore]
    public Homography2D WorldToPixelMatrix { get; }

    /// <summary>世界坐标单位（如 "mm"），仅用于显示与图形标注，不参与数值换算。</summary>
    public string Unit { get; }

    public CalibrationKind Kind { get; }

    /// <summary>原始像素 → 世界平面；去畸变失败或像素落在消隐线外时返回 false，不产生 NaN。</summary>
    public bool TryPixelToWorld(Point2D pixel, out Point2D world)
    {
        ArgumentNullException.ThrowIfNull(pixel);
        var undistorted = pixel;
        if (Lens is not null && !Lens.TryUndistort(pixel, out undistorted))
        {
            world = null!;
            return false;
        }

        return PixelToWorldMatrix.TryTransformPoint(undistorted, out world);
    }

    /// <summary>世界平面 → 原始像素；落在消隐线外或逆畸变不收敛时返回 false，不产生 NaN。</summary>
    public bool TryWorldToPixel(Point2D world, out Point2D pixel)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (!WorldToPixelMatrix.TryTransformPoint(world, out var undistorted))
        {
            pixel = null!;
            return false;
        }

        if (Lens is not null)
            return Lens.TryDistort(undistorted, out pixel);

        pixel = undistorted;
        return true;
    }

    /// <summary>标量版本（世界 X、Y → 原始列、行）：不创建 <see cref="Point2D"/>，供逐像素生成映射图使用；语义与点版本一致。</summary>
    public bool TryWorldToPixel(double worldX, double worldY, out double col, out double row)
    {
        if (!WorldToPixelMatrix.TryTransformPoint(worldX, worldY, out col, out row))
            return false;
        return Lens is null || Lens.TryDistort(col, row, out col, out row);
    }

    /// <summary>在参考像素点处世界坐标相对图像坐标是否发生手性翻转（例如机械坐标 Y 向上）。</summary>
    public bool IsOrientationReversed(Point2D pixelReference)
    {
        ArgumentNullException.ThrowIfNull(pixelReference);
        var undistorted = pixelReference;
        if (Lens is not null && !Lens.TryUndistort(pixelReference, out undistorted))
            undistorted = new Point2D(Lens.Cx, Lens.Cy);
        return PixelToWorldMatrix.IsOrientationReversed(undistorted);
    }
}
