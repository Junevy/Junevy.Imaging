namespace Junevy.Imaging.Mask;

/// <summary>
/// Read-only, single-channel image mask. Zero excludes a pixel and any
/// non-zero value includes it. The owner is retired through Dispose while
/// consumers keep the storage alive with leases. 像素只能经租约读取。
/// </summary>
public interface IImageMask : IDisposable
{
    int Width { get; }

    int Height { get; }

    int Stride { get; }

    int Length { get; }

    IImageMaskLease AcquireLease();
}
