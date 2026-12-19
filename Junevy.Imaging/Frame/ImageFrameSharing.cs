using System.Buffers;
using System.Runtime.InteropServices;
using Junevy.Imaging.Region;

namespace Junevy.Imaging.Frame;

/// <summary>把源租约转换为独立帧的内存 owner，允许源帧退休后继续取得读取租约。</summary>
public static class ImageFrameSharing
{
    /// <summary>
    /// 派生帧借用源域（D8）：域不复制、不接管，寿命由派生帧握住的源租约保证——源存储在最后一个租约
    /// 结束前不释放，其 domain 也随之有效。图像变量与编辑器快照经此共享，因此同样遵守源域。
    /// </summary>
    public static IImageFrame Share(IImageFrame source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var lease = source.AcquireLease();
        try
        {
            // 只共享像素与域引用；source 必须遵守帧契约，尺寸与域在创建后不变。
            return PooledImageFrame.Create(new LeaseOwner(lease), source.Width, source.Height,
                source.Stride, source.PixelFormat, source.Length, source.Domain);
        }
        catch { lease.Dispose(); throw; }
    }

    /// <summary>
    /// 把调用方已持有的源租约转换为独立帧，接管租约（失败时释放）。源帧此时可能已退休，再向它取租约会失败，
    /// 所以元数据由调用方在取得租约时捕获；域的寿命同样由这份租约保证。
    /// </summary>
    public static IImageFrame FromLease(IImageFrameLease lease, int width, int height, int stride,
        ImagePixelFormat pixelFormat, int length, IRegion? domain)
    {
        ArgumentNullException.ThrowIfNull(lease);
        try
        {
            return PooledImageFrame.Create(new LeaseOwner(lease), width, height, stride, pixelFormat, length, domain);
        }
        catch { lease.Dispose(); throw; }
    }

    /// <summary>
    /// 派生帧以新的处理域替换源域（ReduceDomain 用，D7）：派生帧接管 <paramref name="domain"/>，
    /// 与源租约一起由 <see cref="DomainMemoryOwner"/> 管理。调用方移交 domain 所有权；
    /// 任何失败（含源已释放、域不是恰好一个对象）都会释放 domain，不泄漏。
    /// 唯一的例外是把源帧自己的域传进来：那个域属于源帧，这里拒绝且不释放它
    /// （要沿用源域请用 <see cref="Share(IImageFrame)"/>）。
    /// 域的对象数由帧的创建入口校验（<see cref="PooledImageFrame.Create"/>），这里不重复。
    /// </summary>
    public static IImageFrame Share(IImageFrame source, IRegion domain)
    {
        ArgumentNullException.ThrowIfNull(domain);
        // 接管即负责释放：若接管源帧仍在使用的域，派生帧结束时会把它从源帧脚下释放掉。
        if (ReferenceEquals(source?.Domain, domain))
            throw new ArgumentException("新处理域不能是源帧自己的域；沿用源域请用 Share(source)。", nameof(domain));
        IMemoryOwner<byte>? storage = null;
        try
        {
            ArgumentNullException.ThrowIfNull(source);
            // AcquireLease 失败时尚未形成 storage，domain 由下面的 catch 直接释放。
            storage = new DomainMemoryOwner(new LeaseOwner(source.AcquireLease()), domain);
            var frame = PooledImageFrame.Create(storage, source.Width, source.Height,
                source.Stride, source.PixelFormat, source.Length, domain);
            storage = null; // 所有权移交帧。
            return frame;
        }
        catch
        {
            // storage 存在时一次释放租约与 domain；否则 domain 尚未被接管，直接释放。
            if (storage is null) domain.Dispose();
            else storage.Dispose();
            throw;
        }
    }

    private sealed class LeaseOwner(IImageFrameLease sourceLease) : IMemoryOwner<byte>
    {
        private IImageFrameLease? lease = sourceLease;
        // 仅用于内部只读帧适配，不向消费者暴露可写的源像素别名。
        public Memory<byte> Memory => MemoryMarshal.AsMemory(
            (lease ?? throw new ObjectDisposedException(nameof(LeaseOwner))).Memory);
        public void Dispose() => Interlocked.Exchange(ref lease, null)?.Dispose();
    }
}
