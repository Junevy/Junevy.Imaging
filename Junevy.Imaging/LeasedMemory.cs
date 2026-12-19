using System.Buffers;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Mask;

namespace Junevy.Imaging;

/// <summary>
/// 帧与掩膜共用的租约计数像素存储：租约规则见 <see cref="LeasedResource"/>，这里只说明资源是
/// 一个 <see cref="IMemoryOwner{T}"/>，释放即 Dispose 它。
/// <see cref="PooledImageFrame"/> 与 <see cref="PooledImageMask"/> 只负责校验尺寸。
/// </summary>
internal sealed class LeasedMemory : LeasedResource
{
    // 构造时取一次：owner 未释放前这段内存一直有效，租约直接复用，不必每次再问 owner。
    private readonly ReadOnlyMemory<byte> memory;
    private readonly Type holder;
    private IMemoryOwner<byte>? owner;

    public LeasedMemory(IMemoryOwner<byte> owner, int length, Type holder)
    {
        this.owner = owner;
        this.holder = holder;
        memory = owner.Memory[..length];
    }

    // 退役后抛出的 ObjectDisposedException 报持有者（帧或掩膜）的类型，而不是这个内部类。
    protected override Type DisposedType => holder;

    public Lease Acquire()
    {
        AddLease();
        return new Lease(this, memory);
    }

    public new void Retire() => base.Retire();

    protected override void ReleaseResource()
    {
        var released = owner;
        owner = null;
        released?.Dispose();
    }

    public sealed class Lease : IImageFrameLease, IImageMaskLease
    {
        private LeasedMemory? storage;

        public Lease(LeasedMemory storage, ReadOnlyMemory<byte> memory)
        {
            this.storage = storage;
            Memory = memory;
        }

        public ReadOnlyMemory<byte> Memory { get; }

        // Exchange 保证重复 Dispose 只结束一次租约。
        public void Dispose()
            => Interlocked.Exchange(ref storage, null)?.ReleaseLease();
    }
}
