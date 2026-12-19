using System.Buffers;
using Junevy.Imaging.Region;

namespace Junevy.Imaging.Frame;

/// <summary>
/// 把处理域（domain）的释放绑定到像素存储：像素 owner 被释放（即最后一个帧租约结束）时，
/// 随之释放 domain。帧只持有 domain 引用，不单独释放它。
/// 这样只要帧租约未结束，像素与 domain 同时有效，借入方取得的 domain 区域不会在 native 调用期间
/// 被释放；派生帧借用源 domain 时也由源租约保证寿命。释放顺序固定为先像素、后 domain。
/// </summary>
public sealed class DomainMemoryOwner : IMemoryOwner<byte>
{
    private IMemoryOwner<byte>? pixels;
    private IRegion? ownedDomain;

    /// <summary>接管 <paramref name="pixels"/> 与 <paramref name="domain"/> 的所有权；构造失败时由调用方释放二者。</summary>
    public DomainMemoryOwner(IMemoryOwner<byte> pixels, IRegion domain)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentNullException.ThrowIfNull(domain);
        this.pixels = pixels;
        ownedDomain = domain;
        Domain = domain;
    }

    /// <summary>被绑定的处理域；帧的 Domain 与之为同一对象。</summary>
    public IRegion Domain { get; }

    public Memory<byte> Memory
        => (pixels ?? throw new ObjectDisposedException(nameof(DomainMemoryOwner))).Memory;

    public void Dispose()
    {
        // 用 Exchange 保证幂等；像素先于 domain 释放，即使像素释放抛出，domain 仍被释放。
        var retiredPixels = Interlocked.Exchange(ref pixels, null);
        var retiredDomain = Interlocked.Exchange(ref ownedDomain, null);
        try { retiredPixels?.Dispose(); }
        finally { retiredDomain?.Dispose(); }
    }
}
