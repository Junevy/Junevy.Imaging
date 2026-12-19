using Junevy.Imaging.Annotation;

namespace Junevy.Imaging.Editing;

/// <summary>Image-space geometry, extensible without changing the workflow ROI contract.</summary>
public abstract record EditorGeometry;

/// <summary>样式只用于显示与导出，不参与几何求值。</summary>
public sealed record EditorObject(Guid Id, string Name, EditorGeometry Geometry,
    OverlayStyle? Style = null, bool Enabled = true);

public readonly record struct EditStamp(Guid SessionId, long Revision);
