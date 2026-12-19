namespace Junevy.Imaging.Mask;

/// <summary>Keeps image-mask storage alive while a consumer reads it.</summary>
public interface IImageMaskLease : IDisposable
{
    ReadOnlyMemory<byte> Memory { get; }
}
