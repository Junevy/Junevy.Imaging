using System.Buffers;
using Junevy.Imaging.Region;

namespace Junevy.Imaging.Frame;

/// <summary>
/// Owns a contiguous image buffer supplied by an <see cref="IMemoryOwner{T}"/>.
/// Disposal retires the frame immediately and returns the buffer after the
/// final active lease ends. The optional domain is only referenced here; its
/// lifetime is governed by the storage owner (see <see cref="DomainMemoryOwner"/>).
/// </summary>
public sealed class PooledImageFrame : IImageFrame
{
    private readonly LeasedMemory storage;

    private PooledImageFrame(
        IMemoryOwner<byte> owner,
        int width,
        int height,
        int stride,
        ImagePixelFormat pixelFormat,
        int length,
        IRegion? domain)
    {
        storage = new LeasedMemory(owner, length, typeof(PooledImageFrame));
        Width = width;
        Height = height;
        Stride = stride;
        PixelFormat = pixelFormat;
        Length = length;
        Domain = domain;
    }

    public int Width { get; }

    public int Height { get; }

    public int Stride { get; }

    public ImagePixelFormat PixelFormat { get; }

    public int Length { get; }

    /// <summary>处理范围；创建后不可变。仅保存引用，释放由存储 owner 在最后一个租约结束时完成。</summary>
    public IRegion? Domain { get; }

    /// <param name="domain">
    /// 处理范围，null 为整图；非 null 时必须恰好是一个区域对象（<see cref="IRegion.ObjectCount"/> 为 1，空区域也是一个对象）。
    /// 若 <paramref name="owner"/> 是 <see cref="DomainMemoryOwner"/>，
    /// 其持有的 domain 必须与此处为同一对象（域与像素同寿命，由 owner 释放）；
    /// 否则 owner 不得持有域。借用源域的派生帧（<see cref="ImageFrameSharing.Share(IImageFrame)"/>）属于后者。
    /// </param>
    /// <exception cref="ArgumentException">域的对象数不是 1，或域与存储所有者持有的不是同一对象。</exception>
    public static PooledImageFrame Create(
        IMemoryOwner<byte> owner,
        int width,
        int height,
        int stride,
        ImagePixelFormat pixelFormat,
        int length,
        IRegion? domain = null)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        var minimumStride = checked(width * pixelFormat.BytesPerPixel());
        ArgumentOutOfRangeException.ThrowIfLessThan(stride, minimumStride);

        var requiredLength = checked(stride * height);
        if (length != requiredLength || length > owner.Memory.Length)
            throw new ArgumentOutOfRangeException(nameof(length));
        // "域恰好一个对象"是帧契约（见 IImageFrame.Domain），统一在构造入口校验：Share(source, domain)、
        // HalconImageFrame.TakeOwnership、FromLease 都经这里建帧，一处检查覆盖全部产出方，不在各入口重复。
        // 基础层不引用 HALCON，无法代为合并多对象域，只能拒绝：HALCON 的 reduce_domain 遇到多对象区域
        // 静默只取第一个对象，放行就会让下游只处理一部分范围而不报错。
        if (domain is { ObjectCount: not 1 })
            throw new ArgumentException($"处理域必须恰好是一个区域对象，实际 {domain.ObjectCount} 个；多个对象请先合并为并集。", nameof(domain));
        if (owner is DomainMemoryOwner owned && !ReferenceEquals(owned.Domain, domain))
            throw new ArgumentException("存储所有者持有的域必须与帧的域是同一对象。", nameof(domain));

        return new PooledImageFrame(
            owner,
            width,
            height,
            stride,
            pixelFormat,
            length,
            domain);
    }

    public IImageFrameLease AcquireLease() => storage.Acquire();

    public void Dispose() => storage.Retire();
}
