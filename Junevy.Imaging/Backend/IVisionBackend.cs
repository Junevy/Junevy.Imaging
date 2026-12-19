namespace Junevy.Imaging.Backend;

/// <summary>
/// 视觉后端的当前可用状态快照。
/// </summary>
/// <param name="Name">后端名称（如 "Halcon"、"OpenCv"）；未发现或未配置时为 null。</param>
/// <param name="IsAvailable">后端运行时与授权是否就绪、可执行视觉算法。</param>
/// <param name="UnavailableReason">不可用时的可读原因；可用时为 null。</param>
public readonly record struct VisionBackendState(
    string? Name,
    bool IsAvailable,
    string? UnavailableReason);

/// <summary>
/// 视觉后端运行时扩展契约：由独立部署在 <c>Backends/&lt;目录&gt;/</c> 下的后端程序集实现，
/// 宿主启动时按约定发现并调用 <see cref="Initialize"/>，退出时调用 <see cref="Shutdown"/>。
/// 一次部署仅启用一个后端。
/// </summary>
public interface IVisionBackend
{
    /// <summary>后端稳定标识名称（如 "Halcon"、"OpenCv"）。</summary>
    string Name { get; }

    /// <summary>
    /// 从指定目录读取后端配置并完成运行时初始化与可用性探测（例如原生库与许可证检查）。
    /// 不得因运行时或授权缺失直接崩溃宿主：探测失败应将 <see cref="IsAvailable"/> 置为 false 并填写 <see cref="UnavailableReason"/>。
    /// </summary>
    /// <param name="configDirectory">后端配置文件所在目录（通常为后端程序集所在目录）。</param>
    /// <returns>供宿主写入启动日志的配置与环境摘要。</returns>
    string Initialize(string configDirectory);

    /// <summary>后端是否可用。</summary>
    bool IsAvailable { get; }

    /// <summary>不可用时的具体原因；可用时为 null。</summary>
    string? UnavailableReason { get; }

    /// <summary>释放后端持有的进程级执行池与原生资源；应支持幂等调用。</summary>
    void Shutdown();
}
