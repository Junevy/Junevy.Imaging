namespace Junevy.Imaging.Editing;

/// <summary>A live editing target owned by one session. Labels, bit depth and
/// storage are implementation details. Painting must participate in History;
/// no native handles or WPF objects cross this boundary.</summary>
public interface IMaskEditTarget : IDisposable
{
    int Width { get; }
    int Height { get; }
    EditHistory History { get; }
    bool IsStrokeActive { get; }
    event EventHandler<MaskChangedEventArgs>? MaskChanged;
    void BeginStroke(double x, double y, int size, BrushMode mode);
    void ContinueStroke(double x, double y);
    bool EndStroke();
    void CancelStroke();
    bool Clear();
    IEditorMaskSnapshot CreateEditSnapshot();
    /// <summary>Returns an ARGB display sample, not a training label value.</summary>
    uint GetDisplayColor(int x, int y);
}

/// <summary>Snapshot implementations own immutable task-specific data (binary,
/// label raster, sparse instances). Backends consume their supported typed snapshot.</summary>
public interface IEditorMaskSnapshot : IDisposable
{
    int Width { get; }
    int Height { get; }
}

public sealed class BinaryMaskSnapshot(Junevy.Imaging.Mask.IImageMask mask) : IEditorMaskSnapshot
{
    public Junevy.Imaging.Mask.IImageMask Mask { get; } = mask;
    public int Width => Mask.Width;
    public int Height => Mask.Height;
    public void Dispose() => Mask.Dispose();
}
