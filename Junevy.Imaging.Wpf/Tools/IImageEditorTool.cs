using Junevy.Imaging.Editing;
using Junevy.Imaging.Wpf.Editing;
namespace Junevy.Imaging.Wpf.Tools;

/// <summary>
/// 仅在 Dispatcher 使用的手势扩展，如多边形创建和关键点标注。
/// 通过会话及历史提交修改，几何显示单独注册，MouseEventArgs 不离开 View。
/// </summary>
public interface IImageEditorTool
{
    string Name { get; }
    bool Begin(ImageEditorSession session, ImagePoint point);
    void Move(ImageEditorSession session, ImagePoint point);
    void Complete(ImageEditorSession session);
    void Cancel(ImageEditorSession session);
}
