using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Junevy.Imaging.Editing;
using Junevy.Imaging.ROI;
using Junevy.Imaging.Wpf.Editing;
using Junevy.Imaging.Wpf.Views;

namespace Junevy.Imaging.Wpf.Tools;

/// <summary>
/// 挂在 <see cref="ImageSceneView"/> 上的轻量单草稿 ROI / 区域绘制控制器：
/// 提供命令（<see cref="BeginRectangleCommand"/>、<see cref="BeginRotatedRectangleCommand"/>、
/// <see cref="BeginCircleCommand"/>、<see cref="ConfirmCommand"/>、<see cref="CancelCommand"/>）与状态属性，
/// 不绑定任何具体按钮 UI 或工作流契约。
/// </summary>
public sealed class SceneRoiDraftController : EditorBinding, IDisposable
{
    private static readonly Guid DefaultDraftId = Guid.Parse("A1000000-0000-0000-0000-000000000001");

    /// <summary>默认草稿边框色（青色 ARGB）。</summary>
    public const uint DefaultDraftColorArgb = 0xFF00FFFF;

    /// <summary>默认区域绘制半透明填充色（半透明青色 ARGB），用于区分仅边框的普通 ROI 与区域绘制。</summary>
    public const uint DefaultDraftFillColorArgb = 0x4800FFFF;

    private readonly EditorCommand beginRectangleCommand;
    private readonly EditorCommand beginRotatedRectangleCommand;
    private readonly EditorCommand beginCircleCommand;
    private readonly EditorCommand confirmCommand;
    private readonly EditorCommand cancelCommand;

    private Dispatcher? dispatcher;
    private ImageSceneView? view;
    private RoiShape activeShape = RoiShape.None;
    private bool isEditing;
    private bool hasImage = true;
    private bool fillDraft;
    private uint draftColorArgb = DefaultDraftColorArgb;
    private uint draftFillColorArgb = DefaultDraftFillColorArgb;

    public SceneRoiDraftController()
    {
        beginRectangleCommand = new EditorCommand(() => Begin(RoiShape.Rectangle1, filled: fillDraft), () => IsReady);
        beginRotatedRectangleCommand = new EditorCommand(() => Begin(RoiShape.Rectangle2, filled: fillDraft), () => IsReady);
        beginCircleCommand = new EditorCommand(() => Begin(RoiShape.Circle, filled: fillDraft), () => IsReady);
        confirmCommand = new EditorCommand(() => _ = Confirm(), () => IsEditing);
        cancelCommand = new EditorCommand(Cancel, () => IsEditing);
    }

    public bool IsReady => view is not null && hasImage;

    public bool IsEditing => isEditing;

    public RoiShape ActiveShape => activeShape;

    /// <summary>通过命令新建草稿时是否启用半透明内部填充（区分区域绘制与仅边框 ROI）。</summary>
    public bool FillDraft
    {
        get => fillDraft;
        set => SetProperty(ref fillDraft, value);
    }

    public uint DraftColorArgb
    {
        get => draftColorArgb;
        set => SetProperty(ref draftColorArgb, value);
    }

    public uint DraftFillColorArgb
    {
        get => draftFillColorArgb;
        set => SetProperty(ref draftFillColorArgb, value);
    }

    public ICommand BeginRectangleCommand => beginRectangleCommand;
    public ICommand BeginRotatedRectangleCommand => beginRotatedRectangleCommand;
    public ICommand BeginCircleCommand => beginCircleCommand;
    public ICommand ConfirmCommand => confirmCommand;
    public ICommand CancelCommand => cancelCommand;

    /// <summary>调用 <see cref="Confirm"/> 或执行 <see cref="ConfirmCommand"/> 时触发，返回确认后的 ROI 几何。</summary>
    public event Action<RoiGeometry>? DraftCommitted;

    /// <summary>用户拖动当前草稿手柄时实时触发。</summary>
    public event Action<RoiGeometry>? DraftChanged;

    public void Attach(ImageSceneView target, Dispatcher? owner = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        var targetDispatcher = owner ?? target.Dispatcher;
        targetDispatcher.VerifyAccess();
        Detach();
        dispatcher = targetDispatcher;
        view = target;
        view.DraftChanged += OnViewDraftChanged;
        RaiseStateChanged();
    }

    public void SetImageAvailable(bool available)
    {
        VerifyAccess();
        if (!available) Cancel();
        if (hasImage == available) return;
        hasImage = available;
        RaiseStateChanged();
    }

    public void Begin(RoiShape requestedShape, RoiGeometry? initial = null, bool filled = false)
    {
        VerifyAccess();
        if (view is null || !hasImage)
            throw new InvalidOperationException("当前画布未就绪或没有有效图像，不能开始绘制 ROI。");

        Cancel();
        var geometry = initial ?? CreateDefaultGeometry(requestedShape);
        if (geometry.Shape != requestedShape)
            throw new ArgumentException("ROI 形状与请求不匹配。", nameof(initial));

        var fillArgb = filled ? draftFillColorArgb : 0u;
        view.BeginEdit(new EditorObject(DefaultDraftId, "ROI", geometry, draftColorArgb, Enabled: true, FillArgb: fillArgb));
        activeShape = requestedShape;
        isEditing = true;
        RaiseStateChanged();
    }

    public RoiGeometry ReadGeometry()
    {
        VerifyAccess();
        if (!isEditing || view is null)
            throw new InvalidOperationException("没有活动的 ROI 草稿。");

        var draft = view.ReadDraft();
        if (draft is not RoiGeometry roi || roi.Shape != activeShape)
            throw new InvalidOperationException("当前草稿形状与预期不一致。");
        return roi;
    }

    public RoiGeometry Confirm()
    {
        var geometry = ReadGeometry();
        Cancel();
        DraftCommitted?.Invoke(geometry);
        return geometry;
    }

    public void Cancel()
    {
        VerifyAccess();
        if (!isEditing) return;
        isEditing = false;
        activeShape = RoiShape.None;
        view?.EndEdit();
        RaiseStateChanged();
    }

    public void Detach()
    {
        VerifyAccess();
        try
        {
            Cancel();
        }
        finally
        {
            if (view is not null)
                view.DraftChanged -= OnViewDraftChanged;
            view = null;
            RaiseStateChanged();
        }
    }

    public void Dispose() => Detach();

    private void OnViewDraftChanged(EditorGeometry geometry)
    {
        if (isEditing && geometry is RoiGeometry roi)
            DraftChanged?.Invoke(roi);
    }

    private RoiGeometry CreateDefaultGeometry(RoiShape requestedShape)
    {
        var part = view!.ImagePart;
        if (part.IsEmpty || part.Width <= 0 || part.Height <= 0)
            part = new Rect(0, 0, 200, 200);

        // ImagePart 是边缘坐标，ROI 是像素中心坐标：视野中心减半个像素。
        var x = part.X + part.Width * 0.5 - 0.5;
        var y = part.Y + part.Height * 0.5 - 0.5;
        var width = Math.Max(1.0, part.Width / 6.0);
        var height = Math.Max(1.0, part.Height / 6.0);
        return requestedShape switch
        {
            RoiShape.Rectangle1 => new RectangleGeometry(x - width, y - height, x + width, y + height),
            RoiShape.Rectangle2 => new RotatedRectangleGeometry(x, y, 0, width, height),
            RoiShape.Circle => new CircleGeometry(x, y, Math.Min(width, height)),
            _ => throw new ArgumentOutOfRangeException(nameof(requestedShape))
        };
    }

    private void VerifyAccess() => dispatcher?.VerifyAccess();

    private void RaiseStateChanged()
    {
        RaisePropertyChanged(nameof(IsReady));
        RaisePropertyChanged(nameof(IsEditing));
        RaisePropertyChanged(nameof(ActiveShape));
        beginRectangleCommand.RaiseCanExecuteChanged();
        beginRotatedRectangleCommand.RaiseCanExecuteChanged();
        beginCircleCommand.RaiseCanExecuteChanged();
        confirmCommand.RaiseCanExecuteChanged();
        cancelCommand.RaiseCanExecuteChanged();
    }
}
