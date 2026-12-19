using System.Windows;
using System.Windows.Media;

namespace Junevy.Imaging.Wpf.Rendering;

/// <summary>
/// 图像与控件坐标的唯一换算，图像窗口的光栅层、矢量层、交互编辑层与像素拾取都经由它，各层不再各自实现映射。
/// <para>图像坐标有两种约定，相差半个像素：</para>
/// <list type="bullet">
/// <item>边缘坐标（像素 c 占 [c, c+1)）：视野 <c>ImagePart</c>、光栅底图、文字层与像素拾取使用。</item>
/// <item>像素中心坐标（像素 c 的中心在 c，与 HALCON 及几何值约定一致）：轮廓、ROI、测量形状与交互编辑使用。</item>
/// </list>
/// 像素中心坐标 = 边缘坐标 − 0.5。只要换算都走这里，界面显示、交互编辑和导出效果图（按像素中心烧入）就保持一致。
/// </summary>
internal readonly record struct SceneViewMapping(Rect Part, double ScaleX, double ScaleY)
{
    /// <summary>按视野与控件尺寸建立换算；视野或尺寸无效时返回 false。</summary>
    public static bool TryCreate(Rect part, double viewWidth, double viewHeight, out SceneViewMapping mapping)
    {
        if (part.IsEmpty || part.Width <= 0 || part.Height <= 0 || viewWidth <= 0 || viewHeight <= 0)
        {
            mapping = default;
            return false;
        }

        mapping = new SceneViewMapping(part, viewWidth / part.Width, viewHeight / part.Height);
        return true;
    }

    /// <summary>边缘坐标 → 控件坐标的矩阵。</summary>
    public Matrix EdgeToView => CreateMatrix(-Part.X, -Part.Y);

    /// <summary>像素中心坐标 → 控件坐标的矩阵。</summary>
    public Matrix PixelCenterToView => CreateMatrix(0.5 - Part.X, 0.5 - Part.Y);

    public Point EdgeToViewPoint(double x, double y) => new((x - Part.X) * ScaleX, (y - Part.Y) * ScaleY);

    public Point ViewToEdge(Point view) => new(Part.X + view.X / ScaleX, Part.Y + view.Y / ScaleY);

    public Point ViewToPixelCenter(Point view)
    {
        var edge = ViewToEdge(view);
        return new Point(edge.X - 0.5, edge.Y - 0.5);
    }

    private Matrix CreateMatrix(double offsetX, double offsetY)
    {
        var matrix = Matrix.Identity;
        matrix.Translate(offsetX, offsetY);
        matrix.Scale(ScaleX, ScaleY);
        return matrix;
    }
}
