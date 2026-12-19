using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Junevy.Imaging.Editing;
using Junevy.Imaging.ROI;
using Junevy.Imaging.Wpf.Rendering;

namespace Junevy.Imaging.Wpf.Tools;

/// <summary>手柄名为从零开始的顶点序号。拖动时复用轮廓、手柄和画刷。</summary>
public class PolygonGeometryAdapter : IEditorGeometryAdapter
{
    private sealed class Layer : Canvas
    {
        public readonly Polygon Outline = new() { FillRule = FillRule.EvenOdd, StrokeLineJoin = PenLineJoin.Round, Points = new() };
        public readonly TranslateTransform Offset = new();
        public IReadOnlyList<(double X, double Y)>? Source;
        public int Changed = -1;
        public double HandleScale;
        public readonly EditorShapeStyle Paint = new();
        private readonly Action<string, MouseButtonEventArgs> press;

        public Layer(Action<string, MouseButtonEventArgs> press)
        {
            this.press = press;
            RenderTransform = Offset;
            Outline.MouseLeftButtonDown += (_, args) => press("Move", args);
            Children.Add(Outline);
        }

        public void AddHandle(int index)
        {
            var handle = new Rectangle { Fill = DefaultBrushes.HandleFill, Stroke = DefaultBrushes.HandleStroke,
                Cursor = Cursors.Cross };
            handle.MouseLeftButtonDown += (_, args) => press(index.ToString(), args);
            Children.Add(handle);
        }
    }

    public FrameworkElement CreateVisual(Action<string, MouseButtonEventArgs> beginDrag) => new Layer(beginDrag);

    public void UpdateVisual(FrameworkElement visual, EditorObject item, bool selected, bool canEdit, double scale)
    {
        var layer = (Layer)visual;
        var vertices = item.Geometry is PolygonGeometry polygon ? polygon.Vertices : ((CustomRoiGeometry)item.Geometry).Outline;
        var points = layer.Outline.Points;
        layer.Paint.Apply(layer.Outline, item, selected, canEdit, scale);
        var handles = selected && canEdit ? vertices.Count : 0;
        // 整体移动只改变换。单点手势只更新该顶点及对应手柄，缩放、切换选择时重新布局。
        var delta = vertices as PolygonGeometry.VertexOffset;
        var source = delta?.Source ?? vertices;
        int changed = delta?.Index ?? -1;
        layer.Offset.X = changed < 0 ? delta?.Dx ?? 0 : 0;
        layer.Offset.Y = changed < 0 ? delta?.Dy ?? 0 : 0;
        if (ReferenceEquals(layer.Source, source) && layer.HandleScale == scale &&
            layer.Children.Count == handles + 1 && (layer.Changed < 0 || layer.Changed == changed))
        {
            if (changed >= 0) UpdatePoint(layer, changed, vertices[changed], handles, scale);
            layer.Changed = changed;
            return;
        }
        layer.Source = source;
        layer.HandleScale = scale;
        layer.Changed = changed;
        while (layer.Children.Count > handles + 1) layer.Children.RemoveAt(layer.Children.Count - 1);
        while (points.Count > vertices.Count) points.RemoveAt(points.Count - 1);
        for (var i = 0; i < vertices.Count; i++)
            UpdatePoint(layer, i, i == changed ? vertices[i] : source[i], handles, scale);
    }

    private static void UpdatePoint(Layer layer, int i, (double X, double Y) vertex, int handles, double scale)
    {
        var (x, y) = vertex;
        var points = layer.Outline.Points;
        var point = new Point(x, y);
        if (i == points.Count) points.Add(point);
        else if (points[i] != point) points[i] = point;
        if (i >= handles) return;
        if (layer.Children.Count == i + 1) layer.AddHandle(i);
        var handle = (Rectangle)layer.Children[i + 1];
        handle.Width = handle.Height = 8 / scale;
        handle.StrokeThickness = 1.5 / scale;
        Canvas.SetLeft(handle, x - 4 / scale);
        Canvas.SetTop(handle, y - 4 / scale);
    }

    public virtual EditorGeometry Drag(EditorGeometry original, string handle, ImagePoint start, ImagePoint current)
    {
        if (original is not PolygonGeometry polygon)
            throw new NotSupportedException("自定义参数化轮廓需要重写 Drag 来重建几何。");
        int index = -1;
        if (handle != "Move" && (!int.TryParse(handle, out index) || (uint)index >= polygon.Vertices.Count))
            throw new ArgumentException("无效的顶点手柄。", nameof(handle));
        return polygon.OffsetVertex(index, current.X - start.X, current.Y - start.Y);
    }
}
