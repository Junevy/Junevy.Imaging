namespace Junevy.Imaging.Editing;

/// <summary>Image-space geometry, extensible without changing the workflow ROI contract.</summary>
public abstract record EditorGeometry;

/// <summary>Display/edit identity only. Class/instance IDs and algorithm purposes
/// belong to the host document, keyed by Id, not to the graphics layer.
/// <paramref name="FillArgb"/> 为 0 时保持透明（仅边框，普通 ROI）；非 0 时以半透明填充内部（用于区分区域绘制）。</summary>
public sealed record EditorObject(Guid Id, string Name, EditorGeometry Geometry,
    uint ColorArgb = 0xFF00FF00, bool Enabled = true, uint FillArgb = 0);

public readonly record struct EditStamp(Guid SessionId, long Revision);
