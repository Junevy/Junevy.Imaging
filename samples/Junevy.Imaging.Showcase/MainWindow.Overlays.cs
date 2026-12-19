using System.Windows;
using System.Windows.Controls;
using Junevy.Imaging.Annotation;
using Junevy.Imaging.Editing;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Region;
using Junevy.Imaging.ROI;
using Junevy.Imaging.Wpf.Scene;
using Junevy.Imaging.Wpf.Tools;

namespace Junevy.Imaging.Showcase;

public partial class MainWindow
{
    // 宿主自定义几何。外轮廓供显示与离屏描边使用，内部求值复用多边形扫描线。
    private sealed record Star : CustomRoiGeometry
    {
        private readonly PolygonGeometry polygon;
        public double X { get; }
        public double Y { get; }
        public double Angle { get; }
        public double Radius { get; }

        public Star(double x, double y, double radius, double angle = Math.PI / 2)
        {
            (X, Y, Radius, Angle) = (x, y, radius, angle);
            polygon = PolygonGeometry.Regular(x, y, radius, 5, angle, radius * .43);
        }

        public override IReadOnlyList<(double X, double Y)> Outline => polygon.Vertices;
        public override ImageRuns Rasterize(int width, int height, CancellationToken token = default)
            => polygon.Rasterize(width, height, token);
    }

    private sealed class StarAdapter : PolygonGeometryAdapter
    {
        public override EditorGeometry Drag(EditorGeometry original, string handle, ImagePoint start, ImagePoint current)
        {
            var star = (Star)original;
            double dx = current.X - start.X, dy = current.Y - start.Y;
            if (handle == "Move") return new Star(star.X + dx, star.Y + dy, star.Radius, star.Angle);
            // 保持内外半径比例，内外顶点均可用于旋转和等比缩放。
            var index = int.Parse(handle);
            var (x, y) = star.Outline[index];
            x += dx - star.X;
            y += dy - star.Y;
            var radius = Math.Sqrt(x * x + y * y) / (index % 2 == 0 ? 1 : .43);
            return new Star(star.X, star.Y, Math.Max(2, radius), Math.Atan2(-y, x) - index * Math.Tau / 10);
        }
    }

    private IImageFrame? editorFrame, previewFrame, burned;
    private ManagedRegion? previewRegion;
    private ImageScene preview = ImageScene.Empty;

    private static RoiGeometry Shape(object sender)
    {
        var sides = int.Parse((string)((Button)sender).Tag);
        return sides == 5 ? new Star(480, 300, 130)
            : PolygonGeometry.Regular(sides == 3 ? 220 : 740, 300, 120, sides);
    }

    private void DraftShape(object sender, RoutedEventArgs e)
    {
        var shape = Shape(sender);
        DraftController.Begin(shape.Shape, shape, DraftController.FillDraft);
    }

    private void AddShape(object sender, RoutedEventArgs e)
    {
        EditorSession.UseSelectCommand.Execute();
        EditorSession.AddObject(new(Guid.NewGuid(), ((Button)sender).Content.ToString()!.TrimStart('+'),
            Shape(sender), new OverlayStyle(new(255,207,52), new(20,170,255), FillOpacity: 90, LineWidth: 2)));
    }

    private static AnnotationColor? Choice(ComboBox box) => box.SelectedIndex switch
    {
        1 => new(255,207,52), 2 => new(20,170,255), 3 => new(255,55,125), _ => null
    };

    private OverlayStyle SelectedStyle() => new(Choice(StrokeChoice), Choice(FillChoice),
        (byte)StrokeAlpha.Value, (byte)FillAlpha.Value, (int)StrokeWidth.Value);

    private CancellationTokenSource? previewBurn;

    private void ReleasePreview()
    {
        previewBurn?.Cancel();
        burned?.Dispose();
        previewRegion?.Dispose();
        previewFrame?.Dispose();
        burned = previewFrame = null;
        previewRegion = null;
    }

    private void LoadPreview(string label, IImageFrame source, RoiSet? rois, ManagedRegion? region, OverlayStyles? styles)
    {
        var frame = ImageFrameSharing.Share(source);
        PreviewView.Scene = null;
        ReleasePreview();
        previewFrame = frame;
        previewRegion = region;
        preview = new ImageScene { Image = frame, Rois = rois, Regions = region is null ? [] : [region], Styles = styles };
        PreviewSource.Text = label;
        PreviewStatus.Text = "";
        PreviewView.Scene = preview;
        PreviewView.FitToWindow();
    }

    private void LoadNeighbors()
    {
        // 保留对象边界，不做并集，四个紧邻矩形由邻接图自动分色。
        var region = ManagedRegion.FromObjects([
            ImageRuns.Rectangle(100,160,299,479), ImageRuns.Rectangle(100,480,299,799),
            ImageRuns.Rectangle(300,160,499,479), ImageRuns.Rectangle(300,480,499,799)]);
        LoadPreview("四个相邻对象 · 自动分色", editorFrame!, null, region, new() { Region = SelectedStyle() });
    }

    private void ShowNeighbors(object sender, RoutedEventArgs e)
    {
        StrokeChoice.SelectedIndex = FillChoice.SelectedIndex = 0;
        StrokeAlpha.Value = 255;
        FillAlpha.Value = 90;
        LoadNeighbors();
    }

    private void PreviewObjects(object sender, RoutedEventArgs e)
    {
        var objects = EditorSession.Objects;
        LoadPreview($"编辑器 · {objects.Count} 个对象", editorFrame!, EditorRegionEvaluator.BuildRoiSet(objects),
            null, OverlayStyles.FromEditorObjects(objects));
        Pages.SelectedItem = PreviewTab;
        if (objects.Count == 0) PreviewStatus.Text = "请先在编辑页添加图形。";
    }

    private void PreviewRegion(object sender, RoutedEventArgs e)
    {
        var region = EditorSession.EvaluateManagedRegion(emptyRoiMeansFullImage: false);
        LoadPreview($"编辑器求值 · {region.Area:N0} px", editorFrame!, null, region, new() { Region = SelectedStyle() });
        Pages.SelectedItem = PreviewTab;
    }

    private void PreviewViewer(object sender, RoutedEventArgs e)
    {
        var region = ShowRegionMode.IsChecked == true ? currentRegion?.Share() : null;
        var style = SelectedStyle();
        LoadPreview("绘制页 · 已提交图形，使用本页样式", currentFrame!, Viewer.Scene?.Rois, region,
            new() { Roi = style, Region = style });
        Pages.SelectedItem = PreviewTab;
    }

    private void ApplyPreviewStyle(object sender, RoutedEventArgs e)
    {
        var style = SelectedStyle();
        preview = preview with { Styles = new OverlayStyles { Roi = style, Region = style } };
        RestorePreview(sender, e);
    }

    private void ApplySelectedStyle(object sender, RoutedEventArgs e)
    {
        if (EditorSession.SelectedObject is not { } item)
        {
            PreviewStatus.Text = "请先在编辑页选中一个对象。";
            return;
        }
        EditorSession.ReplaceObject(item with { Style = SelectedStyle() });
        PreviewObjects(sender, e);
    }

    private async void BurnPreview(object sender, RoutedEventArgs e)
    {
        if (previewFrame is null) return;
        previewBurn?.Cancel();
        using var request = new CancellationTokenSource();
        previewBurn = request;
        var token = request.Token;
        IImageFrame? result = null;
        try
        {
            // 后台作业持有自己的共享帧与区域，切换预览或关闭窗口可以立即释放原有资源。
            using var frame = ImageFrameSharing.Share(previewFrame);
            using var region = previewRegion?.Share();
            var scene = preview with { Image = frame, Regions = region is null ? [] : [region] };
            PreviewStatus.Text = "正在烧入…";
            var count = await Task.Run(async () =>
            {
                var annotations = await scene.BuildOverlayAnnotationsAsync(token).ConfigureAwait(false);
                result = ImageAnnotationBurner.Burn(frame, annotations, token: token);
                return annotations.Items.Count;
            }, token);
            token.ThrowIfCancellationRequested();
            PreviewView.Scene = new ImageScene { Image = result };
            burned?.Dispose();
            burned = result!;
            result = null;
            PreviewStatus.Text = $"已烧入 {count} 项 · {burned.PixelFormat}，当前只显示像素。";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!token.IsCancellationRequested) PreviewStatus.Text = $"烧入失败，{error.Message}";
        }
        finally
        {
            result?.Dispose();
            if (ReferenceEquals(previewBurn, request)) previewBurn = null;
        }
    }

    private void RestorePreview(object sender, RoutedEventArgs e)
    {
        previewBurn?.Cancel();
        PreviewView.Scene = preview;
        burned?.Dispose();
        burned = null;
        PreviewStatus.Text = "当前显示原图和叠加层。";
    }
}
