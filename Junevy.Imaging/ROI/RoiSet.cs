using System.Collections;

namespace Junevy.Imaging.ROI;

/// <summary>
/// Immutable ROI configuration, not the result of a region boolean operation.
/// Safe to share with compilation snapshots and copied nodes.
/// Consumers union enabled Adopt regions (whole image when none), then subtract enabled Reject regions.
/// No enabled entries means no additional image restriction. If evaluation produces an empty
/// region, it must stay empty: never replace it with RoiSet.Empty or fall back to the whole image.
/// This value owns no native resources.
/// </summary>
public sealed class RoiSet : IReadOnlyList<Roi>
{
    private readonly Roi[] items;
    /// <summary>No configured shapes: use the whole image, not an evaluated empty region.</summary>
    public static RoiSet Empty { get; } = new([]);

    public RoiSet(IEnumerable<Roi> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        items = values.ToArray();
        var ids = new HashSet<Guid>();
        foreach (var roi in items)
        {
            ArgumentNullException.ThrowIfNull(roi);
            if (!ids.Add(roi.Id)) throw new ArgumentException("ROI ID 重复。", nameof(values));
        }
    }

    public int Count => items.Length;
    /// <summary>
    /// True only when no shapes are enabled. This does not evaluate geometry or test whether
    /// the resulting region has pixels; fully cancelling Adopt/Reject shapes return false.
    /// </summary>
    public bool IsUnrestricted => !items.Any(roi => roi.Enabled);
    public Roi this[int index] => items[index];
    public RoiSet Upsert(Roi roi)
    {
        ArgumentNullException.ThrowIfNull(roi);
        return items.Any(item => item.Id == roi.Id)
            ? new(items.Select(item => item.Id == roi.Id ? roi : item))
            : new(items.Append(roi));
    }
    public RoiSet Remove(Guid id) => new(items.Where(item => item.Id != id));
    public IEnumerator<Roi> GetEnumerator() => ((IEnumerable<Roi>)items).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
