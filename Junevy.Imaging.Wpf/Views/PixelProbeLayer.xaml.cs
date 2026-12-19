using System.Buffers.Binary;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Junevy.Imaging.Frame;

namespace Junevy.Imaging.Wpf.Views;

/// <summary>只在 UI 线程短借当前场景的帧，鼠标静止时也随预览换帧刷新。</summary>
internal partial class PixelProbeLayer : Canvas
{
    private readonly ImageSceneView view;
    private Window? window;
    public static readonly DependencyProperty PointerProperty =
        DependencyProperty.Register(nameof(Pointer), typeof(Point), typeof(PixelProbeLayer));

    public Point Pointer
    {
        get => (Point)GetValue(PointerProperty);
        private set => SetValue(PointerProperty, value);
    }

    internal PixelProbeLayer(ImageSceneView view)
    {
        InitializeComponent();
        this.view = view;
        Label.SetBinding(Border.BackgroundProperty, new Binding(nameof(ImageSceneView.ProbeBackground)) { Source = view });
        Label.SetBinding(Border.BorderBrushProperty, new Binding(nameof(ImageSceneView.ProbeBorderBrush)) { Source = view });
        ValueText.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(ImageSceneView.ProbeForeground)) { Source = view });
        Loaded += OnLoaded;
        Unloaded += (_, _) => Detach();
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        Detach();
        window = Window.GetWindow(view);
        if (window is null) return;
        window.PreviewKeyDown += OnKey;
        window.PreviewKeyUp += OnKey;
        window.Deactivated += HideLabel;
        view.MouseMove += OnMove;
        view.MouseLeave += HideLabel;
        view.ViewportChanged += OnViewportChanged;
        Refresh();
    }

    internal void Detach()
    {
        if (window is null) return;
        window.PreviewKeyDown -= OnKey;
        window.PreviewKeyUp -= OnKey;
        window.Deactivated -= HideLabel;
        view.MouseMove -= OnMove;
        view.MouseLeave -= HideLabel;
        view.ViewportChanged -= OnViewportChanged;
        window = null;
        Label.Visibility = Visibility.Collapsed;
    }

    private void HideLabel(object? sender, EventArgs args) => Label.Visibility = Visibility.Collapsed;
    private void OnMove(object sender, MouseEventArgs args) => Refresh();
    private void OnViewportChanged(object? sender, EventArgs args) => Refresh();
    private void OnKey(object sender, KeyEventArgs args)
    {
        if (!args.IsRepeat && args.Key is Key.LeftCtrl or Key.RightCtrl) Refresh();
    }

    internal void Refresh()
    {
        if (window?.IsActive == true && view.IsMouseOver && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            var position = Mouse.GetPosition(view);
            if (view.TryWindowToImage(position, out var column, out var row)
                && TryDescribePixel(view.Scene?.Image, row, column, view.PixelProbeFormatter, out var text))
            {
                Pointer = position;
                ValueText.Text = text;
                Label.Visibility = Visibility.Visible;
                return;
            }
        }
        Label.Visibility = Visibility.Collapsed;
    }

    internal static bool TrySamplePixel(IImageFrame? frame, double row, double column, out PixelProbeSample sample)
    {
        sample = default;
        if (frame is null) return false;

        if (!(row >= 0 && column >= 0)) return false;
        var pixelRow = (int)Math.Floor(row);
        var pixelColumn = (int)Math.Floor(column);
        if (pixelRow < 0 || pixelColumn < 0 || pixelRow >= frame.Height || pixelColumn >= frame.Width) return false;

        try
        {
            using var lease = frame.AcquireLease();
            var pixels = lease.Memory.Span;
            var bytesPerPixel = frame.PixelFormat.BytesPerPixel();
            var offset = (pixelRow * frame.Stride) + (pixelColumn * bytesPerPixel);
            if (offset < 0 || offset + bytesPerPixel > pixels.Length) return false;

            sample = frame.PixelFormat switch
            {
                ImagePixelFormat.Mono8 => new PixelProbeSample(pixelColumn, pixelRow, frame.PixelFormat, pixels[offset], 0, 0),
                ImagePixelFormat.Mono16 => new PixelProbeSample(pixelColumn, pixelRow, frame.PixelFormat, BinaryPrimitives.ReadUInt16LittleEndian(pixels[offset..]), 0, 0),
                ImagePixelFormat.Rgb24 => new PixelProbeSample(pixelColumn, pixelRow, frame.PixelFormat, pixels[offset], pixels[offset + 1], pixels[offset + 2]),
                _ => new PixelProbeSample(pixelColumn, pixelRow, frame.PixelFormat, pixels[offset + 2], pixels[offset + 1], pixels[offset]),
            };
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    internal static bool TryDescribePixel(
        IImageFrame? frame,
        double row,
        double column,
        Func<PixelProbeSample, string>? formatter,
        out string text)
    {
        if (!TrySamplePixel(frame, row, column, out var sample))
        {
            text = string.Empty;
            return false;
        }

        text = (formatter ?? PixelProbeSample.FormatDefault)(sample);
        return true;
    }
}
