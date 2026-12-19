namespace Junevy.Imaging.Editing;

/// <summary>可撤销的编辑增量，同时申报字节与像素成本以限制历史内存。</summary>
public interface IEditAction
{
    long ByteCount { get; }
    long ChangedPixels => 0;
    void Undo();
    void Redo();
}

/// <summary>
/// UI 单一所有者的几何、笔刷和元数据撤销历史，只保存增量，不保存整图快照。
/// 预算淘汰旧操作，但至少保留最后一步；单次操作超过预算时仍可撤销。
/// 预算只在这里决定；每步成本在记录时读取一次，撤销栈的总量随进出累加，不每次重新求和。
/// </summary>
public sealed class EditHistory
{
    private readonly int maxOperations;
    private readonly long maxBytes, maxPixels;
    // 撤销栈要从两端取：新操作压在尾部，预算淘汰从头部开始。
    private readonly LinkedList<Entry> undo = [];
    private readonly Stack<Entry> redo = [];
    private long undoBytes, undoPixels;

    public EditHistory(int maxOperations = 100, long maxBytes = 32 * 1024 * 1024, long maxPixels = 2_000_000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxOperations);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxPixels);
        this.maxOperations = maxOperations;
        this.maxBytes = maxBytes;
        this.maxPixels = maxPixels;
    }

    public bool CanUndo => undo.Count != 0;
    public bool CanRedo => redo.Count != 0;
    public event EventHandler? Changed;

    /// <summary>执行操作并记入历史。</summary>
    public void Execute(IEditAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        action.Redo();
        RecordApplied(action);
    }

    /// <summary>记录一个已经生效的操作（如刚结束的笔画）；重做栈随之作废。</summary>
    public void RecordApplied(IEditAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        redo.Clear();
        Push(new Entry(action, action.ByteCount, action.ChangedPixels));
        while (undo.Count > 1 && IsOverBudget)
            Remove(undo.First!);
        RaiseChanged();
    }

    public bool Undo()
    {
        if (undo.Last is not { } last) return false;
        last.Value.Action.Undo();
        Remove(last);
        redo.Push(last.Value);
        RaiseChanged();
        return true;
    }

    public bool Redo()
    {
        if (!redo.TryPeek(out var entry)) return false;
        // 先执行、成功后才出栈：操作抛出时它仍留在重做栈里。
        entry.Action.Redo();
        redo.Pop();
        Push(entry);
        RaiseChanged();
        return true;
    }

    public void Clear()
    {
        undo.Clear();
        redo.Clear();
        undoBytes = undoPixels = 0;
        RaiseChanged();
    }

    private bool IsOverBudget => undo.Count > maxOperations || undoBytes > maxBytes || undoPixels > maxPixels;

    private void Push(Entry entry)
    {
        undo.AddLast(entry);
        undoBytes += entry.Bytes;
        undoPixels += entry.Pixels;
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        undo.Remove(node);
        undoBytes -= node.Value.Bytes;
        undoPixels -= node.Value.Pixels;
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    private readonly record struct Entry(IEditAction Action, long Bytes, long Pixels);
}

/// <summary>允许宿主将标签、实例属性和几何修改合并成同一步撤销操作。</summary>
public sealed class DelegateEditAction(Action undo, Action redo, long byteCount = 128) : IEditAction
{
    public long ByteCount => byteCount;
    public void Undo() => undo();
    public void Redo() => redo();
}
