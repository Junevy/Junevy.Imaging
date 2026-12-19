namespace Junevy.Imaging.ROI;

/// <summary>Immutable image-space ROI. X is column, Y is row; units are full-resolution pixels.</summary>
public sealed record Roi
{
    public Roi(Guid id, string name, RoiGeometry geometry,
        RoiPurpose purpose = RoiPurpose.Adopt, bool enabled = true)
    {
        if (id == Guid.Empty) throw new ArgumentException("ROI ID 不能为空。", nameof(id));
        ArgumentNullException.ThrowIfNull(geometry);
        if (!Enum.IsDefined(purpose)) throw new ArgumentOutOfRangeException(nameof(purpose));
        Id = id;
        Name = name ?? throw new ArgumentNullException(nameof(name));
        Geometry = geometry;
        Purpose = purpose;
        Enabled = enabled;
    }

    public Guid Id { get; }
    public string Name { get; }
    public RoiGeometry Geometry { get; }
    public RoiPurpose Purpose { get; }
    public bool Enabled { get; }
}

public enum RoiPurpose { Adopt = 1, Reject = 2 }

[Flags]
public enum RoiShape
{
    None = 0,
    Rectangle1 = 1,
    Rectangle2 = 2,
    Circle = 4,
    Polygon = 8,
    Custom = 16,
    All = Rectangle1 | Rectangle2 | Circle | Polygon | Custom
}