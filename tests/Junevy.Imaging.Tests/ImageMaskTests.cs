using Junevy.Imaging.Geometry;
using Junevy.Imaging.Mask;
using System.Buffers;

namespace Junevy.Imaging.Tests;

public sealed class ImageMaskTests
{
    [Fact]
    public void Create_RejectsInvalidDimensionsStrideAndLength()
    {
        using var owner = new TrackingMemoryOwner(16);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PooledImageMask.Create(owner, width: 0, height: 2, stride: 2, length: 4));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PooledImageMask.Create(owner, width: 2, height: 0, stride: 2, length: 4));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PooledImageMask.Create(owner, width: 3, height: 2, stride: 2, length: 4));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PooledImageMask.Create(owner, width: 2, height: 2, stride: 2, length: 3));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PooledImageMask.Create(owner, width: 2, height: 2, stride: 2, length: 17));
    }

    [Fact]
    public void Dispose_DefersOwnerReleaseUntilFinalLeaseEnds()
    {
        var owner = new TrackingMemoryOwner(8);
        owner.Memory.Span[0] = 255;
        var mask = PooledImageMask.Create(owner, width: 4, height: 2, stride: 4, length: 8);
        var first = mask.AcquireLease();
        var second = mask.AcquireLease();

        mask.Dispose();

        Assert.False(owner.IsDisposed);
        Assert.Equal((byte)255, first.Memory.Span[0]);
        Assert.Throws<ObjectDisposedException>(() => mask.AcquireLease());
        Assert.Throws<ObjectDisposedException>(() => _ = mask.Pixels());

        first.Dispose();
        Assert.False(owner.IsDisposed);

        second.Dispose();
        second.Dispose();
        Assert.True(owner.IsDisposed);
        Assert.Equal(1, owner.DisposeCount);
    }

    [Fact]
    public void EndingEveryLease_BeforeDispose_KeepsTheMaskReadable()
    {
        var owner = new TrackingMemoryOwner(8);
        owner.Memory.Span[0] = 255;
        var mask = PooledImageMask.Create(owner, width: 4, height: 2, stride: 4, length: 8);

        mask.AcquireLease().Dispose();

        Assert.False(owner.IsDisposed);
        Assert.Equal((byte)255, mask.Pixels().Span[0]);
        using (var again = mask.AcquireLease())
            Assert.Equal((byte)255, again.Memory.Span[0]);

        mask.Dispose();
        Assert.Equal(1, owner.DisposeCount);
    }

    [Fact]
    public void MetadataAndVisibleMemoryMatchRequestedMask()
    {
        var owner = new TrackingMemoryOwner(32);
        using var mask = PooledImageMask.Create(
            owner,
            width: 4,
            height: 3,
            stride: 6,
            length: 18);

        Assert.Equal(4, mask.Width);
        Assert.Equal(3, mask.Height);
        Assert.Equal(6, mask.Stride);
        Assert.Equal(18, mask.Length);
        Assert.Equal(18, mask.Pixels().Length);
    }

    [Fact]
    public void AffineTransform2D_IsAnImmutableSixCoefficientValue()
    {
        var first = new AffineTransform2D(
            Sx: 1.25,
            Shy: 0.1,
            Shx: -0.2,
            Sy: 0.75,
            Tx: 12.5,
            Ty: -3.25);
        var same = new AffineTransform2D(1.25, 0.1, -0.2, 0.75, 12.5, -3.25);

        Assert.Equal(same, first);
        Assert.Equal(1.25, first.Sx);
        Assert.Equal(0.1, first.Shy);
        Assert.Equal(-0.2, first.Shx);
        Assert.Equal(0.75, first.Sy);
        Assert.Equal(12.5, first.Tx);
        Assert.Equal(-3.25, first.Ty);
        Assert.False(typeof(IDisposable).IsAssignableFrom(typeof(AffineTransform2D)));
    }

    private sealed class TrackingMemoryOwner : IMemoryOwner<byte>
    {
        private byte[]? buffer;

        public TrackingMemoryOwner(int length) => buffer = new byte[length];

        public int DisposeCount { get; private set; }

        public bool IsDisposed => buffer is null;

        public Memory<byte> Memory
            => buffer ?? throw new ObjectDisposedException(nameof(TrackingMemoryOwner));

        public void Dispose()
        {
            if (buffer is null)
                return;

            DisposeCount++;
            buffer = null;
        }
    }
}
