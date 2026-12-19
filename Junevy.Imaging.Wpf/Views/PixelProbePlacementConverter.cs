using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Junevy.Imaging.Wpf.Views;

/// <summary>
/// Ctrl 灰度值标签在图像区里一个方向上的位置（横向、纵向各用一个实例）。默认放在指针之后、隔开 <see cref="Gap"/>，
/// 不挡住正在读的像素；远端放不下就翻到指针之前，两边都放不下时贴住起点。标签因此总在图像区里，靠边的像素也读得到。
/// 输入依次为：指针坐标、标签尺寸、图像区尺寸（都是图像区坐标系的 DIP）。
/// </summary>
public sealed class PixelProbePlacementConverter : IMultiValueConverter
{
    /// <summary>标签与指针之间的间距（DIP）。</summary>
    public double Gap { get; set; }

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        // 绑定刚建立、数据上下文还没就绪时拿到的不是数值：不给位置，交回属性默认值。
        if (values is not [double pointer, double label, double available]) return DependencyProperty.UnsetValue;

        var after = pointer + Gap;
        return after + label <= available ? after : Math.Max(0, pointer - Gap - label);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
