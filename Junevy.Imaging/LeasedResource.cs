using System.Diagnostics;

namespace Junevy.Imaging;

/// <summary>
/// 租约计数规则的唯一实现：退役（<see cref="Retire"/>）后立即拒绝新租约；
/// 资源在“已退役且没有租约”的那一刻释放，且只释放一次——退役时没有租约则当场释放，
/// 否则由最后一个结束的租约释放。帧、掩膜的像素存储与 HALCON 区域都派生自这里，
/// 派生类只负责说明“资源是什么、怎么释放”。
/// </summary>
/// <remarks>
/// 线程安全：登记、结束租约与退役可以并发。<see cref="ReleaseResource"/> 在锁外调用，
/// 避免在锁内回调外部代码。每个租约必须恰好结束一次（由派生类的租约对象保证）。
/// </remarks>
public abstract class LeasedResource
{
    private readonly object syncRoot = new();
    private int leaseCount;
    private bool retired;

    /// <summary>是否已退役。退役后可能仍有未结束的租约在使用资源。</summary>
    protected bool IsRetired
    {
        get { lock (syncRoot) return retired; }
    }

    /// <summary>退役后的 <see cref="ObjectDisposedException"/> 报告的类型；默认是派生类自己。</summary>
    protected virtual Type DisposedType => GetType();

    /// <summary>
    /// 登记一个租约。返回后直到对应的 <see cref="ReleaseLease"/> 之前资源不会被释放，
    /// 调用方可以在锁外安全读取资源。已退役时抛 <see cref="ObjectDisposedException"/>。
    /// </summary>
    protected void AddLease()
    {
        lock (syncRoot)
        {
            ObjectDisposedException.ThrowIf(retired, DisposedType);
            leaseCount++;
        }
    }

    /// <summary>结束一个租约；它是已退役资源的最后一个租约时释放资源。</summary>
    protected void ReleaseLease()
    {
        bool release;
        lock (syncRoot)
        {
            Debug.Assert(leaseCount > 0, "每个租约只能结束一次。");
            release = --leaseCount == 0 && retired;
        }

        if (release) ReleaseResource();
    }

    /// <summary>退役，幂等；此刻没有租约则当场释放资源。</summary>
    protected void Retire()
    {
        bool release;
        lock (syncRoot)
        {
            if (retired) return;
            retired = true;
            release = leaseCount == 0;
        }

        if (release) ReleaseResource();
    }

    /// <summary>释放资源。基类保证只调用一次，且调用时没有任何租约、也不会再有新租约。</summary>
    protected abstract void ReleaseResource();
}
