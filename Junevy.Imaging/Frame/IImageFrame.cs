using Junevy.Imaging.Region;

namespace Junevy.Imaging.Frame;

/// <summary>
/// A read-only, full-resolution workflow image. The creator or workflow
/// result store owns the frame; consumers borrow storage through a lease.
/// 像素只能经 <see cref="AcquireLease"/> 读取：租约让存储在读完之前不被释放，没有不计租约的读取入口。
/// </summary>
/// <remarks>
/// <see cref="Domain"/> 是图像的处理范围（可由任意视觉后端的 <see cref="IRegion"/> 表示，各后端借用时负责零拷贝借用或按行程导入）。
/// 一帧恰好一个 domain，创建后不可变；
/// 任何改变 domain 的操作都产出新帧，旧帧及其 domain 不受影响。domain 的寿命绑定像素存储
/// （见 <see cref="DomainMemoryOwner"/>），帧本身不单独释放它：读取 Domain 并借用其区域前，
/// 调用方须已持有帧租约，否则存储可能已在别处结束。
/// <para>
/// 这个 domain 恰好是<b>一个区域对象</b>（<see cref="IRegion.ObjectCount"/> 为 1，空区域也是一个对象），
/// 不是对象集合：产出方要用多个对象划定范围时先合并为并集（域缩减节点即如此）；帧在创建时校验，不满足就拒绝。
/// </para>
/// </remarks>
public interface IImageFrame : IDisposable
{
    int Width { get; }

    int Height { get; }

    int Stride { get; }

    ImagePixelFormat PixelFormat { get; }

    int Length { get; }

    /// <summary>处理范围；null 表示整图。</summary>
    IRegion? Domain { get; }

    IImageFrameLease AcquireLease();
}
