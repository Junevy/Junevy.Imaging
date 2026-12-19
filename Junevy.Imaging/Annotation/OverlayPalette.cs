namespace Junevy.Imaging.Annotation;

/// <summary>
/// 图像叠加的数据色：处理域与结果区域的颜色属于数据色（不随深浅主题翻转，界面风格规范），
/// 图像窗口显示与保存效果图都从这里取，保证屏幕上看到的与烧进像素的一致。
/// </summary>
public static class OverlayPalette
{
    public static AnnotationColor RoiKeep { get; } = new(0x22, 0xC5, 0x5E);
    public static AnnotationColor RoiReject { get; } = new(0xEF, 0x44, 0x44);

    /// <summary>处理域边界。</summary>
    public static AnnotationColor Domain { get; } = new(255, 0, 0);

    /// <summary>
    /// 结果区域对象的分色，按 <see cref="Region.RegionObjectColoring.Assign"/> 给出的序号取。
    /// 选在灰度图上都醒目、彼此色相分得开的高饱和色；不含红色（留给处理域）。
    /// 第一个（绿）是单对象区域与超过逐对象上限时整块区域的颜色。
    /// </summary>
    public static IReadOnlyList<AnnotationColor> RegionObjects { get; } =
    [
        new(0, 255, 0),
        new(255, 255, 0),
        new(0, 255, 255),
        new(255, 0, 255),
        new(255, 128, 0),
        new(0, 128, 255),
        new(170, 85, 255),
        new(255, 128, 192),
    ];
}
