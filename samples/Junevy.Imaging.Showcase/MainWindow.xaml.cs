using System.Windows;
using Junevy.Imaging.Editing;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Region;
using Junevy.Imaging.ROI;
using Junevy.Imaging.Wpf.Editing;
using Junevy.Imaging.Wpf.Scene;
using Junevy.Imaging.Wpf.Tools;

namespace Junevy.Imaging.Showcase;

public partial class MainWindow : Window
{
    private readonly List<Roi> drawnRois = [];
    private IImageFrame? currentFrame;
    private ManagedRegion? currentRegion;
    private ManagedRegion? sampleDomain;

    public SceneRoiDraftController DraftController { get; } = new() { FillDraft = true };
    public ImageEditorSession EditorSession { get; } = new();

    public MainWindow()
    {
        InitializeComponent();
        var starTool = new StarAdapter();
        Viewer.GeometryTools.Register<Star>(starTool);
        EditorSession.GeometryTools.Register<Star>(starTool);
        DataContext = this;

        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        DraftController.Attach(Viewer);
        DraftController.DraftCommitted += OnDraftCommitted;

        sampleDomain = ManagedRegion.FromRuns(ImageRuns.Rectangle(60, 80, 540, 880));
        currentFrame = CreatePatternFrame(960, 600, ImagePixelFormat.Mono8);
        RefreshViewerScene(null, null);
        Viewer.FitToWindow();

        // 编辑页始终持有独立的 Mono8 租约，显示页换彩色底图不会使编辑页失效。
        editorFrame = ImageFrameSharing.Share(currentFrame);
        await EditorSession.SetImageAsync(editorFrame);
        EditorSession.SetBrushMask();
        EditorSession.CanEdit = true;
        LoadNeighbors();
    }

    private void OnDraftCommitted(RoiGeometry geometry)
    {
        drawnRois.Add(new Roi(Guid.NewGuid(), $"ROI-{drawnRois.Count + 1}", geometry, RoiPurpose.Adopt));
        RebuildManagedRegion();
        RefreshViewerScene(null, null);
    }

    private void RebuildManagedRegion()
    {
        currentRegion?.Dispose();
        currentRegion = null;
        if (currentFrame is null || drawnRois.Count == 0) return;

        var rois = new RoiSet(drawnRois);
        currentRegion = ManagedRegion.FromRoiSet(currentFrame.Width, currentFrame.Height, rois);
        ViewerSummary.Text = $"已绘制 {drawnRois.Count} 个 ROI，合成纯托管区域面积：{currentRegion.Area:N0} px";
    }

    private void RefreshViewerScene(object? sender, RoutedEventArgs? e)
    {
        if (currentFrame is null) return;
        var showRegion = ShowRegionMode.IsChecked == true;
        Viewer.Scene = new ImageScene
        {
            Image = currentFrame,
            Domain = DomainCheck.IsChecked == true ? sampleDomain : null,
            // 方案 A：矢量 ROI 与光栅像素区域分层显示，避免放大后同一图形同时叠两层产生亚像素双线错位感。
            Regions = showRegion && currentRegion is not null ? [currentRegion] : [],
            FillRegions = FillRegionCheck.IsChecked == true,
            Rois = !showRegion && drawnRois.Count > 0 ? new RoiSet(drawnRois) : null,
            FillRois = FillRoiCheck.IsChecked == true,
        };
    }

    private void UseMono_Click(object sender, RoutedEventArgs e) => SwitchFrame(ImagePixelFormat.Mono8);
    private void UseColor_Click(object sender, RoutedEventArgs e) => SwitchFrame(ImagePixelFormat.Bgr24);

    private void SwitchFrame(ImagePixelFormat format)
    {
        var old = currentFrame;
        currentFrame = CreatePatternFrame(960, 600, format);
        RefreshViewerScene(null, null);
        old?.Dispose();
    }

    private void ClearRois_Click(object sender, RoutedEventArgs e)
    {
        DraftController.Cancel();
        drawnRois.Clear();
        currentRegion?.Dispose();
        currentRegion = null;
        ViewerSummary.Text = "已清空";
        RefreshViewerScene(null, null);
    }

    private void EvaluateEditorRegion_Click(object sender, RoutedEventArgs e)
    {
        using var region = EditorSession.EvaluateManagedRegion(BrushCombineMode.SubtractFromGeometry);
        EditorRegionSummary.Text = $"求值结果：面积 {region.Area:N0} px，包围框 ({region.Bounds.Left},{region.Bounds.Top})-({region.Bounds.Right},{region.Bounds.Bottom})";
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        DraftController.Dispose();
        PreviewView.Dispose();
        ReleasePreview();
        EditorSession.Dispose();
        editorFrame?.Dispose();
        Viewer.Dispose();
        currentRegion?.Dispose();
        sampleDomain?.Dispose();
        currentFrame?.Dispose();
    }

    private static PooledImageFrame CreatePatternFrame(int width, int height, ImagePixelFormat format)
    {
        var bpp = format == ImagePixelFormat.Mono8 ? 1 : 3;
        var stride = width * bpp;
        var length = stride * height;
        var owner = OwnedImageMemory.Allocate(length);
        var span = owner.Memory.Span;
        for (var y = 0; y < height; y++)
        {
            var row = y * stride;
            for (var x = 0; x < width; x++)
            {
                if (bpp == 1)
                    span[row + x] = (byte)(((x / 2 + y / 2) + ((x / 32 ^ y / 32) & 1) * 40) & 255);
                else
                {
                    var idx = row + x * 3;
                    span[idx] = (byte)(x * 255 / width);
                    span[idx + 1] = (byte)(y * 255 / height);
                    span[idx + 2] = (byte)(((x + y) / 4) & 255);
                }
            }
        }
        return PooledImageFrame.Create(owner, width, height, stride, format, length);
    }
}
