using System.Buffers;
using Junevy.Imaging;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Region;
using IRegion = Junevy.Imaging.Region.IRegion;

namespace Junevy.Imaging.Tests;

/// <summary>
/// 图像处理域的纯托管契约（计划阶段 A）：域寿命绑定像素存储，借用（Share）与接管（Share + domain）
/// 两条派生路径，以及任一失败路径都不泄漏域或租约。
/// </summary>
public sealed class ImageFrameDomainTests
{
    [Fact]
    public void FrameWithoutDomain_ReportsNull_AndFrameWithDomainReportsIt()
    {
        using var plain = PooledImageFrame.Create(OwnedImageMemory.Allocate(4), 2, 2, 2, ImagePixelFormat.Mono8, 4);
        Assert.Null(plain.Domain);

        var region = new TrackingRegion();
        using var withDomain = PooledImageFrame.Create(
            new DomainMemoryOwner(OwnedImageMemory.Allocate(4), region), 2, 2, 2, ImagePixelFormat.Mono8, 4, region);
        Assert.Same(region, withDomain.Domain);
    }

    [Fact]
    public void TakenDomain_IsReleasedOnlyAfterLastLeaseEnds()
    {
        var owner = new TrackingOwner(4);
        var region = new TrackingRegion();
        var frame = PooledImageFrame.Create(new DomainMemoryOwner(owner, region), 2, 2, 2, ImagePixelFormat.Mono8, 4, region);
        var lease = frame.AcquireLease();

        frame.Dispose();
        Assert.False(region.IsDisposed);
        Assert.Equal(0, owner.DisposeCount);

        lease.Dispose();
        Assert.Equal(1, owner.DisposeCount);
        Assert.True(region.IsDisposed);
        Assert.Equal(1, region.DisposeCount);
    }

    [Fact]
    public void StorageRelease_DisposesPixelsBeforeDomain_AndIsIdempotent()
    {
        var order = new List<string>();
        var storage = new DomainMemoryOwner(
            new TrackingOwner(4, () => order.Add("pixels")),
            new TrackingRegion(() => order.Add("domain")));

        storage.Dispose();
        storage.Dispose();

        Assert.Equal(new[] { "pixels", "domain" }, order);
    }

    [Fact]
    public void Share_BorrowsSourceDomain_AndKeepsItAliveUntilDerivedFrameReleases()
    {
        var region = new TrackingRegion();
        var source = PooledImageFrame.Create(
            new DomainMemoryOwner(new TrackingOwner(4), region), 2, 2, 2, ImagePixelFormat.Mono8, 4, region);

        var derived = ImageFrameSharing.Share(source);
        Assert.Same(region, derived.Domain);

        source.Dispose();
        Assert.False(region.IsDisposed);
        Assert.Equal(4, derived.Pixels().Length);

        derived.Dispose();
        Assert.True(region.IsDisposed);
    }

    [Fact]
    public void ShareWithDomain_TakesOverDomain_AndSourceDomainLivesWhileDerivedHoldsLease()
    {
        var sourceDomain = new TrackingRegion();
        var source = PooledImageFrame.Create(
            new DomainMemoryOwner(new TrackingOwner(4), sourceDomain), 2, 2, 2, ImagePixelFormat.Mono8, 4, sourceDomain);
        var domain = new TrackingRegion();

        var derived = ImageFrameSharing.Share(source, domain);
        Assert.Same(domain, derived.Domain);
        Assert.NotSame(sourceDomain, derived.Domain);

        source.Dispose();
        Assert.False(sourceDomain.IsDisposed);
        Assert.False(domain.IsDisposed);

        derived.Dispose();
        Assert.True(sourceDomain.IsDisposed);
        Assert.True(domain.IsDisposed);
    }

    [Fact]
    public void ShareWithDomain_ReleasesDomain_WhenSourceAlreadyRetired()
    {
        var source = PooledImageFrame.Create(OwnedImageMemory.Allocate(4), 2, 2, 2, ImagePixelFormat.Mono8, 4);
        source.Dispose();
        var domain = new TrackingRegion();

        Assert.Throws<ObjectDisposedException>(() => ImageFrameSharing.Share(source, domain));
        Assert.True(domain.IsDisposed);
    }

    [Fact]
    public void ShareWithDomain_ReleasesLeaseAndDomain_WhenFrameCreationFails()
    {
        // Length 与 2×2 不匹配，PooledImageFrame.Create 失败；租约与接管的 domain 都必须归还。
        var source = new LeaseCountingFrame();
        var domain = new TrackingRegion();

        Assert.Throws<ArgumentOutOfRangeException>(() => ImageFrameSharing.Share(source, domain));
        Assert.Equal(1, source.LeaseDisposals);
        Assert.True(domain.IsDisposed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void ShareWithDomain_RejectsDomainThatIsNotExactlyOneObject_AndReleasesLeaseAndDomain(int objectCount)
    {
        // HALCON 的 reduce_domain 遇到多对象区域只取第一个对象：入口拒绝，调用方须先合并为并集。
        // 拒绝发生在建帧时，接管的域与源租约走与其它建帧失败相同的释放路径。
        var owner = new TrackingOwner(4);
        var source = PooledImageFrame.Create(owner, 2, 2, 2, ImagePixelFormat.Mono8, 4);
        var domain = new TrackingRegion(objectCount: objectCount);

        var error = Assert.Throws<ArgumentException>(() => ImageFrameSharing.Share(source, domain));

        Assert.Contains($"实际 {objectCount} 个", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, domain.DisposeCount);
        // 源租约已归还：源帧退役即释放存储（有遗留租约时存储会被留住）。
        source.Dispose();
        Assert.Equal(1, owner.DisposeCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void Create_RejectsDomainThatIsNotExactlyOneObject(int objectCount)
    {
        var domain = new TrackingRegion(objectCount: objectCount);
        var owner = new DomainMemoryOwner(new TrackingOwner(4), domain);

        Assert.Throws<ArgumentException>(() => PooledImageFrame.Create(owner, 2, 2, 2, ImagePixelFormat.Mono8, 4, domain));

        // 建帧失败不接管存储：所有者仍由调用方释放。
        Assert.False(domain.IsDisposed);
        owner.Dispose();
        Assert.True(domain.IsDisposed);
    }

    [Fact]
    public void ShareWithDomain_RejectsTheSourcesOwnDomain_WithoutReleasingIt()
    {
        // 派生帧会接管并最终释放传入的域；传入源帧自己的域等于让派生帧释放源还在用的域。
        var sourceDomain = new TrackingRegion();
        var source = PooledImageFrame.Create(
            new DomainMemoryOwner(new TrackingOwner(4), sourceDomain), 2, 2, 2, ImagePixelFormat.Mono8, 4, sourceDomain);

        Assert.Throws<ArgumentException>(() => ImageFrameSharing.Share(source, sourceDomain));

        Assert.False(sourceDomain.IsDisposed);
        source.Dispose();
        // 没有遗留租约：源帧退役即释放存储与域。
        Assert.True(sourceDomain.IsDisposed);
    }

    [Fact]
    public void Create_RejectsDomainThatStorageDoesNotOwn()
    {
        var owned = new TrackingRegion();
        var owner = new DomainMemoryOwner(new TrackingOwner(4), owned);

        Assert.Throws<ArgumentException>(() => PooledImageFrame.Create(owner, 2, 2, 2, ImagePixelFormat.Mono8, 4, new TrackingRegion()));
        Assert.Throws<ArgumentException>(() => PooledImageFrame.Create(owner, 2, 2, 2, ImagePixelFormat.Mono8, 4));
        Assert.False(owned.IsDisposed);
        owner.Dispose();
        Assert.True(owned.IsDisposed);
    }

    private sealed class TrackingOwner(int length, Action? onDispose = null) : IMemoryOwner<byte>
    {
        private byte[]? buffer = new byte[length];

        public int DisposeCount { get; private set; }

        public Memory<byte> Memory => buffer ?? throw new ObjectDisposedException(nameof(TrackingOwner));

        public void Dispose()
        {
            DisposeCount++;
            buffer = null;
            onDispose?.Invoke();
        }
    }

    private sealed class TrackingRegion(Action? onDispose = null, int objectCount = 1) : IRegion
    {
        public int DisposeCount { get; private set; }

        public bool IsDisposed => DisposeCount > 0;

        public int ObjectCount => objectCount;

        public IReadOnlyList<RegionObjectSummary> Objects => [new(4, 0, 0)];

        public double Area => 4;

        public double CenterX => 0;

        public double CenterY => 0;

        public bool IsEmpty => false;

        public RegionBounds Bounds => RegionBounds.Empty;

        public ValueTask<ImageRuns> ReadRunsAsync(int objectIndex, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ImageRuns.Empty);

        public ValueTask<ImageRuns> ReadUnionRunsAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ImageRuns.Empty);

        public void Dispose()
        {
            DisposeCount++;
            onDispose?.Invoke();
        }
    }

    private sealed class LeaseCountingFrame : IImageFrame
    {
        public int LeaseDisposals { get; private set; }

        public int Width => 2;

        public int Height => 2;

        public int Stride => 2;

        public ImagePixelFormat PixelFormat => ImagePixelFormat.Mono8;

        // 故意与 2×2 不一致，使 Create 在接管前失败。
        public int Length => 99;


        public IRegion? Domain => null;

        public IImageFrameLease AcquireLease() => new Lease(this);

        public void Dispose()
        {
        }

        private sealed class Lease(LeaseCountingFrame frame) : IImageFrameLease
        {
            public ReadOnlyMemory<byte> Memory => new byte[4];

            public void Dispose() => frame.LeaseDisposals++;
        }
    }
}
