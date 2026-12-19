using Junevy.Imaging.Frame;

namespace Junevy.Imaging.Editing;

/// <summary>
/// 后台操作的不可变输入，通过租约保活原图，无需复制像素。
/// 即使宿主切图并释放原帧，快照帧在本次操作结束前仍然有效。
/// </summary>
public sealed class EditorSnapshot : IDisposable
{
    private int disposed;
    private EditorSnapshot(IImageFrame image, EditorObject[] objects, IEditorMaskSnapshot? mask, EditStamp stamp)
    { Image = image; Objects = Array.AsReadOnly(objects); Mask = mask; Stamp = stamp; }
    public IImageFrame Image { get; }
    public IReadOnlyList<EditorObject> Objects { get; }
    public IEditorMaskSnapshot? Mask { get; }
    public EditStamp Stamp { get; }

    public static EditorSnapshot Capture(IImageFrame source, IEnumerable<EditorObject> objects,
        IMaskEditTarget? target, EditStamp stamp)
    {
        // 只借用一次源帧；后台后续租约从快照帧获取，不再访问可能已释放的宿主原帧。
        IImageFrame? frame = null;
        IEditorMaskSnapshot? mask = null;
        try
        {
            frame = ImageFrameSharing.Share(source);
            mask = target?.CreateEditSnapshot();
            return new EditorSnapshot(frame, objects.ToArray(), mask, stamp);
        }
        catch { mask?.Dispose(); frame?.Dispose(); throw; }
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { Mask?.Dispose(); } finally { Image.Dispose(); }
    }
}
