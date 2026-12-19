using Junevy.Imaging.Frame;

namespace Junevy.Imaging.Geometry;

/// <summary>
/// 一次卡尺排布的预览轮廓：卡尺矩形与首卡尺测量方向箭头分开交出。
/// 分开是为了让绘制方各用各的线宽——箭头要比卡尺粗才显眼，而同一个 <see cref="ImageContourSet"/> 只能用一种线宽画；
/// 不靠"最后两条轮廓是箭头"这类隐含位置约定拆分。
/// </summary>
/// <param name="Calipers">卡尺矩形，一个卡尺一条闭合折线，点序与 HALCON 计量模型一致。</param>
/// <param name="DirectionArrow">首卡尺的测量方向箭头（主干 + 箭头双翼两条折线）。</param>
public sealed record CaliperPreview(ImageContourSet Calipers, ImageContourSet DirectionArrow)
{
    /// <summary>卡尺矩形的线宽（屏幕像素）：卡尺数量多，细线才不糊成一片。</summary>
    public const int CaliperLineWidth = 1;

    /// <summary>方向箭头的线宽（屏幕像素）：明显粗于卡尺，极性按它判定，必须一眼看清。</summary>
    public const int DirectionArrowLineWidth = 3;

    /// <summary>参数越界或形状放不下卡尺时的空预览。</summary>
    public static CaliperPreview Empty { get; } = new(ImageContourSet.Empty, ImageContourSet.Empty);

    /// <summary>没有任何可画的轮廓。</summary>
    public bool IsEmpty => Calipers.Contours.Count == 0 && DirectionArrow.Contours.Count == 0;
}
