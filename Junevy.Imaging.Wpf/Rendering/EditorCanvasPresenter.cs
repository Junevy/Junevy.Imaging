using Junevy.Imaging.Editing;
using Junevy.Imaging.Wpf.Tools;
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Junevy.Imaging.Wpf.Rendering;

/// <summary>
/// 按对象 ID 保留 Canvas 图元；增量集合变化只更新相关图元，避免拖动时重建整张画布。
/// </summary>
internal sealed class EditorCanvasPresenter(Canvas canvas, GeometryToolRegistry registry,
    Action<EditorObject, string, MouseButtonEventArgs> selected)
{
    /// <summary>对象 ID 对应的保留图元及适配器，删除对象时一并解除画布引用。</summary>
    private sealed class Entry(IEditorGeometryAdapter adapter, FrameworkElement visual, EditorObject item)
    {
        public IEditorGeometryAdapter Adapter = adapter;
        public FrameworkElement Visual = visual;
        public EditorObject Item = item;
    }

    private readonly Dictionary<Guid, Entry> entries = [];
    private Guid? selectedId;
    private bool canEdit;
    private double scale = 1;

    /// <summary>整体重建：清空画布后按给定顺序重新加入全部对象。</summary>
    public void Update(IEnumerable<EditorObject> objects, Guid? selectedId, bool canEdit, double scale)
    {
        canvas.Dispatcher.VerifyAccess();
        Clear();
        this.selectedId = selectedId;
        this.canEdit = canEdit;
        this.scale = Math.Max(.01, scale);
        foreach (var item in objects) Upsert(item);
    }

    /// <summary>单对象原地更新：同 ID 且同适配器时直接复用已有图元与手柄，避免拖拽过程中逐帧重建视觉树。</summary>
    public void UpdateSingle(EditorObject item, bool canEdit, double scale)
    {
        canvas.Dispatcher.VerifyAccess();
        var previous = (selectedId, this.canEdit, this.scale);
        selectedId = item.Id;
        this.canEdit = canEdit;
        this.scale = Math.Max(.01, scale);
        try
        {
            Upsert(item);
            if (entries.Count > 1)
                foreach (var id in entries.Keys.Where(id => id != item.Id).ToArray()) Remove(id);
        }
        catch
        {
            (selectedId, this.canEdit, this.scale) = previous;
            throw;
        }
    }

    /// <summary>按集合变化增量更新；Reset 退回整体重建。</summary>
    public void ApplyChange(NotifyCollectionChangedEventArgs change, IEnumerable<EditorObject> objects)
    {
        canvas.Dispatcher.VerifyAccess();
        switch (change.Action)
        {
            case NotifyCollectionChangedAction.Reset:
                Update(objects, selectedId, canEdit, scale);
                return;
            case NotifyCollectionChangedAction.Move:
                var moved = (EditorObject)change.NewItems![0]!;
                if (entries.TryGetValue(moved.Id, out var entry))
                {
                    canvas.Children.Remove(entry.Visual);
                    canvas.Children.Insert(change.NewStartingIndex, entry.Visual);
                }
                return;
        }

        // 同一 ID 的替换（拖动、改属性）保留图元，只刷新；其余旧项移除。
        var replacedId = change.Action == NotifyCollectionChangedAction.Replace
            ? ((EditorObject)change.NewItems![0]!).Id
            : (Guid?)null;
        if (change.OldItems is not null)
            foreach (EditorObject item in change.OldItems)
                if (item.Id != replacedId) Remove(item.Id);
        if (change.NewItems is not null)
            foreach (EditorObject item in change.NewItems)
                Upsert(item, change.NewStartingIndex);
    }

    /// <summary>选择、可编辑性或缩放变化：只重绘受影响的图元。</summary>
    public void SetState(Guid? id, bool editable, double newScale)
    {
        newScale = Math.Max(.01, newScale);
        var all = canEdit != editable || scale != newScale;
        var previous = selectedId;
        selectedId = id;
        canEdit = editable;
        scale = newScale;
        if (all)
        {
            foreach (var entry in entries.Values) Render(entry);
        }
        else if (previous != id)
        {
            if (previous is Guid oldId && entries.TryGetValue(oldId, out var oldEntry)) Render(oldEntry);
            if (id is Guid newId && entries.TryGetValue(newId, out var newEntry)) Render(newEntry);
        }
    }

    public void Clear()
    {
        canvas.Children.Clear();
        entries.Clear();
    }

    private void Upsert(EditorObject item, int index = -1)
    {
        var adapter = registry.Get(item.Geometry);
        // 宿主适配器可能在更新中途抛错，先在离树图元上准备，成功后再替换。
        if (!entries.TryGetValue(item.Id, out var entry) || !ReferenceEquals(adapter, entry.Adapter)
            || entry.Item.Geometry.GetType() != item.Geometry.GetType())
        {
            FrameworkElement? visual = null;
            visual = adapter.CreateVisual((handle, args) =>
            {
                // Tag 总是这个图元当前显示的对象，拖动中对象被替换后也不会拿到旧值。
                if (visual!.Tag is EditorObject value) selected(value, handle, args);
            });
            entry = new(adapter, visual, item);
            visual.Tag = item;
            Render(entry);
            if (index < 0 && entries.TryGetValue(item.Id, out var old))
                index = canvas.Children.IndexOf(old.Visual);

            if (index >= 0 && index <= canvas.Children.Count) canvas.Children.Insert(index, visual);
            else canvas.Children.Add(visual);
            Remove(item.Id);
            entries.Add(item.Id, entry);
            return;
        }
        var previous = entry.Item;
        entry.Item = item;
        entry.Visual.Tag = item;
        try { Render(entry); }
        catch
        {
            // 同类型复用时，撤销适配器在抛错前对图元的局部修改。
            entry.Item = previous;
            entry.Visual.Tag = previous;
            Render(entry);
            throw;
        }
    }

    private void Render(Entry entry)
    {
        entry.Visual.IsHitTestVisible = canEdit;
        entry.Adapter.UpdateVisual(entry.Visual, entry.Item, entry.Item.Id == selectedId, canEdit, scale);
    }

    private void Remove(Guid id)
    {
        if (entries.Remove(id, out var entry)) canvas.Children.Remove(entry.Visual);
    }
}
