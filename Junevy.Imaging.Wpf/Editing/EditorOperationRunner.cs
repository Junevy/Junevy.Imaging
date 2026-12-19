using Junevy.Imaging.Editing;

namespace Junevy.Imaging.Wpf.Editing;

/// <summary>操作结果及其编辑版本；IsCurrent=false 时仍需由调用者释放结果拥有的资源。</summary>
public sealed record EditorOperationResult<T>(T Value, EditStamp Stamp, bool IsCurrent);

/// <summary>
/// UI 线程上的单操作入口与取消管理器；先捕获快照，再交给异步后端。
/// 过期结果也由调用者释放；返回前恢复可编辑状态，避免对话框关闭时仍被忙碌状态阻挡。
/// </summary>
public sealed class EditorOperationRunner(ImageEditorSession editor) : EditorBinding
{
    private CancellationTokenSource? cancellation;
    private bool isBusy;
    public bool IsBusy { get => isBusy; private set => SetProperty(ref isBusy, value); }
    public void Cancel() => cancellation?.Cancel();
    public async Task<EditorOperationResult<T>> RunAsync<T>(
        Func<EditorSnapshot, CancellationToken, Task<T>> operation, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        if (IsBusy) throw new InvalidOperationException("当前编辑操作尚未完成。");
        token.ThrowIfCancellationRequested();
        using var current = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancellation = current;
        var wasEditable = editor.CanEdit;
        var sessionId = editor.Stamp.SessionId;
        try
        {
            // 捕获快照会结束手势并触发历史/内容事件；先占用入口，防止回调重入开启第二个操作。
            IsBusy = true;
            using var snapshot = editor.CaptureSnapshot();
            editor.CanEdit = false;
            var result = await operation(snapshot, current.Token);
            // 资产可能已完成不可取消的提交，不能因同时到来的取消丢失成功结果及其所有权。
            return new(result, snapshot.Stamp, editor.IsCurrent(snapshot.Stamp));
        }
        finally
        {
            cancellation = null;
            if (editor.Stamp.SessionId == sessionId) editor.CanEdit = wasEditable;
            IsBusy = false;
        }
    }
}
