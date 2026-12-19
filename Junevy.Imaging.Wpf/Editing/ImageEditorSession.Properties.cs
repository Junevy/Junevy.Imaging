using Junevy.Imaging.Editing;
using Junevy.Imaging.ROI;
using RectangleGeometry = Junevy.Imaging.ROI.RectangleGeometry;
namespace Junevy.Imaging.Wpf.Editing;
/// <summary>对象属性编辑部分：以替换不可变对象的方式校验和提交，不原地修改几何。</summary>
public sealed partial class ImageEditorSession
{
    private string errorMessage = string.Empty;
    public string ErrorMessage { get => errorMessage; private set => SetProperty(ref errorMessage, value); }
    public string SelectedObjectName
    {
        get => SelectedObject?.Name ?? string.Empty;
        set { if (SelectedObject is { } item) ReplaceObject(item with { Name = value }); }
    }
    public bool SelectedObjectEnabled
    {
        get => SelectedObject?.Enabled ?? false;
        set { if (SelectedObject is { } item) ReplaceObject(item with { Enabled = value }); }
    }
    public string SelectedGeometryKind => SelectedFields?.Kind ?? string.Empty;
    public string GeometryALabel => Label(0);
    public string GeometryBLabel => Label(1);
    public string GeometryCLabel => Label(2);
    public string GeometryDLabel => Label(3);
    public string GeometryELabel => Label(4);
    public double GeometryA
    {
        get => GetGeometryValue(0);
        set => UpdateSelectedGeometry(0, value);
    }
    public double GeometryB
    {
        get => GetGeometryValue(1);
        set => UpdateSelectedGeometry(1, value);
    }
    public double GeometryC
    {
        get => GetGeometryValue(2);
        set => UpdateSelectedGeometry(2, value);
    }
    public double GeometryD
    {
        get => GetGeometryValue(3);
        set => UpdateSelectedGeometry(3, value);
    }
    public double GeometryE
    {
        get => GetGeometryValue(4);
        set => UpdateSelectedGeometry(4, value);
    }

    private GeometryFields? SelectedFields => GeometryFields.Of(SelectedObject?.Geometry);

    // 该几何没有的字段显示占位字母 A..E。
    private string Label(int index)
        => SelectedFields is { } fields && index < fields.Labels.Length
            ? fields.Labels[index]
            : ((char)('A' + index)).ToString();

    // 没有选中对象、或该几何没有这个字段时显示 0。
    private double GetGeometryValue(int index)
    {
        if (SelectedObject is not { } item || GeometryFields.Of(item.Geometry) is not { } fields) return 0;
        var values = fields.Read(item.Geometry);
        return index < values.Length ? values[index] : 0;
    }

    private void UpdateSelectedGeometry(int index, double value)
    {
        if (SelectedObject is not { } item || GeometryFields.Of(item.Geometry) is not { } fields || !double.IsFinite(value)) return;

        var values = fields.Read(item.Geometry);
        if (index >= values.Length)
        {
            // 该几何没有这个字段：把输入框刷新回当前值，不留下用户输入的数字。
            RaiseSelectedProperties();
            return;
        }

        values[index] = value;
        try
        {
            ReplaceObject(item with { Geometry = fields.Create(values) });
            ErrorMessage = string.Empty;
        }
        catch (ArgumentException exception)
        {
            ErrorMessage = $"ROI 参数无效：{exception.Message}";
            RaiseSelectedProperties();
        }
    }

    private void RaiseSelectedProperties()
    {
        RaisePropertyChanged(nameof(SelectedObjectName));
        RaisePropertyChanged(nameof(SelectedObjectEnabled));
        RaisePropertyChanged(nameof(SelectedGeometryKind));
        RaisePropertyChanged(nameof(GeometryALabel));
        RaisePropertyChanged(nameof(GeometryBLabel));
        RaisePropertyChanged(nameof(GeometryCLabel));
        RaisePropertyChanged(nameof(GeometryDLabel));
        RaisePropertyChanged(nameof(GeometryELabel));
        RaisePropertyChanged(nameof(GeometryA));
        RaisePropertyChanged(nameof(GeometryB));
        RaisePropertyChanged(nameof(GeometryC));
        RaisePropertyChanged(nameof(GeometryD));
        RaisePropertyChanged(nameof(GeometryE));
    }

    /// <summary>
    /// 标准几何在属性面板上的字段：类型名、字段标签、读出与按字段重建只在这张表里决定。
    /// 自定义几何没有表项，面板不显示其字段。
    /// </summary>
    private sealed record GeometryFields(
        string Kind,
        string[] Labels,
        Func<EditorGeometry, double[]> Read,
        Func<double[], EditorGeometry> Create)
    {
        private static readonly GeometryFields Rectangle = new("轴对齐矩形", ["Left", "Top", "Right", "Bottom"],
            g => { var r = (RectangleGeometry)g; return [r.Left, r.Top, r.Right, r.Bottom]; },
            v => new RectangleGeometry(v[0], v[1], v[2], v[3]));

        private static readonly GeometryFields Rotated = new("旋转矩形", ["CenterX", "CenterY", "Angle(rad)", "HalfWidth", "HalfHeight"],
            g => { var r = (RotatedRectangleGeometry)g; return [r.CenterX, r.CenterY, r.AngleRadians, r.HalfWidth, r.HalfHeight]; },
            v => new RotatedRectangleGeometry(v[0], v[1], v[2], v[3], v[4]));

        private static readonly GeometryFields Circle = new("圆形", ["CenterX", "CenterY", "Radius"],
            g => { var c = (CircleGeometry)g; return [c.CenterX, c.CenterY, c.Radius]; },
            v => new CircleGeometry(v[0], v[1], v[2]));

        public static GeometryFields? Of(EditorGeometry? geometry) => geometry switch
        {
            RectangleGeometry => Rectangle,
            RotatedRectangleGeometry => Rotated,
            CircleGeometry => Circle,
            _ => null
        };
    }
}
