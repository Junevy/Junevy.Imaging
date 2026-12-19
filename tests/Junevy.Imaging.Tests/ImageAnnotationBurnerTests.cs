using Junevy.Imaging;
using Junevy.Imaging.Annotation;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Region;

namespace Junevy.Imaging.Tests;

/// <summary>图形叠加烧入像素：保存图片的效果图与结果显示节点的效果图共用这一份实现。</summary>
public sealed class ImageAnnotationBurnerTests
{
    private static readonly AnnotationColor Gray200 = new(200, 200, 200);
    private static readonly AnnotationColor Red = new(255, 0, 0);
    private static readonly AnnotationColor Green = new(0, 255, 0);

    [Fact]
    public void GrayColorsOnAGrayImage_StayMono8_AndOnlyTheRunsChange()
    {
        using var source = Frame(ImagePixelFormat.Mono8, 4, 3, 10);
        var runs = new ImageRuns([1], [1], [2]);

        using var burned = ImageAnnotationBurner.Burn(source, Set(new FilledAnnotation(runs, Gray200)));

        Assert.Equal(ImagePixelFormat.Mono8, burned.PixelFormat);
        var pixels = Read(burned);
        for (var row = 0; row < 3; row++)
            for (var column = 0; column < 4; column++)
                Assert.Equal(row == 1 && column is 1 or 2 ? 200 : 10, pixels[row * 4 + column]);
        Assert.All(Read(source), value => Assert.Equal(10, value));
    }

    /// <summary>
    /// 半透明填充（抗锯齿文字的边缘）按不透明度向叠加色混合，四舍五入：结果 = (底 × (255 − a) + 色 × a) / 255。
    /// 灰色叠加在灰度图上仍是 Mono8；彩色在灰度图上展开成 Bgr24。
    /// </summary>
    [Fact]
    public void PartlyOpaqueFills_BlendTowardsTheColor()
    {
        using var gray = Frame(ImagePixelFormat.Mono8, 2, 1, 100);
        using var grayBurned = ImageAnnotationBurner.Burn(gray, Set(new FilledAnnotation(new ImageRuns([0], [0], [0]), Gray200, opacity: 128)));
        Assert.Equal(ImagePixelFormat.Mono8, grayBurned.PixelFormat);
        Assert.Equal([150, 100], Read(grayBurned));

        using var color = Frame(ImagePixelFormat.Mono8, 1, 1, 90);
        using var colorBurned = ImageAnnotationBurner.Burn(color, Set(new FilledAnnotation(new ImageRuns([0], [0], [0]), Red, opacity: 64)));
        // B、G：90 × 191 / 255 = 67.4 → 67；R：(90 × 191 + 255 × 64) / 255 = 131.4 → 131。
        Assert.Equal([67, 67, 131], Read(colorBurned));
    }

    [Fact]
    public void AFill_IsOpaqueByDefault_AndCannotBeInvisible()
    {
        Assert.Equal(FilledAnnotation.Opaque, new FilledAnnotation(ImageRuns.Empty, Red).Opacity);
        Assert.Throws<ArgumentOutOfRangeException>(() => new FilledAnnotation(ImageRuns.Empty, Red, opacity: 0));
    }

    [Fact]
    public void AColorOnAGrayImage_GivesBgr24()
    {
        using var source = Frame(ImagePixelFormat.Mono8, 3, 2, 10);

        using var burned = ImageAnnotationBurner.Burn(source, Set(new FilledAnnotation(new ImageRuns([0], [2], [2]), Red)));

        Assert.Equal(ImagePixelFormat.Bgr24, burned.PixelFormat);
        Assert.Equal(9, burned.Stride);
        var pixels = Read(burned);
        Assert.Equal([0, 0, 255], pixels[6..9]);
        Assert.Equal([10, 10, 10], pixels[0..3]);
        Assert.Equal([10, 10, 10], pixels[9..12]);
    }

    [Theory]
    [InlineData(ImagePixelFormat.Rgb24, new byte[] { 255, 0, 0 })]
    [InlineData(ImagePixelFormat.Bgr24, new byte[] { 0, 0, 255 })]
    public void ColorImages_KeepTheirChannelOrder(ImagePixelFormat format, byte[] painted)
    {
        using var source = Frame(format, 2, 1, 7);

        using var burned = ImageAnnotationBurner.Burn(source, Set(new FilledAnnotation(new ImageRuns([0], [0], [0]), Red)));

        Assert.Equal(format, burned.PixelFormat);
        Assert.Equal(painted, Read(burned)[0..3]);
        Assert.Equal([7, 7, 7], Read(burned)[3..6]);
    }

    [Fact]
    public void RunsOutsideTheImage_AreClipped()
    {
        using var source = Frame(ImagePixelFormat.Mono8, 4, 2, 0);
        var runs = new ImageRuns([-1, 0, 1, 2], [0, -5, 3, 0], [3, 1, 9, 3]);

        using var burned = ImageAnnotationBurner.Burn(source, Set(new FilledAnnotation(runs, Gray200)));

        Assert.Equal([200, 200, 0, 0, 0, 0, 0, 200], Read(burned));
    }

    [Theory]
    [InlineData(1, 5, 5)]
    [InlineData(3, 4, 6)]
    public void Contours_AreDrawnWithTheirLineWidth(int lineWidth, int firstRow, int lastRow)
    {
        using var source = Frame(ImagePixelFormat.Mono8, 16, 12, 0);
        var line = new ImageContourSet([new ImageContour([(2.0, 5.0), (12.0, 5.0)])], [0, 1]);

        using var burned = ImageAnnotationBurner.Burn(source, Set(new ContourAnnotation(line, Gray200, lineWidth)));

        var pixels = Read(burned);
        for (var row = 0; row < 12; row++)
            Assert.Equal(row >= firstRow && row <= lastRow ? 200 : 0, pixels[row * 16 + 7]);
        Assert.Equal(200, pixels[5 * 16 + 2]);
        Assert.Equal(200, pixels[5 * 16 + 12]);
        Assert.Equal(0, pixels[5 * 16 + 14]);
    }

    [Fact]
    public void DiagonalContours_HaveNoGaps()
    {
        using var source = Frame(ImagePixelFormat.Mono8, 10, 10, 0);
        var line = new ImageContourSet([new ImageContour([(0.0, 0.0), (9.0, 9.0)])], [0, 1]);

        using var burned = ImageAnnotationBurner.Burn(source, Set(new ContourAnnotation(line, Gray200, 1)));

        var pixels = Read(burned);
        for (var i = 0; i < 10; i++) Assert.Equal(200, pixels[i * 10 + i]);
    }

    [Fact]
    public void LaterItems_DrawOverEarlierOnes()
    {
        using var source = Frame(ImagePixelFormat.Mono8, 3, 1, 0);
        var box = new FilledAnnotation(ImageRuns.Rectangle(0, 0, 0, 2), Green);
        var text = new FilledAnnotation(new ImageRuns([0], [1], [1]), Red);

        using var burned = ImageAnnotationBurner.Burn(source, Set(box, text));

        Assert.Equal([0, 255, 0, 0, 0, 255, 0, 255, 0], Read(burned));
    }

    /// <summary>
    /// 文字永远在最上层：即使文字项排在底框前面，也先画完非文字项再画文字（与图像窗口的文字层一致）；
    /// 文字由调用方给的栅格化器变成填充，烧入器不认识字体。
    /// </summary>
    [Fact]
    public void Text_IsRasterizedByTheGivenRasterizer_AndDrawnAboveEverythingElse()
    {
        using var source = Frame(ImagePixelFormat.Mono8, 3, 1, 0);
        var text = new TextAnnotation("x", 1, left: 1, top: 0, Red);
        var box = new FilledAnnotation(ImageRuns.Rectangle(0, 0, 0, 2), Green);
        var rasterizer = new PixelRasterizer();

        using var burned = ImageAnnotationBurner.Burn(source, Set(text, box), rasterizer);

        Assert.Same(text, Assert.Single(rasterizer.Seen));
        Assert.Equal([0, 255, 0, 0, 0, 255, 0, 255, 0], Read(burned));
    }

    [Fact]
    public void Text_WithoutARasterizer_IsRejected_NotSilentlyDropped()
    {
        using var source = Frame(ImagePixelFormat.Mono8, 3, 1, 0);
        var annotations = Set(new TextAnnotation("OK", 12, 0, 0, Gray200));

        Assert.True(annotations.HasText);
        Assert.Throws<ArgumentException>(() => ImageAnnotationBurner.Burn(source, annotations));
        Assert.False(Set(new FilledAnnotation(ImageRuns.Empty, Gray200)).HasText);
    }

    [Fact]
    public void TextAnnotations_AreValidated_AndTheirColorCountsForGray()
    {
        Assert.ThrowsAny<ArgumentException>(() => new TextAnnotation("", 12, 0, 0, Red));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TextAnnotation("OK", 0, 0, 0, Red));
        Assert.True(Set(new TextAnnotation("OK", 12, -5, -5, Gray200)).IsGray);
        Assert.False(Set(new FilledAnnotation(ImageRuns.Empty, Gray200), new TextAnnotation("OK", 12, 0, 0, Red)).IsGray);
    }

    [Fact]
    public void AnEmptySet_StillGivesAnOwnedCopy()
    {
        using var source = Frame(ImagePixelFormat.Mono8, 2, 2, 9);

        var burned = ImageAnnotationBurner.Burn(source, ImageAnnotationSet.Empty);
        source.Dispose();

        using (burned) Assert.Equal([9, 9, 9, 9], Read(burned));
    }

    [Fact]
    public void GrayToColorExpansion_IsExactAcrossTheVectorTail()
    {
        // 37 像素：向量路径（每次 16 个）之后还有尾巴，两条路径都要对。
        const int width = 37;
        using var source = Frame(ImagePixelFormat.Mono8, width, 1, 0, index => (byte)(index * 7));

        using var burned = ImageAnnotationBurner.Burn(source, Set(new FilledAnnotation(ImageRuns.Empty, Red)));

        var pixels = Read(burned);
        for (var i = 0; i < width; i++)
            Assert.Equal([(byte)(i * 7), (byte)(i * 7), (byte)(i * 7)], pixels[(i * 3)..(i * 3 + 3)]);
    }

    [Fact]
    public void UnsupportedLayouts_AreRejected()
    {
        using var mono16 = PooledImageFrame.Create(OwnedImageMemory.Allocate(8), 2, 2, 4, ImagePixelFormat.Mono16, 8);
        using var padded = PooledImageFrame.Create(OwnedImageMemory.Allocate(8), 2, 2, 4, ImagePixelFormat.Mono8, 8);

        Assert.Throws<ArgumentException>(() => ImageAnnotationBurner.Burn(mono16, ImageAnnotationSet.Empty));
        Assert.Throws<ArgumentException>(() => ImageAnnotationBurner.Burn(padded, ImageAnnotationSet.Empty));
    }

    [Fact]
    public void ManagedAllocation_DoesNotGrowWithTheImage()
    {
        using var source = Frame(ImagePixelFormat.Mono8, 2000, 1500, 50);
        var line = new ImageContourSet([new ImageContour([(10.0, 10.0), (1900.0, 1400.0)])], [0, 1]);
        var annotations = Set(new FilledAnnotation(ImageRuns.Rectangle(100, 100, 160, 900), Red), new ContourAnnotation(line, Green, 3));
        ImageAnnotationBurner.Burn(source, annotations).Dispose();

        var before = GC.GetAllocatedBytesForCurrentThread();
        ImageAnnotationBurner.Burn(source, annotations).Dispose();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < 4096, $"每次烧入分配了 {allocated} 字节托管内存");
    }

    [Fact]
    public void Runs_RejectMismatchedOrInvertedRuns()
    {
        Assert.Throws<ArgumentException>(() => new ImageRuns([0, 1], [0], [0]));
        Assert.Throws<ArgumentException>(() => new ImageRuns([0], [5], [4]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ContourAnnotation(ImageContourSet.Empty, Red, 0));
        Assert.True(Set(new FilledAnnotation(ImageRuns.Empty, Gray200)).IsGray);
        Assert.False(Set(new FilledAnnotation(ImageRuns.Empty, Gray200), new ContourAnnotation(ImageContourSet.Empty, Red, 1)).IsGray);
    }

    private static ImageAnnotationSet Set(params ImageAnnotation[] items) => new(items);

    /// <summary>假栅格化器：每个文字项画成它左上角那一个不透明像素，记下见过的文字项。</summary>
    private sealed class PixelRasterizer : IAnnotationTextRasterizer
    {
        public List<TextAnnotation> Seen { get; } = [];

        public void Rasterize(TextAnnotation text, ICollection<ImageAnnotation> output)
        {
            Seen.Add(text);
            output.Add(new FilledAnnotation(new ImageRuns([text.Top], [text.Left], [text.Left]), text.Color));
        }
    }

    private static IImageFrame Frame(ImagePixelFormat format, int width, int height, byte fill, Func<int, byte>? pixel = null)
    {
        var bytesPerPixel = format.BytesPerPixel();
        var length = width * height * bytesPerPixel;
        var owner = OwnedImageMemory.Allocate(length);
        var span = owner.Memory.Span[..length];
        for (var i = 0; i < length; i++) span[i] = pixel is null ? fill : pixel(i / bytesPerPixel);
        return PooledImageFrame.Create(owner, width, height, width * bytesPerPixel, format, length);
    }

    private static byte[] Read(IImageFrame frame)
    {
        using var lease = frame.AcquireLease();
        return lease.Memory.Span[..frame.Length].ToArray();
    }
}
