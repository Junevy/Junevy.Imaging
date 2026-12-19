using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace Junevy.Imaging.Wpf.Editing;

/// <summary>
/// 通用编辑控件的轻量属性通知基类，不依赖 Prism 或节点程序集。
/// </summary>
public abstract class EditorBinding : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void RaisePropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; RaisePropertyChanged(name); return true;
    }
}

/// <summary>
/// 由会话显式刷新可执行状态的轻量命令，不订阅全局轮询事件。
/// </summary>
public sealed class EditorCommand(Action execute, Func<bool>? canExecute = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter = null) => canExecute?.Invoke() ?? true;
    public void Execute(object? parameter = null) { if (CanExecute(parameter)) execute(); }
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
