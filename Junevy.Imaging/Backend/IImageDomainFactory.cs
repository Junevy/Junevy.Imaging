using Junevy.Imaging.Region;

namespace Junevy.Imaging.Backend;

/// <summary>示教快照独立持有本后端的域；跨后端重建只从中立行程创建当前后端的一对象区域。</summary>
public interface IImageDomainFactory
{
    IRegion ShareDomain(IRegion domain);
    ValueTask<IRegion> CreateDomainAsync(ImageRuns runs, CancellationToken token = default);
}
