using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Junevy.Imaging;
using Junevy.Imaging.Editing;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Wpf.Rendering;

using Xunit;

namespace Junevy.Imaging.Wpf.Tests;

/// <summary>
/// 编辑器显示栅格的像素契约：每个输出像素取可见区域内最近的原图像素，
/// 依次叠加掩膜显示色与“有效区域”着色。期望值由本文件里的逐像素公式独立算出。
/// </summary>
public sealed class EditorRasterTests
{
    private const int Width = 37, Height = 23, Stride = 40;

    [Theory]
    [InlineData(0, 0, 37, 23, 1.0)]
    [InlineData(5.3, 2.2, 20.4, 15.1, 0.6)]
    [InlineData(-10, -10, 30, 20, 0.35)]
    [InlineData(30.5, 18.5, 50, 50, 1.0)]
    [InlineData(0, 0, 37, 23, 5.0)]
    public void Render_ShowsNearestSourcePixelUnderBinaryMaskAndEffectiveRegion(
        double x, double y, double width, double height, double scale) => RunSta(() =>
    {
        using var frame = GradientFrame();
        using var editor = new MaskBrushEditor(Width, Height);
        editor.BeginStroke(3, 4, 7, BrushMode.Paint);
        editor.ContinueStroke(33, 19);
        editor.EndStroke();
        var effective = EffectiveBits((px, py) => (px / 3 + py / 2) % 2 == 0);
        using var presenter = new SceneRasterPresenter();

        presenter.Render(frame, new Rect(0, 0, frame.Width, frame.Height), new Rect(x, y, width, height), scale,
            SceneOverlayLoader.Overlays.Empty, false, new EditorRaster(editor, effective));

        AssertRaster(presenter, editor.GetDisplayColor, effective, new Rect(x, y, width, height), scale);
    });

    [Fact]
    public void Render_WithoutMaskOrEffectiveRegion_ShowsPlainGray() => RunSta(() =>
    {
        using var frame = GradientFrame();
        using var presenter = new SceneRasterPresenter();

        presenter.Render(frame, new Rect(0, 0, frame.Width, frame.Height), new Rect(2, 1, 30, 20), .5,
            SceneOverlayLoader.Overlays.Empty, false, new EditorRaster(null, default));

        AssertRaster(presenter, (_, _) => 0u, [], new Rect(2, 1, 30, 20), .5);
    });

    [Fact]
    public void Render_BlendsEachPixelWithTheCustomTargetColour() => RunSta(() =>
    {
        using var frame = GradientFrame();
        var target = new ColourTarget((px, py) => ((px + py) % 4) switch
        {
            0 => 0u,
            1 => 0xFF0000FFu,
            2 => 0x8000FF00u,
            _ => 0x40FF8020u
        });
        var effective = EffectiveBits((px, _) => px % 5 == 0);
        using var presenter = new SceneRasterPresenter();

        presenter.Render(frame, new Rect(0, 0, frame.Width, frame.Height), new Rect(0, 0, Width, Height), 1,
            SceneOverlayLoader.Overlays.Empty, false, new EditorRaster(target, effective));

        AssertRaster(presenter, target.GetDisplayColor, effective, new Rect(0, 0, Width, Height), 1);
    });

    [Fact]
    public void Render_WhenNothingIsVisible_KeepsNoRaster() => RunSta(() =>
    {
        using var frame = GradientFrame();
        using var presenter = new SceneRasterPresenter();
        presenter.Render(frame, new Rect(0, 0, frame.Width, frame.Height), new Rect(0, 0, Width, Height), 1,
            SceneOverlayLoader.Overlays.Empty, false, new EditorRaster(null, default));
        Assert.Equal(Width * Height, presenter.RasterPixelCount);

        presenter.Render(frame, new Rect(0, 0, frame.Width, frame.Height), new Rect(500, 500, 10, 10), 1,
            SceneOverlayLoader.Overlays.Empty, false, new EditorRaster(null, default));

        Assert.Equal(0, presenter.RasterPixelCount);
        Assert.Single(((DrawingGroup)presenter.Image.Drawing).Children);
    });

    [Fact]
    public void EmptyDomain_DimsPixelsInBothEditorAndOrdinaryDisplay() => RunSta(() =>
    {
        using var frame = GradientFrame();
        using var presenter = new SceneRasterPresenter();
        var bounds = new Rect(0, 0, Width, Height);
        var layers = new SceneOverlayLoader.Overlays([IndexedImageRuns.Empty], [], []);
        foreach (var editing in new[] { true, false })
        {
            presenter.Render(frame, bounds, bounds, 1, layers, false, editing ? new EditorRaster() : null);
            var pixel = new byte[4];
            presenter.CurrentBitmap!.CopyPixels(new Int32Rect(10, 10, 1, 1), pixel, 4, 0);
            Assert.Equal(Gray(10, 10) / 3, pixel[0]);
        }
    });

    private static byte Gray(int x, int y) => (byte)(x * 7 + y * 3);

    // 行尾带 3 字节填充（值 0xEE），读到填充会让断言失败。
    private static PooledImageFrame GradientFrame()
    {
        var owner = OwnedImageMemory.Allocate(Stride * Height);
        var pixels = owner.Memory.Span;
        pixels.Fill(0xEE);
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
                pixels[y * Stride + x] = Gray(x, y);
        return PooledImageFrame.Create(owner, Width, Height, Stride, ImagePixelFormat.Mono8, Stride * Height);
    }

    // 每行 (Width + 7) / 8 字节，高位在前。
    private static byte[] EffectiveBits(Func<int, int, bool> inside)
    {
        var stride = (Width + 7) / 8;
        var bits = new byte[stride * Height];
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
                if (inside(x, y)) bits[y * stride + x / 8] |= (byte)(128 >> (x & 7));
        return bits;
    }

    private static void AssertRaster(SceneRasterPresenter presenter, Func<int, int, uint> overlay,
        byte[] effective, Rect visible, double screenScale)
    {
        visible.Intersect(new Rect(0, 0, Width, Height));
        var left = (int)Math.Floor(visible.Left);
        var top = (int)Math.Floor(visible.Top);
        var right = Math.Min(Width, (int)Math.Ceiling(visible.Right));
        var bottom = Math.Min(Height, (int)Math.Ceiling(visible.Bottom));
        var scale = Math.Clamp(screenScale, .001, 1);
        var width = Math.Clamp((int)Math.Ceiling((right - left) * scale), 1, 4096);
        var height = Math.Clamp((int)Math.Ceiling((bottom - top) * scale), 1, 4096);

        var group = (DrawingGroup)presenter.Image.Drawing;
        var drawing = Assert.IsType<ImageDrawing>(group.Children[1]);
        Assert.Equal(new Rect(left, top, right - left, bottom - top), drawing.Rect);
        var bitmap = Assert.IsType<WriteableBitmap>(drawing.ImageSource);
        Assert.Equal((width, height), (bitmap.PixelWidth, bitmap.PixelHeight));
        Assert.Equal(width * height, presenter.RasterPixelCount);
        var actual = new byte[width * height * 4];
        bitmap.CopyPixels(actual, width * 4, 0);

        var packedStride = (Width + 7) / 8;
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var sourceX = Math.Min(right - 1, left + (int)((x + .5) * (right - left) / width));
                var sourceY = Math.Min(bottom - 1, top + (int)((y + .5) * (bottom - top) / height));
                int r = Gray(sourceX, sourceY), g = r, b = r;
                var colour = overlay(sourceX, sourceY);
                var alpha = (int)(colour >> 24);
                r = (r * (255 - alpha) + (int)((colour >> 16) & 255) * alpha) / 255;
                g = (g * (255 - alpha) + (int)((colour >> 8) & 255) * alpha) / 255;
                b = (b * (255 - alpha) + (int)(colour & 255) * alpha) / 255;
                if (effective.Length != 0
                    && (effective[sourceY * packedStride + sourceX / 8] & (128 >> (sourceX & 7))) != 0)
                {
                    r = r * 65 / 100;
                    b = b * 65 / 100;
                    g = (g * 65 + 255 * 35) / 100;
                }
                var offset = (y * width + x) * 4;
                Assert.True(
                    actual[offset] == b && actual[offset + 1] == g && actual[offset + 2] == r && actual[offset + 3] == 255,
                    $"输出像素 ({x},{y}) 取自原图 ({sourceX},{sourceY})：期望 BGRA {b},{g},{r},255，"
                    + $"实际 {actual[offset]},{actual[offset + 1]},{actual[offset + 2]},{actual[offset + 3]}");
            }
    }

    private static void RunSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception exception) { failure = ExceptionDispatchInfo.Capture(exception); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    /// <summary>只提供显示色的编辑目标；笔画相关成员不在显示路径上。</summary>
    private sealed class ColourTarget(Func<int, int, uint> colour) : IMaskEditTarget
    {
        public int Width => EditorRasterTests.Width;
        public int Height => EditorRasterTests.Height;
        public EditHistory History { get; } = new();
        public bool IsStrokeActive => false;
        public event EventHandler<MaskChangedEventArgs>? MaskChanged { add { } remove { } }
        public uint GetDisplayColor(int x, int y) => colour(x, y);
        public void BeginStroke(double x, double y, int size, BrushMode mode) => throw new NotSupportedException();
        public void ContinueStroke(double x, double y) => throw new NotSupportedException();
        public bool EndStroke() => false;
        public void CancelStroke() { }
        public bool Clear() => false;
        public IEditorMaskSnapshot CreateEditSnapshot() => throw new NotSupportedException();
        public void Dispose() { }
    }
}

