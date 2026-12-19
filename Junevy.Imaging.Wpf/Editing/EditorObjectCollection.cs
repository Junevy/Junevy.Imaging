using Junevy.Imaging.Editing;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Junevy.Imaging.Wpf.Editing;

/// <summary>
/// UI 线程持有的对象集合，每次变更检查 ID 唯一性和几何有效性。
/// 用户编辑经会话历史提交；直接修改只用于恢复或宿主适配。
/// 另存一份 ID → 下标的索引，按 ID 查找不必遍历；每个改动集合的入口都同步维护它。
/// </summary>
public sealed class EditorObjectCollection : ObservableCollection<EditorObject>
{
    private const string IndexerName = "Item[]";
    private readonly Action<EditorObject> validate;
    private readonly Dictionary<Guid, int> indices = [];

    internal EditorObjectCollection(Action<EditorObject> validate) => this.validate = validate;

    /// <summary>对象的下标；不存在时为 -1。</summary>
    public int IndexOfId(Guid id) => indices.GetValueOrDefault(id, -1);

    protected override void InsertItem(int index, EditorObject item)
    {
        CheckReentrancy();
        Validate(item);
        if ((uint)index > (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        for (var i = index; i < Count; i++) indices[this[i].Id] = i + 1;
        indices.Add(item.Id, index);
        base.InsertItem(index, item);
    }

    protected override void SetItem(int index, EditorObject item)
    {
        CheckReentrancy();
        var previous = this[index];
        Validate(item, replacing: index);
        indices.Remove(previous.Id);
        indices[item.Id] = index;
        base.SetItem(index, item);
    }

    protected override void RemoveItem(int index)
    {
        CheckReentrancy();
        indices.Remove(this[index].Id);
        for (var i = index + 1; i < Count; i++) indices[this[i].Id] = i - 1;
        base.RemoveItem(index);
    }

    protected override void MoveItem(int oldIndex, int newIndex)
    {
        CheckReentrancy();
        var item = this[oldIndex];
        _ = this[newIndex]; // 先校验目标下标。
        // 直接改底层存储，不经过会发出“先删后加”中间通知的路径，避免短暂出现重复或缺失的身份。
        Items.RemoveAt(oldIndex);
        Items.Insert(newIndex, item);
        for (var i = Math.Min(oldIndex, newIndex); i <= Math.Max(oldIndex, newIndex); i++)
            indices[this[i].Id] = i;
        OnPropertyChanged(new PropertyChangedEventArgs(IndexerName));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Move, item, newIndex, oldIndex));
    }

    protected override void ClearItems()
    {
        CheckReentrancy();
        indices.Clear();
        base.ClearItems();
    }

    /// <summary>整体替换：先校验全部新对象，再换存储并只发一次 Reset 通知；校验失败时集合不变。</summary>
    internal void ResetTo(IEnumerable<EditorObject> source)
    {
        CheckReentrancy();
        var values = source.ToArray();
        var ids = new HashSet<Guid>(values.Length);
        foreach (var item in values)
        {
            validate(item);
            if (!ids.Add(item.Id)) throw new ArgumentException("编辑对象 ID 重复。", nameof(source));
        }

        Items.Clear();
        indices.Clear();
        foreach (var item in values)
        {
            indices.Add(item.Id, Items.Count);
            Items.Add(item);
        }
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs(IndexerName));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    // replacing：SetItem 时被替换的下标，同一位置换成同 ID 的新对象不算重复。
    private void Validate(EditorObject item, int replacing = -1)
    {
        validate(item);
        if (indices.TryGetValue(item.Id, out var index) && index != replacing)
            throw new ArgumentException("编辑对象 ID 重复。", nameof(item));
    }
}
