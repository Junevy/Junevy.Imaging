using Junevy.Imaging.Editing;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Mask;
using Junevy.Imaging.Region;
using Junevy.Imaging.ROI;
using Junevy.Imaging.Wpf.Rendering;
using Junevy.Imaging.Wpf.Tools;
using RectangleGeometry = Junevy.Imaging.ROI.RectangleGeometry;

namespace Junevy.Imaging.Wpf.Editing;

/// <summary>
/// 独立于 Prism 和工作流的 UI 编辑会话，借用原图，拥有掩膜、历史与处理域索引。
/// 宿主必须等待异步任务退出后再释放原图；几何编辑及预测显示不复制整幅像素。
/// </summary>
/// <remarks>
/// 三种手势互斥：笔画（掩膜目标）、几何拖动、自定义工具。开始其中一种之前先结束另外两种，
/// 所以任何时刻至多一个手势在进行。对象属性面板的部分在 ImageEditorSession.Properties.cs。
/// </remarks>
public sealed partial class ImageEditorSession : EditorBinding, IDisposable
{
    private readonly EditorCommand[] stateCommands;
    private IImageFrame? image;
    private IMaskEditTarget? maskTarget;
    internal IndexedImageRuns? DomainIndex { get; private set; }
    internal EditorRaster Raster => new(maskTarget, effectiveBits);
    public bool HasEmptyDomain => DomainIndex is { IsEmpty: true };
    private byte[] effectiveBits = [];
    // 选择按稳定 ID 保存：对象被替换后读到的总是集合里的当前对象，不会读到旧引用。
    private Guid? selectedId;
    // 几何拖动进行中时，被拖对象在手势开始时的样子；拖动结束才整体记一步历史。
    private EditorObject? gestureOriginal;
    private bool canEdit, isSelectionTool = true;
    private int brushSize = 17;
    private BrushMode brushMode = BrushMode.Paint;
    private Guid sessionId = Guid.NewGuid();
    private long revision;
    private IImageEditorTool? customTool;
    private bool customGesture;
    private RoiShape allowedShapes = RoiShape.All;

    public ImageEditorSession()
    {
        Objects = new EditorObjectCollection(ValidateObject);
        ReadOnlyObjects = new EditorObjectCollection(ValidateDisplayObject);
        Objects.CollectionChanged += (_, _) =>
        {
            if (selectedId is Guid id && Objects.IndexOfId(id) < 0) selectedId = null;
            Changed();
            RaiseSelection();
        };
        // 预测几何（ReadOnlyObjects）由 Canvas 绘制，变化不触发原图像素投影重建。
        History.Changed += (_, _) => { Changed(); RaiseCommands(); };

        UseSelectCommand = new(() => SetTool(true, BrushMode));
        UsePaintCommand = new(() => SetTool(false, BrushMode.Paint), CanEditMask);
        UseEraseCommand = new(() => SetTool(false, BrushMode.Erase), CanEditMask);
        UndoCommand = new(() => { EndStroke(); EndGeometryEdit(); History.Undo(); }, () => CanEdit && History.CanUndo);
        RedoCommand = new(() => { EndStroke(); EndGeometryEdit(); History.Redo(); }, () => CanEdit && History.CanRedo);
        ClearCommand = new(() => { EndStroke(); MaskTarget?.Clear(); }, CanEditMask);
        AddRectangleCommand = AddShapeCommand(RoiShape.Rectangle1, "矩形", () => new RectangleGeometry(
            ImageWidth * .3, ImageHeight * .3, ImageWidth * .7, ImageHeight * .7));
        AddCircleCommand = AddShapeCommand(RoiShape.Circle, "圆形", () => new CircleGeometry(
            ImageWidth / 2.0, ImageHeight / 2.0, Math.Max(.5, Math.Min(ImageWidth, ImageHeight) * .2)));
        AddRotatedRectangleCommand = AddShapeCommand(RoiShape.Rectangle2, "旋转矩形", () => new RotatedRectangleGeometry(
            ImageWidth / 2.0, ImageHeight / 2.0, 0, Math.Max(.5, ImageWidth * .2), Math.Max(.5, ImageHeight * .2)));
        RemoveSelectedObjectCommand = new(RemoveSelected, () => CanEdit && SelectedObject is not null);
        ResetViewCommand = new(() => ViewResetRequested?.Invoke(this, EventArgs.Empty));
        // 可执行状态随会话变化的命令；选择工具与复位视图始终可用，不在其列。
        stateCommands =
        [
            UsePaintCommand, UseEraseCommand, UndoCommand, RedoCommand, ClearCommand,
            AddRectangleCommand, AddCircleCommand, AddRotatedRectangleCommand, RemoveSelectedObjectCommand
        ];
    }

    public EditorObjectCollection Objects { get; }

    /// <summary>只读预测/显示对象不参与手势编辑和撤销历史。</summary>
    public EditorObjectCollection ReadOnlyObjects { get; }

    public EditHistory History { get; } = new();
    public GeometryToolRegistry GeometryTools { get; } = new();
    public event EventHandler? ContentChanged;
    public event EventHandler? DisplayInvalidated;
    public event EventHandler? ViewResetRequested;

    /// <summary>内容版本：会话每换一次图得到新的 SessionId，每次内容变化 Revision 加一。</summary>
    public EditStamp Stamp => new(sessionId, revision);

    public bool IsCurrent(EditStamp stamp) => image is not null && stamp == Stamp;

    /// <summary>结束进行中的手势后捕获后台操作的输入；快照自己保活原图。</summary>
    public EditorSnapshot CaptureSnapshot()
    {
        EndStroke();
        EndGeometryEdit();
        EndCustomTool();
        return EditorSnapshot.Capture(image ?? throw new InvalidOperationException("没有当前图像。"), Objects, maskTarget, Stamp);
    }

    /// <summary>
    /// 将当前会话中的 ROI 对象与二值笔刷掩膜一键求值为规范化 <see cref="ImageRuns"/>（自动按当前图像尺寸与处理域裁剪）。
    /// </summary>
    public ImageRuns EvaluateRegionRuns(
        BrushCombineMode brushMode = BrushCombineMode.SubtractFromGeometry,
        Func<EditorObject, RoiPurpose>? purposeSelector = null,
        bool emptyRoiMeansFullImage = true,
        CancellationToken cancellationToken = default)
    {
        if (image is null) return ImageRuns.Empty;
        EndStroke();
        EndGeometryEdit();
        var roiSet = EditorRegionEvaluator.BuildRoiSet(Objects, purposeSelector);
        var domainRuns = DomainIndex is { } idx ? idx.Runs : null;
        if (BrushEditor is { } brush)
            return EditorRegionEvaluator.EvaluateBrush(brush, roiSet, brushMode, domainRuns,
                emptyRoiMeansFullImage, cancellationToken);
        return EditorRegionEvaluator.EvaluateRuns(
            image.Width,
            image.Height,
            roiSet,
            default,
            brushMode,
            domainRuns,
            emptyRoiMeansFullImage,
            cancellationToken);
    }

    /// <summary>
    /// 将当前会话中的 ROI 对象与二值笔刷掩膜一键求值为纯托管单对象 <see cref="ManagedRegion"/>，
    /// 可直接交给 <see cref="Scene.ImageScene.Regions"/> 或 <see cref="Scene.ImageScene.Domain"/> 显示。
    /// </summary>
    public ManagedRegion EvaluateManagedRegion(
        BrushCombineMode brushMode = BrushCombineMode.SubtractFromGeometry,
        Func<EditorObject, RoiPurpose>? purposeSelector = null,
        bool emptyRoiMeansFullImage = true,
        CancellationToken cancellationToken = default)
    {
        var runs = EvaluateRegionRuns(brushMode, purposeSelector, emptyRoiMeansFullImage, cancellationToken);
        return runs.Count == 0 ? ManagedRegion.CreateEmpty() : ManagedRegion.FromRuns(runs);
    }

    public IImageFrame? Image => image;
    public int ImageWidth => image?.Width ?? 0;
    public int ImageHeight => image?.Height ?? 0;
    public IMaskEditTarget? MaskTarget => maskTarget;
    public MaskBrushEditor? BrushEditor => maskTarget as MaskBrushEditor;

    public bool CanEdit
    {
        get => canEdit;
        set { if (SetProperty(ref canEdit, value)) RaiseCommands(); }
    }

    public bool IsSelectionTool => isSelectionTool;
    public int BrushSize { get => brushSize; set => SetProperty(ref brushSize, Math.Clamp(value, 1, 255)); }
    public BrushMode BrushMode => brushMode;

    public EditorObject? SelectedObject
    {
        get => selectedId is Guid id ? Find(id) : null;
        set
        {
            var id = value?.Id;
            if (selectedId == id) return;
            selectedId = id;
            RaiseSelection();
        }
    }

    /// <summary>使用稳定 ID 绑定列表选择，避免替换不可变对象时丢失选中项。</summary>
    public Guid? SelectedObjectId
    {
        get => SelectedObject?.Id;
        set => SelectedObject = value is Guid id ? Find(id) : null;
    }

    public EditorCommand UseSelectCommand { get; }
    public EditorCommand UsePaintCommand { get; }
    public EditorCommand UseEraseCommand { get; }
    public EditorCommand UndoCommand { get; }
    public EditorCommand RedoCommand { get; }
    public EditorCommand ClearCommand { get; }
    public EditorCommand AddRectangleCommand { get; }
    public EditorCommand AddCircleCommand { get; }
    public EditorCommand AddRotatedRectangleCommand { get; }
    public EditorCommand RemoveSelectedObjectCommand { get; }
    public EditorCommand ResetViewCommand { get; }

    /// <summary>Capabilities of the built-in tools; custom tools declare their own policy.</summary>
    public RoiShape AllowedShapes
    {
        get => allowedShapes;
        set
        {
            if ((value & ~RoiShape.All) != 0) throw new ArgumentOutOfRangeException(nameof(value));
            foreach (var item in Objects)
                if (item.Geometry is RoiGeometry roi && !value.HasFlag(roi.Shape))
                    throw new InvalidOperationException("请先移除不符合新能力约束的对象。");
            if (SetProperty(ref allowedShapes, value)) { History.Clear(); RaiseCommands(); }
        }
    }

    // ---- 图像与掩膜目标 ----

    public async ValueTask SetImageAsync(IImageFrame source, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.PixelFormat != ImagePixelFormat.Mono8) throw new NotSupportedException("当前显示器支持 Mono8 图像。");
        token.ThrowIfCancellationRequested();
        Reset();
        using var lease = source.AcquireLease();
        if (source.Domain is { } domain)
        {
            // 示教先准备处理域再开放编辑。租约保护后台读取，换图或关窗后不回填旧索引。
            var expected = sessionId;
            var index = await Task.Run(async () =>
            {
                var runs = await domain.ReadRunsAsync(0, token).ConfigureAwait(false);
                return IndexedImageRuns.Create(runs);
            }, token);
            token.ThrowIfCancellationRequested();
            if (expected != sessionId) throw new OperationCanceledException("示教图像已切换。");
            DomainIndex = index;
        }
        image = source;
        RaiseImage();
    }

    /// <summary>示教笔刷复用当前图像的规范化行程，不创建全图域掩膜。</summary>
    public void SetBrushMask(IImageMask? initial = null)
        => SetMaskTarget(new MaskBrushEditor(ImageWidth, ImageHeight, initial, History, DomainIndex?.Runs));

    /// <summary>接管 <paramref name="target"/>（会话负责释放它）；旧目标随即释放，历史清空。</summary>
    public void SetMaskTarget(IMaskEditTarget? target)
    {
        if (ReferenceEquals(target, maskTarget)) return;
        if (target is not null && (target.Width != ImageWidth || target.Height != ImageHeight || !ReferenceEquals(target.History, History)))
            throw new ArgumentException("编辑目标必须匹配图像尺寸并共享会话历史。", nameof(target));
        CancelStroke();
        History.Clear();
        if (maskTarget is not null)
        {
            maskTarget.MaskChanged -= OnMaskChanged;
            maskTarget.Dispose();
        }
        maskTarget = target;
        if (target is not null) target.MaskChanged += OnMaskChanged;
        RaisePropertyChanged(nameof(MaskTarget));
        RaisePropertyChanged(nameof(BrushEditor));
        Changed();
        InvalidateDisplay();
        RaiseCommands();
    }

    public void Reset()
    {
        EndCustomTool(true);
        CanEdit = false;
        EndGeometryEdit(true);
        SetMaskTarget(null);
        History.Clear();
        // 重置后没有掩膜目标，笔刷与自定义工具都不可用：回到选择工具，与新建会话一致。
        ApplyTool(null, selection: true, BrushMode);
        Objects.Clear();
        ReadOnlyObjects.Clear();
        SelectedObject = null;
        image = null;
        effectiveBits = [];
        DomainIndex = null;
        sessionId = Guid.NewGuid();
        revision = 0;
        RaiseImage();
        ViewResetRequested?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => Reset();

    // ---- 工具 ----

    public bool HasCustomTool => customTool is not null;

    public void UseCustomTool(IImageEditorTool tool)
    {
        ArgumentNullException.ThrowIfNull(tool);
        EndStroke();
        EndGeometryEdit();
        EndCustomTool(true);
        ApplyTool(tool, selection: false, BrushMode);
    }

    public bool BeginCustomTool(ImagePoint point)
    {
        if (!CanEdit || customTool is null) return false;
        customGesture = customTool.Begin(this, point);
        return customGesture;
    }

    public void MoveCustomTool(ImagePoint point)
    {
        if (CanEdit && customGesture) customTool!.Move(this, point);
    }

    public void EndCustomTool(bool cancel = false)
    {
        if (!customGesture) return;
        customGesture = false;
        if (cancel) customTool!.Cancel(this);
        else customTool!.Complete(this);
    }

    private void SetTool(bool selection, BrushMode mode)
    {
        EndStroke();
        EndGeometryEdit();
        EndCustomTool(true);
        ApplyTool(null, selection, mode);
    }

    // 工具状态只经这里改变：自定义工具、选择与笔刷三者互斥。
    private void ApplyTool(IImageEditorTool? custom, bool selection, BrushMode mode)
    {
        customTool = custom;
        isSelectionTool = custom is null && selection;
        brushMode = mode;
        RaisePropertyChanged(nameof(IsSelectionTool));
        RaisePropertyChanged(nameof(BrushMode));
        RaisePropertyChanged(nameof(HasCustomTool));
    }

    // ---- 笔画 ----

    public void BeginStroke(double x, double y)
    {
        if (!CanEdit) return;
        EndGeometryEdit();
        EndStroke();
        MaskTarget?.BeginStroke(x, y, BrushSize, BrushMode);
        RaiseCommands();
    }

    public void ContinueStroke(double x, double y)
    {
        if (CanEdit && MaskTarget?.IsStrokeActive == true) MaskTarget.ContinueStroke(x, y);
    }

    public void EndStroke()
    {
        if (MaskTarget?.IsStrokeActive == true) MaskTarget.EndStroke();
        RaiseCommands();
    }

    public void CancelStroke()
    {
        if (MaskTarget?.IsStrokeActive == true) MaskTarget.CancelStroke();
        RaiseCommands();
    }

    // ---- 对象 ----

    /// <summary>整体替换对象（恢复或宿主适配用）：放弃进行中的手势，清空历史与选择。</summary>
    public void LoadObjects(IEnumerable<EditorObject> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        EndGeometryEdit(true);
        CancelStroke();
        EndCustomTool(true);
        Objects.ResetTo(values);
        History.Clear();
        SelectedObject = null;
    }

    public void AddObject(EditorObject item)
    {
        if (!CanEdit) return;
        ValidateObject(item);
        if (Objects.IndexOfId(item.Id) >= 0) throw new ArgumentException("编辑对象 ID 重复。");
        History.Execute(new DelegateEditAction(() => Objects.Remove(item), () => Objects.Add(item)));
        SelectedObject = item;
    }

    /// <summary>以同一 ID 的新对象替换现有对象，记一步历史；对象不存在或没有变化时不做任何事。</summary>
    public void ReplaceObject(EditorObject replacement)
    {
        if (!CanEdit) return;
        ValidateObject(replacement);
        var previous = Find(replacement.Id);
        if (previous is null || previous == replacement) return;
        History.Execute(new DelegateEditAction(() => ApplyObject(previous), () => ApplyObject(replacement)));
    }

    /// <summary>开始几何拖动：此后 <see cref="DragGeometry"/> 直接改对象，结束时才记一步历史。</summary>
    public void BeginGeometryEdit(EditorObject item)
    {
        EndStroke();
        EndGeometryEdit();
        gestureOriginal = item;
    }

    /// <summary>
    /// 把 <paramref name="original"/>（手势开始时的对象）按 start→current 的位移重新计算，不累积误差。
    /// 不在拖动手势中调用时，每次调用各记一步历史。
    /// </summary>
    public void DragGeometry(EditorObject original, string handle, ImagePoint start, ImagePoint current)
    {
        if (!CanEdit) return;
        var updated = original with { Geometry = GeometryTools.Get(original.Geometry).Drag(original.Geometry, handle, start, current) };
        if (gestureOriginal is null) ReplaceObject(CommitGeometry(updated));
        else if (updated == Find(original.Id)) return;
        else ApplyObject(updated);
    }

    private static EditorObject CommitGeometry(EditorObject item)
        => item.Geometry is PolygonGeometry { Vertices: PolygonGeometry.VertexOffset } polygon
            ? item with { Geometry = polygon.Materialize() } : item;

    public void EndGeometryEdit(bool cancel = false)
    {
        if (gestureOriginal is not { } original) return;
        gestureOriginal = null;
        if (cancel) { ApplyObject(original); return; }
        var final = Find(original.Id);
        if (final is null || final == original) return;
        var snapshot = CommitGeometry(final);
        if (!ReferenceEquals(final, snapshot)) ApplyObject(snapshot);
        History.RecordApplied(new DelegateEditAction(() => ApplyObject(original), () => ApplyObject(snapshot)));
    }

    private EditorCommand AddShapeCommand(RoiShape shape, string name, Func<RoiGeometry> createDefault)
        => new(() => AddObject(new(Guid.NewGuid(), $"{name} {Objects.Count + 1}", createDefault())),
            () => CanEdit && AllowedShapes.HasFlag(shape));

    private void RemoveSelected()
    {
        if (SelectedObject is not { } item) return;
        var index = Objects.IndexOfId(item.Id);
        History.Execute(new DelegateEditAction(
            () => Objects.Insert(Math.Min(index, Objects.Count), item),
            () => { Objects.RemoveAt(Objects.IndexOfId(item.Id)); SelectedObject = null; }));
    }

    private EditorObject? Find(Guid id) => Objects.IndexOfId(id) is var index and >= 0 ? Objects[index] : null;

    // 选择按 ID 解析，集合变化通知会刷新选中对象的属性。
    private void ApplyObject(EditorObject value)
    {
        var index = Objects.IndexOfId(value.Id);
        if (index >= 0 && Objects[index] != value) Objects[index] = value;
    }

    private void ValidateDisplayObject(EditorObject item)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(item.Geometry);
        ArgumentNullException.ThrowIfNull(item.Name);
        if (item.Id == Guid.Empty) throw new ArgumentException("编辑对象 ID 不能为空。");
        _ = GeometryTools.Get(item.Geometry);
    }

    private void ValidateObject(EditorObject item)
    {
        ValidateDisplayObject(item);
        if (item.Geometry is RoiGeometry standard && !AllowedShapes.HasFlag(standard.Shape))
            throw new NotSupportedException("当前工作区不支持该区域类型。");
    }

    // ---- 显示 ----

    /// <summary>丢弃“有效区域”预览；内容一变预览即过期。</summary>
    public void InvalidatePreview()
    {
        if (effectiveBits.Length == 0) return;
        effectiveBits = [];
        InvalidateDisplay();
    }

    /// <summary>显示后台算出的有效区域；<paramref name="stamp"/> 已过期时不采用并返回 false。</summary>
    public bool SetEffectiveRegion(IImageMask mask, EditStamp stamp)
    {
        if (!IsCurrent(stamp)) return false;
        if (mask.Width != ImageWidth || mask.Height != ImageHeight) throw new ArgumentException("预览尺寸不匹配。");
        using var lease = mask.AcquireLease();
        effectiveBits = new byte[BinaryMaskBitmap.Stride(mask.Width) * mask.Height];
        BinaryMaskBitmap.Pack(lease.Memory.Span, mask.Stride, effectiveBits, mask.Width, mask.Height);
        InvalidateDisplay();
        return true;
    }

    private void OnMaskChanged(object? sender, MaskChangedEventArgs args)
    {
        Changed();
        InvalidateDisplay();
    }

    private void InvalidateDisplay() => DisplayInvalidated?.Invoke(this, EventArgs.Empty);

    // ---- 通知 ----

    private bool CanEditMask() => CanEdit && MaskTarget is not null;

    // 任何内容变化：版本加一（使在途后台结果过期）、丢弃预览、通知宿主。
    private void Changed()
    {
        revision++;
        InvalidatePreview();
        ContentChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RaiseSelection()
    {
        RaisePropertyChanged(nameof(SelectedObject));
        RaisePropertyChanged(nameof(SelectedObjectId));
        RaiseSelectedProperties();
        RaiseCommands();
    }

    private void RaiseCommands()
    {
        foreach (var command in stateCommands) command.RaiseCanExecuteChanged();
    }

    private void RaiseImage()
    {
        RaisePropertyChanged(nameof(Image));
        RaisePropertyChanged(nameof(ImageWidth));
        RaisePropertyChanged(nameof(ImageHeight));
        RaisePropertyChanged(nameof(HasEmptyDomain));
    }
}
