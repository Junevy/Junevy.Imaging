namespace Junevy.Imaging.Frame;

/// <summary>
/// Keeps an image frame's storage alive while a consumer reads it.
/// Consumers must dispose the lease promptly and must not retain its memory
/// after disposal.
/// </summary>
public interface IImageFrameLease : IDisposable
{
    ReadOnlyMemory<byte> Memory { get; }
}
