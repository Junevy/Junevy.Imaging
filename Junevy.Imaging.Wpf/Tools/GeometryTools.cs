using Junevy.Imaging.Editing;
using Junevy.Imaging.ROI;
using Junevy.Imaging.Wpf.Rendering;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Junevy.Imaging.Wpf.Tools;

/// <summary>
/// 保留几何图形与编辑手柄的显示适配器。多边形、关键点可定义自己的手柄 ID，
/// 通过注册扩展通用控件，无需向控件引入具体算子或深度学习框架。
/// </summary>
public interface IEditorGeometryAdapter
{
    FrameworkElement CreateVisual(Action<string, MouseButtonEventArgs> beginDrag);
    void UpdateVisual(FrameworkElement visual, EditorObject item, bool selected, bool canEdit, double scale);
    EditorGeometry Drag(EditorGeometry original, string handle, ImagePoint start, ImagePoint current);
}

/// <summary>
/// 按几何类型查找显示与拖动适配器；默认支持矩形、旋转矩形、圆、多边形及测量形状。
/// </summary>
public sealed class GeometryToolRegistry
{
    private readonly Dictionary<Type, IEditorGeometryAdapter> adapters = [];
    public GeometryToolRegistry()
    {
        var basic = new BasicAdapter();
        Register<Junevy.Imaging.ROI.RectangleGeometry>(basic);
        Register<RotatedRectangleGeometry>(basic);
        Register<CircleGeometry>(basic);

        Register<PolygonGeometry>(new PolygonGeometryAdapter());

        var measure = new MeasureShapeGeometryAdapter();
        Register<MeasureCircleGeometry>(measure);
        Register<MeasureArcGeometry>(measure);
        Register<MeasureSegmentGeometry>(measure);
    }
    public void Register<T>(IEditorGeometryAdapter adapter) where T : EditorGeometry
        => adapters[typeof(T)] = adapter ?? throw new ArgumentNullException(nameof(adapter));
    public IEditorGeometryAdapter Get(EditorGeometry geometry)
        => adapters.TryGetValue(geometry.GetType(), out var adapter) ? adapter
            : geometry is PolygonGeometry ? adapters[typeof(PolygonGeometry)]
            : throw new NotSupportedException($"未注册几何工具：{geometry.GetType().Name}");

    /// <summary>基本 ROI 的显示与几何拖动适配，不依赖具体训练算子。</summary>
    private sealed class BasicAdapter : IEditorGeometryAdapter
    {
        /// <summary>保存可复用的轮廓与手柄，不在每帧重建 Visual。</summary>
        private sealed class Visual : Canvas
        {
            public BasicGeometryPresenter Presenter { get; }
            public Visual(Action<string, MouseButtonEventArgs> beginDrag)
                => Presenter = new(this, (_, handle, args) => beginDrag(handle.ToString(), args));
        }
        public FrameworkElement CreateVisual(Action<string, MouseButtonEventArgs> beginDrag) => new Visual(beginDrag);
        public void UpdateVisual(FrameworkElement visual, EditorObject item, bool selected, bool canEdit, double scale)
            => ((Visual)visual).Presenter.Update(item, selected, canEdit, scale);
        public EditorGeometry Drag(EditorGeometry original, string handle, ImagePoint start, ImagePoint current)
            => RoiDragGeometry.Apply((RoiGeometry)original, Enum.Parse<RoiDragHandle>(handle), start.X, start.Y, current.X, current.Y);
    }
}
