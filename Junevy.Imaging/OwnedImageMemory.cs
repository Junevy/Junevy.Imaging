using System.Buffers;
using System.Runtime.InteropServices;

namespace Junevy.Imaging;

/// <summary>Exact-size storage for large/low-frequency images. Unlike the shared
/// array pool it neither rounds a 20MB frame to 32MB nor retains it after disposal.
/// Frame/mask leases continue to govern when disposal is allowed.</summary>
public static class OwnedImageMemory
{
    public static IMemoryOwner<byte> Allocate(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        return new HandleMemory(new Allocation(length), length);
    }

    /// <summary>
    /// 把一段 native 像素包成内存 owner：<paramref name="pixels"/> 的寿命就是像素的寿命，
    /// Dispose 释放它；Memory.Pin 期间额外引用句柄，pin 未解除前 native 内存不会被释放。
    /// 接管 <paramref name="pixels"/>；参数无效时不接管，由调用方释放。
    /// </summary>
    public static IMemoryOwner<byte> FromHandle(SafeHandle pixels, int length)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        return new HandleMemory(pixels, length);
    }

    private sealed unsafe class HandleMemory(SafeHandle handle, int length) : MemoryManager<byte>
    {
        public override Span<byte> GetSpan()
        {
            ObjectDisposedException.ThrowIf(handle.IsClosed, this);
            return new Span<byte>((void*)handle.DangerousGetHandle(), length);
        }

        public override MemoryHandle Pin(int elementIndex = 0)
        {
            if ((uint)elementIndex > (uint)length) throw new ArgumentOutOfRangeException(nameof(elementIndex));
            bool added = false;
            handle.DangerousAddRef(ref added);
            return new MemoryHandle((byte*)handle.DangerousGetHandle() + elementIndex, default, this);
        }

        public override void Unpin() => handle.DangerousRelease();
        protected override void Dispose(bool disposing) => handle.Dispose();
    }

    private sealed unsafe class Allocation : SafeHandle
    {
        private readonly int length;
        public Allocation(int length) : base(IntPtr.Zero, true)
        {
            this.length = length;
            // NativeMemory.Alloc 分配失败时自己抛 OutOfMemoryException，不返回 null。
            SetHandle((IntPtr)NativeMemory.Alloc((nuint)length));
            GC.AddMemoryPressure(length);
        }
        public override bool IsInvalid => handle == IntPtr.Zero;
        protected override bool ReleaseHandle()
        {
            NativeMemory.Free((void*)handle);
            GC.RemoveMemoryPressure(length);
            return true;
        }
    }
}
