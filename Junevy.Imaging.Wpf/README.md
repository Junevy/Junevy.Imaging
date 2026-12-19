# Junevy.Imaging.Wpf

无外壳（纯画布 + `ICommand` + 依赖属性）、零第三方 UI 库依赖的 WPF 图像显示、ROI 绘制与区域/掩膜编辑控件库，支持 `Mono8`、`Rgb24` 与 `Bgr24` 图像。

## 核心组件

- `ImageSceneView`：纯显示与单草稿编辑画布。支持滚轮锚点缩放、拖拽平移（带 25% 保护边复用）、双击复位、中心十字准心、按住 Ctrl 像素探针（支持 `PixelProbeFormatter` 自定义文本）、处理域域外压暗、多对象相邻分色 2px 屏幕轮廓、矢量轮廓与 ROI（边框/半透明填充）以及屏幕分辨率矢量文字。暴露 `FitToWindowCommand`、`ZoomInCommand`、`ZoomOutCommand` 及全套外观依赖属性。
- `SceneRoiDraftController`：挂在 `ImageSceneView` 上的轻量单草稿 ROI / 区域绘制控制器，暴露 `BeginRectangleCommand`、`BeginRotatedRectangleCommand`、`BeginCircleCommand`、`ConfirmCommand`、`CancelCommand` 与 `FillDraft` 属性。
- `ImageRegionEditor` + `ImageEditorSession`：纯编辑画布与命令/状态会话。画布仅负责手势路由与可选 `OverlayContent` 槽位；全部操作（选择、涂抹、擦除、撤销/重做、清空、添加/删除 ROI、属性与坐标编辑、`EvaluateManagedRegion` 一键求值区域）由 `ImageEditorSession` 暴露为 `ICommand` 和可绑定属性，由调用方自由搭建工具栏与属性面板。

## 主题兼容

所有画刷依赖属性均自带纯原生 WPF 冻结默认值，零主题字典即可正常运行；同时通过 `SetResourceReference` 软引用 `Theme.Brush.*` 资源键，宿主加载主题字典时自动跟随深浅主题切换。
