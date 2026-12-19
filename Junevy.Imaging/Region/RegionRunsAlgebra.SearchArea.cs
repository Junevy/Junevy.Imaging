using Junevy.Imaging.ROI;

namespace Junevy.Imaging.Region;

/// <summary>在图像边界内光栅化 ROI。包括越界的大圆或矩形时，临时行程数仍受图像高度限制。</summary>
public static partial class RegionRunsAlgebra
{
    public static ImageRuns? SearchArea(int width, int height, ImageRuns? domain, RoiSet rois, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(rois);
        if (rois.IsUnrestricted)
            return domain is null ? null : ClipToImage(domain, width, height);

        var adopt = new List<ImageRuns>();
        var reject = new List<ImageRuns>();
        foreach (var roi in rois)
        {
            if (!roi.Enabled) continue;
            var set = roi.Purpose == RoiPurpose.Adopt ? adopt : reject;
            set.Add(Rasterize(roi.Geometry, width, height, token));
        }

        var search = adopt.Count == 0
            ? ImageRuns.Rectangle(0, 0, height - 1, width - 1)
            : Union(adopt.ToArray());
        if (domain is not null) search = Intersect(search, domain);
        return reject.Count == 0 ? search : Difference(search, Union(reject.ToArray()));
    }

    internal static ImageRuns Rasterize(RoiGeometry shape, int width, int height, CancellationToken token)
    {
        // 扩展几何自己提供游程，内置三种形状仍走原有解析路径。
        if (shape is IRoiRasterizer rasterizer)
        {
            var runs = rasterizer.Rasterize(width, height, token);
            // 外部实现也必须遵守搜索区域边界。内置多边形扫描线已经裁剪，免去二次遍历。
            return shape.GetType() == typeof(PolygonGeometry) ? runs : ClipToImage(runs, width, height);
        }
        if (shape is RectangleGeometry rect)
        {
            var topRow = (int)Math.Clamp(Math.Ceiling(rect.Top), 0, height);
            var leftColumn = (int)Math.Clamp(Math.Ceiling(rect.Left), 0, width);
            var bottomRow = (int)Math.Clamp(Math.Floor(rect.Bottom), -1, height - 1);
            var rightColumn = (int)Math.Clamp(Math.Floor(rect.Right), -1, width - 1);
            return bottomRow < topRow || rightColumn < leftColumn
                ? ImageRuns.Empty : ImageRuns.Rectangle(topRow, leftColumn, bottomRow, rightColumn);
        }

        var rotated = shape as RotatedRectangleGeometry;
        double cos = Math.Cos(rotated?.AngleRadians ?? 0), sin = Math.Sin(rotated?.AngleRadians ?? 0);
        var (centerY, extent) = shape switch
        {
            CircleGeometry disk => (disk.CenterY, disk.Radius),
            RotatedRectangleGeometry box => (box.CenterY, Math.Abs(sin) * box.HalfWidth + Math.Abs(cos) * box.HalfHeight),
            _ => throw new NotSupportedException($"不支持的搜索 ROI：{shape.GetType().Name}")
        };
        // 多留一行给边界容差，最终端点仍由原几何约束决定。
        int top = (int)Math.Clamp(Math.Floor(centerY - extent) - 1, 0, height);
        int bottom = (int)Math.Clamp(Math.Ceiling(centerY + extent) + 1, -1, height - 1);
        if (bottom < top) return ImageRuns.Empty;
        var builder = new RunsBuilder(bottom - top + 1);
        try
        {
            for (int y = top; y <= bottom; y++)
            {
                token.ThrowIfCancellationRequested();
                double left, right;
                if (shape is CircleGeometry circle)
                {
                    double dy = Math.Abs(y - circle.CenterY);
                    if (dy > circle.Radius) continue;
                    double ratio = dy / circle.Radius;
                    double dx = circle.Radius * Math.Sqrt((1 - ratio) * (1 + ratio));
                    left = circle.CenterX - dx;
                    right = circle.CenterX + dx;
                }
                else if (rotated is not null)
                {
                    // HALCON phi 的正方向朝图像上方。固定 y 后两个局部轴的约束都成为 x 的区间。
                    double dy = y - rotated.CenterY;
                    left = -rotated.CenterX;
                    right = width - 1 - rotated.CenterX;
                    IntersectBand(cos, -sin * dy, rotated.HalfWidth, ref left, ref right);
                    IntersectBand(sin, cos * dy, rotated.HalfHeight, ref left, ref right);
                    left += rotated.CenterX;
                    right += rotated.CenterX;
                }
                else throw new NotSupportedException($"不支持的搜索 ROI：{shape.GetType().Name}");

                int first = (int)Math.Clamp(Math.Ceiling(left - 1e-9), 0, width);
                int last = (int)Math.Clamp(Math.Floor(right + 1e-9), -1, width - 1);
                if (first > last) continue;
                builder.Add(y, first, last);
            }
            return builder.Build();
        }
        catch { builder.Release(); throw; }
    }

    private static void IntersectBand(double coefficient, double offset, double limit, ref double left, ref double right)
    {
        if (Math.Abs(coefficient) < 1e-14)
        {
            if (Math.Abs(offset) > limit + 1e-9) left = double.PositiveInfinity;
            return;
        }
        double a = (-limit - offset) / coefficient;
        double b = (limit - offset) / coefficient;
        left = Math.Max(left, Math.Min(a, b));
        right = Math.Min(right, Math.Max(a, b));
    }
}
