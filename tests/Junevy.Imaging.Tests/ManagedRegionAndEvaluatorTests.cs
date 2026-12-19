using Junevy.Imaging;
using Junevy.Imaging.Annotation;
using Junevy.Imaging.Editing;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Mask;
using Junevy.Imaging.Region;
using Junevy.Imaging.ROI;
using RegionAlg = Junevy.Imaging.RegionAlgorithms.RegionAlgorithms;
using Xunit;

namespace Junevy.Imaging.Tests;

public sealed class ManagedRegionAndEvaluatorTests
{
    [Fact]
    public async Task ManagedRegion_FromRoiSet_ComputesUnionMinusRejectAndSummary()
    {
        var adopt = new Roi(Guid.NewGuid(), "Outer", new RectangleGeometry(10, 10, 29, 29), RoiPurpose.Adopt);
        var reject = new Roi(Guid.NewGuid(), "Hole", new RectangleGeometry(15, 15, 24, 24), RoiPurpose.Reject);
        var rois = new RoiSet([adopt, reject]);

        using var region = ManagedRegion.FromRoiSet(64, 64, rois);

        Assert.Equal(1, region.ObjectCount);
        Assert.False(region.IsEmpty);
        // 20*20 - 10*10 = 300 像素
        Assert.Equal(300, region.Area);
        Assert.Equal(new RegionBounds(10, 10, 20, 20), region.Bounds);

        var runs = await region.ReadRunsAsync(0);
        var union = await region.ReadUnionRunsAsync();
        Assert.Equal(runs.Count, union.Count);
    }

    [Fact]
    public async Task ManagedRegion_MultiObject_ShareAndDisposeLifecycle()
    {
        var obj1 = ImageRuns.Rectangle(0, 0, 9, 9);
        var obj2 = ImageRuns.Rectangle(20, 20, 29, 29);
        using var region = ManagedRegion.FromObjects([obj1, obj2]);

        Assert.Equal(2, region.ObjectCount);
        Assert.Equal(200, region.Area);
        Assert.Equal(new RegionBounds(0, 0, 30, 30), region.Bounds);
        Assert.Equal(100, region.Objects[0].Area);
        Assert.Equal(100, region.Objects[1].Area);

        using var shared = region.Share();
        region.Dispose();

        Assert.True(region.IsDisposed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => region.ReadRunsAsync(0).AsTask());

        Assert.False(shared.IsDisposed);
        var union = await shared.ReadUnionRunsAsync();
        Assert.Equal(20, union.Count);
    }

    [Fact]
    public void EditorRegionEvaluator_CombinesGeometryAndBrushMask()
    {
        var rois = new RoiSet([new Roi(Guid.NewGuid(), "R", new RectangleGeometry(10, 10, 29, 29), RoiPurpose.Adopt)]);
        using var brush = new MaskBrushEditor(64, 64);
        brush.BeginStroke(15, 15, 5, BrushMode.Paint);
        brush.EndStroke();

        using var subtracted = EditorRegionEvaluator.EvaluateRegion(64, 64, rois, brush.Memory.Span, BrushCombineMode.SubtractFromGeometry);
        using var unioned = EditorRegionEvaluator.EvaluateRegion(64, 64, rois, brush.Memory.Span, BrushCombineMode.UnionWithGeometry);
        using var brushOnly = EditorRegionEvaluator.EvaluateRegion(64, 64, rois, brush.Memory.Span, BrushCombineMode.BrushOnly);

        Assert.True(brushOnly.Area > 0);
        Assert.Equal(400 - brushOnly.Area, subtracted.Area);
        Assert.Equal(400, unioned.Area);
    }

    [Fact]
    public void RoiAnnotationBuilder_AppendsContoursAndBurnsIntoImage()
    {
        var rois = new RoiSet([
            new Roi(Guid.NewGuid(), "Keep", new RectangleGeometry(10, 10, 30, 30), RoiPurpose.Adopt),
            new Roi(Guid.NewGuid(), "Reject", new CircleGeometry(40, 40, 8), RoiPurpose.Reject),
        ]);

        var items = new List<ImageAnnotation>();
        RoiAnnotationBuilder.AppendContours(rois, items);
        Assert.Equal(2, items.Count);

        var owner = OwnedImageMemory.Allocate(64 * 64);
        owner.Memory.Span.Fill(100);
        using var frame = PooledImageFrame.Create(owner, 64, 64, 64, ImagePixelFormat.Mono8, 64 * 64);
        using var burned = ImageAnnotationBurner.Burn(frame, new ImageAnnotationSet(items));

        Assert.Equal(ImagePixelFormat.Bgr24, burned.PixelFormat);
    }

    [Fact]
    public void RegionAlgorithms_ThresholdAndConnection_WorkWithoutExternalDependencies()
    {
        var pixels = new byte[40 * 40];
        for (var y = 5; y <= 10; y++)
            for (var x = 5; x <= 10; x++)
                pixels[y * 40 + x] = 200;
        for (var y = 25; y <= 30; y++)
            for (var x = 25; x <= 30; x++)
                pixels[y * 40 + x] = 220;

        var thresholded = RegionAlg.FromGrayRange(pixels, 40, 40, 40, domain: null, minGray: 150, maxGray: 255);
        var components = RegionAlg.CountConnectedComponents(thresholded);
        Assert.Equal(2, components);
    }
}
