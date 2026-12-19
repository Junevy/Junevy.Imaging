namespace Junevy.Imaging.Region;

/// <summary>
/// 区域元组中单个区域对象的标量摘要（X=column、Y=row）。空对象没有中心，记为 NaN。
/// 只含已物化的数值，不引用像素或 native 区域，可安全交给界面快照。
/// </summary>
public readonly record struct RegionObjectSummary(double Area, double CenterX, double CenterY);
