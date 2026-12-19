namespace Junevy.Imaging.Backend;

/// <summary>
/// 视觉后端运行时的静态持有点：宿主启动早期经 <see cref="Configure"/> 或 <see cref="ConfigureUnavailable"/> 配置一次，
/// 之后供引擎与算法目录读取可用状态；退出时由宿主调用 <see cref="Shutdown"/>。
/// </summary>
public static class VisionBackendRuntime
{
    private sealed class Holder
    {
        public Holder(IVisionBackend backend)
        {
            Backend = backend;
        }

        public Holder(VisionBackendState unavailableState)
        {
            UnavailableState = unavailableState;
        }

        public IVisionBackend? Backend { get; }
        public VisionBackendState? UnavailableState { get; }
    }

    private static readonly VisionBackendState UnconfiguredState =
        new(null, false, "视觉后端未初始化。");

    // Configure/ConfigureUnavailable 在宿主启动单点调用，Shutdown/Reset 在退出或测试清理调用；
    // 用 Interlocked 保证 configure-once 语义与线程可见性。
    private static Holder? holder;

    /// <summary>当前已配置的视觉后端实例；未配置或配置为不可用时为 null。</summary>
    public static IVisionBackend? Current => Volatile.Read(ref holder)?.Backend;

    /// <summary>当前视觉后端的可用状态快照；未配置时返回不可用状态。</summary>
    public static VisionBackendState State
    {
        get
        {
            var current = Volatile.Read(ref holder);
            if (current is null)
            {
                return UnconfiguredState;
            }

            if (current.Backend is { } backend)
            {
                return new VisionBackendState(backend.Name, backend.IsAvailable, backend.UnavailableReason);
            }

            return current.UnavailableState ?? UnconfiguredState;
        }
    }

    /// <summary>配置唯一的视觉后端实例；重复配置视为启动组合根错误，抛异常暴露。</summary>
    public static void Configure(IVisionBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (Interlocked.CompareExchange(ref holder, new Holder(backend), null) is not null)
        {
            throw new InvalidOperationException(
                "VisionBackendRuntime 已配置，不允许重复 Configure（如需替换请先 Reset 或 Shutdown）。");
        }
    }

    /// <summary>
    /// 在未发现后端、发现多个后端或后端初始化异常时记录不可用状态，使宿主其余非视觉功能照常运行。
    /// 重复配置视为组合根错误并抛异常。
    /// </summary>
    public static void ConfigureUnavailable(string? name, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var state = new VisionBackendState(string.IsNullOrWhiteSpace(name) ? null : name, false, reason);
        if (Interlocked.CompareExchange(ref holder, new Holder(state), null) is not null)
        {
            throw new InvalidOperationException(
                "VisionBackendRuntime 已配置，不允许重复 ConfigureUnavailable（如需替换请先 Reset 或 Shutdown）。");
        }
    }

    /// <summary>关闭当前已配置的视觉后端并清空持有点；幂等，供宿主退出时调用。</summary>
    public static void Shutdown()
    {
        var previous = Interlocked.Exchange(ref holder, null);
        previous?.Backend?.Shutdown();
    }

    /// <summary>仅供测试清理静态持有点（不调用 Shutdown）；运行期不得调用。</summary>
    public static void Reset() => Interlocked.Exchange(ref holder, null);
}
