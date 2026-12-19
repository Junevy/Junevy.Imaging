using Junevy.Imaging.Frame;

namespace Junevy.Imaging.Wpf.Views;

/// <summary>像素探针采样到的单个原图像素值，供调用方自定义显示格式。</summary>
public readonly record struct PixelProbeSample(
    int Column,
    int Row,
    ImagePixelFormat Format,
    int GrayOrRed,
    int Green,
    int Blue)
{
    public bool IsColor => Format is ImagePixelFormat.Rgb24 or ImagePixelFormat.Bgr24;

    /// <summary>默认探针文本格式（不依赖任何宿主本地化资源）。</summary>
    public static string FormatDefault(PixelProbeSample sample) => sample.IsColor
        ? $"X: {sample.Column}  Y: {sample.Row}  RGB: ({sample.GrayOrRed}, {sample.Green}, {sample.Blue})"
        : $"X: {sample.Column}  Y: {sample.Row}  Gray: {sample.GrayOrRed}";
}
