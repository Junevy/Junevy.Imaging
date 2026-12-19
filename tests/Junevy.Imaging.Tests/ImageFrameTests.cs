using Junevy.Imaging.Frame;
using System.Buffers;
using System.Runtime.InteropServices;

namespace Junevy.Imaging.Tests;

public sealed class ImageFrameTests
{
    [Fact]
    public void Create_ValidatesDimensionsStrideAndLength()
    {
        using var owner = new TrackingMemoryOwner(16);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PooledImageFrame.Create(owner, 0, 2, 2, ImagePixelFormat.Mono8, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PooledImageFrame.Create(owner, 2, 2, 1, ImagePixelFormat.Mono8, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PooledImageFrame.Create(owner, 2, 2, 2, ImagePixelFormat.Mono8, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PooledImageFrame.Create(owner, 2, 2, 2, ImagePixelFormat.Mono8, 17));
    }

    [Fact]
    public void Dispose_DefersOwnerReleaseUntilLastLeaseEnds()
    {
        var owner = new TrackingMemoryOwner(8);
        owner.Memory.Span[0] = 42;
        var frame = PooledImageFrame.Create(
            owner,
            width: 4,
            height: 2,
            stride: 4,
            ImagePixelFormat.Mono8,
            length: 8);
        var firstLease = frame.AcquireLease();
        var secondLease = frame.AcquireLease();
        frame.Dispose();

        Assert.False(owner.IsDisposed);
        Assert.Equal((byte)42, firstLease.Memory.Span[0]);
        Assert.Throws<ObjectDisposedException>(() => frame.AcquireLease());

        firstLease.Dispose();
        Assert.False(owner.IsDisposed);

        secondLease.Dispose();
        secondLease.Dispose();
        Assert.True(owner.IsDisposed);
        Assert.Equal(1, owner.DisposeCount);
    }

    [Fact]
    public void EndingEveryLease_BeforeDispose_KeepsTheFrameReadable()
    {
        var owner = new TrackingMemoryOwner(8);
        owner.Memory.Span[0] = 42;
        var frame = PooledImageFrame.Create(owner, 4, 2, 4, ImagePixelFormat.Mono8, 8);

        frame.AcquireLease().Dispose();

        Assert.False(owner.IsDisposed);
        Assert.Equal((byte)42, frame.Pixels().Span[0]);
        using (var again = frame.AcquireLease())
            Assert.Equal((byte)42, again.Memory.Span[0]);

        frame.Dispose();
        Assert.Equal(1, owner.DisposeCount);
    }

    [Fact]
    public void ContourFromCoordinates_MapsRowsToYAndColumnsToX_AndRejectsBadInput()
    {
        var contour = ImageContour.FromCoordinates([10.0, 20.0], [1.5, 2.5]);

        Assert.Equal([(1.5, 10.0), (2.5, 20.0)], contour.Points);
        Assert.Throws<ArgumentException>(() => ImageContour.FromCoordinates([1.0], [1.0, 2.0]));
        Assert.Throws<ArgumentException>(() => ImageContour.FromCoordinates([double.NaN], [1.0]));
        Assert.Throws<ArgumentException>(() => new ImageContour([(1.0, double.PositiveInfinity)]));
    }

    [Theory]
    [InlineData(ImagePixelFormat.Mono8, 4, 2, 4, 8, true)]
    [InlineData(ImagePixelFormat.Mono8, 4, 2, 6, 12, false)]
    [InlineData(ImagePixelFormat.Rgb24, 4, 2, 12, 24, false)]
    public void ValidateMono8Image_AcceptsOnlyTightMono8(ImagePixelFormat format, int width, int height, int stride, int length, bool valid)
    {
        using var frame = PooledImageFrame.Create(new TrackingMemoryOwner(length), width, height, stride, format, length);

        Assert.Equal(valid, ImageFrameTools.ValidateMono8Image(frame, out var error));
        Assert.Equal(valid, string.IsNullOrEmpty(error));
    }

    [Theory]
    [InlineData(ImagePixelFormat.Rgb24, 4, 2, 12, 24, true)]
    [InlineData(ImagePixelFormat.Bgr24, 4, 2, 12, 24, true)]
    [InlineData(ImagePixelFormat.Bgr24, 4, 2, 13, 26, false)]
    [InlineData(ImagePixelFormat.Mono8, 4, 2, 4, 8, false)]
    public void ValidateRgbImage_AcceptsOnlyTightThreeChannelFrames(ImagePixelFormat format, int width, int height, int stride, int length, bool valid)
    {
        using var frame = PooledImageFrame.Create(new TrackingMemoryOwner(length), width, height, stride, format, length);

        Assert.Equal(valid, ImageFrameTools.ValidateRgbImage(frame, out var error));
        Assert.Equal(valid, string.IsNullOrEmpty(error));
    }

    [Fact]
    public void MetadataAndVisibleMemoryMatchRequestedFrame()
    {
        var owner = new TrackingMemoryOwner(32);
        using var frame = PooledImageFrame.Create(
            owner,
            width: 4,
            height: 3,
            stride: 8,
            ImagePixelFormat.Mono16,
            length: 24);

        Assert.Equal(4, frame.Width);
        Assert.Equal(3, frame.Height);
        Assert.Equal(8, frame.Stride);
        Assert.Equal(24, frame.Length);
        Assert.Equal(ImagePixelFormat.Mono16, frame.PixelFormat);
        Assert.Equal(24, frame.Pixels().Length);
    }

    [Fact]
    public void CopyPixels_Mono8WithRowPadding_CopiesTightlyAndDropsPadding()
    {
        // 每行 3 个有效像素 + 2 个 0xEE 填充字节；填充若被拷进输出，长度与内容都会对不上。
        var source = new byte[] { 1, 2, 3, 0xEE, 0xEE, 4, 5, 6, 0xEE, 0xEE };
        using var frame = WithUnmanaged(source, ptr => ImageFrameTools.CopyPixels(ptr, 3, 2, 5, ImagePixelFormat.Mono8));

        Assert.Equal(3, frame.Stride);
        Assert.Equal(6, frame.Length);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6 }, frame.Pixels().ToArray());
    }

    [Fact]
    public void CopyPixels_Rgb24WithRowPadding_KeepsChannelOrderTight()
    {
        // 每行 2 个像素（6 字节）+ 1 字节填充；Stride 应为 6，三通道顺序保持。
        var source = new byte[] { 10, 11, 12, 13, 14, 15, 0xEE, 20, 21, 22, 23, 24, 25, 0xEE };
        using var frame = WithUnmanaged(source, ptr => ImageFrameTools.CopyPixels(ptr, 2, 2, 7, ImagePixelFormat.Rgb24));

        Assert.Equal(6, frame.Stride);
        Assert.Equal(12, frame.Length);
        Assert.Equal(
            new byte[] { 10, 11, 12, 13, 14, 15, 20, 21, 22, 23, 24, 25 },
            frame.Pixels().ToArray());
    }

    [Fact]
    public void CopyMono8_ContiguousSource_IsCopiedUnchanged()
    {
        var source = new byte[] { 9, 8, 7, 6 };
        using var frame = WithUnmanaged(source, ptr => ImageFrameTools.CopyMono8(ptr, 2, 2));

        Assert.Equal(2, frame.Stride);
        Assert.Equal(source, frame.Pixels().ToArray());
    }

    [Fact]
    public void CopyPixels_RejectsSourceStrideShorterThanOneRow()
    {
        var ptr = Marshal.AllocHGlobal(16);
        try
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                ImageFrameTools.CopyPixels(ptr, 3, 2, 2, ImagePixelFormat.Mono8));
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    /// <summary>把托管字节复制到非托管缓冲，模拟厂商帧的像素指针；复制返回后释放缓冲。</summary>
    private static IImageFrame WithUnmanaged(byte[] bytes, Func<IntPtr, IImageFrame> copy)
    {
        var ptr = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            return copy(ptr);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private sealed class TrackingMemoryOwner : IMemoryOwner<byte>
    {
        private byte[]? buffer;

        public TrackingMemoryOwner(int length)
        {
            buffer = new byte[length];
        }

        public int DisposeCount { get; private set; }

        public bool IsDisposed => buffer is null;

        public Memory<byte> Memory
            => buffer ?? throw new ObjectDisposedException(nameof(TrackingMemoryOwner));

        public void Dispose()
        {
            DisposeCount++;
            buffer = null;
        }
    }
}
