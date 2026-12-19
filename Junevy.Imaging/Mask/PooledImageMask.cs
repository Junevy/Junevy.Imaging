using System.Buffers;

namespace Junevy.Imaging.Mask;

/// <summary>
/// Owns a contiguous mask buffer supplied by an <see cref="IMemoryOwner{T}"/>.
/// Disposal retires the mask immediately and returns the buffer only after
/// the final active lease ends.
/// </summary>
public sealed class PooledImageMask : IImageMask
{
    private readonly LeasedMemory storage;

    private PooledImageMask(
        IMemoryOwner<byte> owner,
        int width,
        int height,
        int stride,
        int length)
    {
        storage = new LeasedMemory(owner, length, typeof(PooledImageMask));
        Width = width;
        Height = height;
        Stride = stride;
        Length = length;
    }

    public int Width { get; }

    public int Height { get; }

    public int Stride { get; }

    public int Length { get; }

    public static PooledImageMask Create(
        IMemoryOwner<byte> owner,
        int width,
        int height,
        int stride,
        int length)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfLessThan(stride, width);

        var requiredLength = checked(stride * height);
        if (length != requiredLength || length > owner.Memory.Length)
            throw new ArgumentOutOfRangeException(nameof(length));

        return new PooledImageMask(owner, width, height, stride, length);
    }

    public IImageMaskLease AcquireLease() => storage.Acquire();

    public void Dispose() => storage.Retire();
}
