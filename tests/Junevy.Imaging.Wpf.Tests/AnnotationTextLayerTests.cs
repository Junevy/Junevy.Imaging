using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Junevy.Imaging.Annotation;
using Junevy.Imaging.Wpf.Annotation;

namespace Junevy.Imaging.Wpf.Tests;

/// <summary>
/// 图像窗口上方的矢量文字层：图像边缘坐标按视野换算到屏幕，字号随视野缩放（与效果图同大小、同位置），
/// 太小看不见的不画，不可命中。
/// </summary>
public sealed class AnnotationTextLayerTests
{
    private static readonly AnnotationColor Red = new(255, 0, 0);

    [Fact]
    public void ImageCoordinates_MapThroughTheVisiblePart() => OnSta(() =>
    {
        var layer = Layer(200, 100, new Rect(100, 50, 400, 200));

        Assert.True(layer.TryMapToLayer(300, 150, out var point));
        Assert.Equal(new Point(100, 50), point);
        Assert.False(layer.IsHitTestVisible);
        Assert.Empty(layer.Texts!);

        layer.ImagePart = Rect.Empty;
        Assert.False(layer.TryMapToLayer(300, 150, out _));
    });

    /// <summary>字画在换算后的位置；视野放大一倍，同一行字在屏幕上也宽一倍（随图像缩放）。</summary>
    [Fact]
    public void Text_IsDrawnAtTheMappedPosition_AndScalesWithTheView() => OnSta(() =>
    {
        var text = new TextAnnotation("WW 12", 20, 120, 70, Red);

        // 1 倍：图像 (120, 70) → 屏幕 (20, 20)，字号 20。
        var actual = Ink(Layer(400, 200, new Rect(100, 50, 400, 200), text));
        Assert.NotNull(actual);
        var (left, top, right, bottom) = actual.Value;
        Assert.InRange(left, 19, 24);
        Assert.InRange(top, 20, 28);
        Assert.InRange(bottom, top, 20 + 20 * 1.4);

        // 2 倍：图像 (120, 70) → 屏幕 (40, 40)，字号 40，墨迹宽约两倍。
        var zoomed = Ink(Layer(400, 200, new Rect(100, 50, 200, 100), text));
        Assert.NotNull(zoomed);
        Assert.InRange(zoomed.Value.Left, 39, 46);
        var ratio = (double)(zoomed.Value.Right - zoomed.Value.Left) / (right - left);
        Assert.InRange(ratio, 1.8, 2.2);
    });

    [Fact]
    public void TextSmallerThanOneDip_IsNotDrawn_NorTextOutsideTheView() => OnSta(() =>
    {
        // 视野 4000 像素宽、层 200 DIP：20 像素的字只有 1 DIP 不到。
        Assert.Null(Ink(Layer(200, 100, new Rect(0, 0, 4000, 2000), new TextAnnotation("OK", 10, 10, 10, Red))));
        // 在视野右下方之外。
        Assert.Null(Ink(Layer(200, 100, new Rect(0, 0, 200, 100), new TextAnnotation("OK", 20, 300, 300, Red))));
        // 在视野左上方之外（左上角超出，整行宽度也到不了视野里）。
        Assert.Null(Ink(Layer(200, 100, new Rect(0, 0, 200, 100), new TextAnnotation("OK", 20, -500, 10, Red))));
    });

    private static AnnotationTextLayer Layer(double width, double height, Rect part, params TextAnnotation[] texts)
    {
        var layer = new AnnotationTextLayer { ImagePart = part, Texts = texts };
        layer.Measure(new Size(width, height));
        layer.Arrange(new Rect(0, 0, width, height));
        layer.UpdateLayout();
        return layer;
    }

    /// <summary>渲染后偏红像素（文字）的包围框；没有时为 null。</summary>
    private static (int Left, int Top, int Right, int Bottom)? Ink(AnnotationTextLayer layer)
    {
        var width = (int)layer.ActualWidth;
        var height = (int)layer.ActualHeight;
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(layer);
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        int left = int.MaxValue, top = int.MaxValue, right = -1, bottom = -1;
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var offset = (y * width + x) * 4;
                if (pixels[offset + 2] < 64 || pixels[offset + 1] > 32 || pixels[offset] > 32) continue;
                left = Math.Min(left, x);
                right = Math.Max(right, x);
                top = Math.Min(top, y);
                bottom = Math.Max(bottom, y);
            }

        return right < 0 ? null : (left, top, right, bottom);
    }

    private static void OnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new AggregateException(failure);
    }
}
