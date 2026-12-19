# WPF图像显示层

<cite>
**本文引用的文件**
- [Junevy.Imaging.Wpf.csproj](file://Junevy.Imaging.Wpf/Junevy.Imaging.Wpf.csproj)
- [ImageScene.cs](file://Junevy.Imaging.Wpf/Scene/ImageScene.cs)
- [ImageSceneView.cs](file://Junevy.Imaging.Wpf/Views/ImageSceneView.cs)
- [SceneViewMapping.cs](file://Junevy.Imaging.Wpf/Rendering/SceneViewMapping.cs)
- [SceneRasterPresenter.cs](file://Junevy.Imaging.Wpf/Rendering/SceneRasterPresenter.cs)
- [ViewportRasterizer.cs](file://Junevy.Imaging.Wpf/Rendering/ViewportRasterizer.cs)
- [IndexedImageRuns.cs](file://Junevy.Imaging.Wpf/Rendering/IndexedImageRuns.cs)
- [SceneOverlayLoader.cs](file://Junevy.Imaging.Wpf/Rendering/SceneOverlayLoader.cs)
- [SceneVectorLayer.cs](file://Junevy.Imaging.Wpf/Rendering/SceneVectorLayer.cs)
- [AnnotationTextLayer.cs](file://Junevy.Imaging.Wpf/Annotation/AnnotationTextLayer.cs)
- [DefaultBrushes.cs](file://Junevy.Imaging.Wpf/Rendering/DefaultBrushes.cs)
- [PixelProbeLayer.xaml.cs](file://Junevy.Imaging.Wpf/Views/PixelProbeLayer.xaml.cs)
- [CenterCrosshairLayer.cs](file://Junevy.Imaging.Wpf/Views/CenterCrosshairLayer.cs)
- [ImageRegionEditor.xaml](file://Junevy.Imaging.Wpf/Views/ImageRegionEditor.xaml)
- [ImageRegionEditor.xaml.cs](file://Junevy.Imaging.Wpf/Views/ImageRegionEditor.xaml.cs)
- [ImageEditorSession.cs](file://Junevy.Imaging.Wpf/Editing/ImageEditorSession.cs)
- [EditorOperationRunner.cs](file://Junevy.Imaging.Wpf/Editing/EditorOperationRunner.cs)
- [SceneRoiDraftController.cs](file://Junevy.Imaging.Wpf/Tools/SceneRoiDraftController.cs)
- [TextRasterizer.cs](file://Junevy.Imaging.Text.Gdi/TextRasterizer.cs)
</cite>

## 1. 无外壳设计原则

`Junevy.Imaging.Wpf`（`net8.0-windows`）**只依赖 `Junevy.Imaging` 与 WPF 框架本身**，零第三方 UI 控件库、零日志库、零 GDI+ 依赖：

- **画布与外壳彻底解耦**：库内只提供渲染画布（`ImageSceneView`）、交互编辑画布（`ImageRegionEditor`）、编辑会话（`ImageEditorSession`）和草稿控制器（`SceneRoiDraftController`）；按钮工具栏、属性表单与弹窗皮肤全部由调用方自行实现，通过绑定 `ICommand`、依赖属性与 `ImageRegionEditor.OverlayContent` 槽位接入。
- **开箱即用且支持主题软适配**：所有画布外观（轮廓、ROI、手柄、旋转弧、测量形状、准心、像素探针、棋盘格背景）均提供冻结的纯 WPF 默认画刷（[DefaultBrushes.cs](file://Junevy.Imaging.Wpf/Rendering/DefaultBrushes.cs)），同时保留可选的 `Theme.Brush.*` 动态资源软键——其中 `ImageSceneView` 自身属性通过 `PropertyMetadata` 默认值兜底，而 `Shape` 图元（手柄、旋转弧、测量形状）通过 `DefaultBrushes.BindThemeStroke` / `BindThemeFill` 附加依赖属性承接 `SetResourceReference`，在资源缺失或被移除时自动回落至默认画刷（避免对 `Shape.Stroke`/`Fill` 直接 `SetResourceReference` 未命中时跳过 `Style` 回退到 `null`），确保无主题字典时仍正常渲染与命中。
- **像素探针本地化注入**：[PixelProbeLayer.xaml.cs](file://Junevy.Imaging.Wpf/Views/PixelProbeLayer.xaml.cs) 通过实例属性 `ImageSceneView.PixelProbeFormatter` 与静态默认委托 `ImageSceneView.DefaultPixelProbeFormatter` 格式化 `PixelProbeSample`，不硬编码任何应用资源。

## 2. `ImageSceneView`：分层渲染架构

```mermaid
graph TB
    Scene["ImageScene（不可变场景值）"] --> View["ImageSceneView"]
    View --> Loader["SceneOverlayLoader<br/>后台读行程并按实例复用索引"]
    Loader --> Raster["SceneRasterPresenter + ViewportRasterizer<br/>单 WriteableBitmap（底图 + 域压暗 + 区域 + 填充叠加 + 编辑器掩膜）"]
    View --> Vector["SceneVectorLayer<br/>矢量轮廓 + ROI + 测量形状 + 卡尺预览"]
    View --> Text["AnnotationTextLayer<br/>屏幕分辨率矢量文字（最上层）"]
    View --> Aux["CenterCrosshairLayer / PixelProbeLayer<br/>可选中心准心与 Ctrl 像素探针"]
```

### 2.1 可视化树分层与绘制次序

`ImageSceneView` 按自底向上的可视化树分层合成：

1. **光栅合成层（`rasterHost`：`SceneRasterPresenter` + `ViewportRasterizer`）**，在单张 `WriteableBitmap` 内按顺序写入：
   - **底图**（`Mono8` / `Rgb24` / `Bgr24`，支持空底图独立浏览区域）
   - **编辑器掩膜与有效区域**（`EditorRaster`，仅在 `ImageRegionEditor` 接入编辑会话时生效）
   - **处理域**（`ImageScene.Domain` 或 `Image.Domain`：域外压暗至约 1/3 亮度 + 红色 2 屏幕像素轮廓；空域压暗整图）
   - **结果区域**（`ImageScene.Regions`：2 屏幕像素轮廓或 `FillRegions == true` 时实心填充；多对象经 `RegionObjectColoring` + `OverlayPalette` 相邻分色）
   - **填充类图形叠加**（`ImageScene.Annotations` 中的 `FilledAnnotation`）
2. **矢量叠加层（`SceneVectorLayer`）**，平移缩放仅更新共享 `MatrixTransform`、不重建几何，按顺序绘制：
   - **节点轮廓**（`ImageScene.Contours`）
   - **轮廓类图形叠加**（`ImageScene.Annotations` 中的 `ContourAnnotation`）
   - **ROI**（`ImageScene.Rois` 中未指定样式的已启用 ROI 统一受 `FillRois` 控制。关闭时仅描边，开启时内部填充透明度通道为 `0x48`。旋转矩形的闭合路径须保留 `isFilled: true`，由画刷决定是否填充。）
   - **额外矢量轮廓覆盖**（`ImageScene.OverlayContours`，以 `SceneContourOverlay` 承载测量形状、卡尺与方向箭头）
3. **单对象草稿编辑层（`editCanvas` + `EditorCanvasPresenter`）**：承载 `SceneRoiDraftController` 激活时的交互草稿与手柄；拖拽与外部更新通过 `EditorCanvasPresenter.UpdateSingle` 原地复用保留式图元，仅刷新坐标与变换，避免逐帧重建视觉树。
4. **中心十字准心层（`CenterCrosshairLayer`）**：`ShowCenterCrosshair == true` 时在控件中心固定绘制。
5. **矢量文字层（`AnnotationTextLayer`）**：按屏幕分辨率以灰度抗锯齿渲染 `TextAnnotation`，永远位于图像内容之上且 `IsHitTestVisible = false`。
6. **像素探针层（`PixelProbeLayer`）**：`ShowPixelProbe == true` 时按需挂载于最顶层，按住 `Ctrl` 实时显示原图坐标与灰度/RGB（含 `Mono16`）。

### 2.2 统一坐标换算：`SceneViewMapping`

图像与控件坐标严格通过 [SceneViewMapping.cs](file://Junevy.Imaging.Wpf/Rendering/SceneViewMapping.cs) 换算：

- **像素边缘坐标**：用于视野 `ImagePart`、光栅底图、文字位置与像素拾取（像素 `(x, y)` 占据 `[x, x + 1) × [y, y + 1)`）。
- **像素中心坐标（= 边缘 − 0.5）**：用于矢量轮廓、ROI、测量形状与手柄交互，与 `ImageAnnotationBurner` 离屏烧入保持一致。

> [!NOTE]
> 因为参数化 ROI 的矢量边框位于像素中心坐标，而光栅化后的 `IRegion` 占据整数像素格，将同一几何的矢量 ROI 与光栅区域同时叠画在放大视图中会产生固有的 `[-0.5, +0.5)` 像素视觉偏移。建议界面在“ROI 矢量模式”与“区域光栅模式”之间分开展示，避免重叠双线。

### 2.3 光栅合成性能优化

[SceneRasterPresenter.cs](file://Junevy.Imaging.Wpf/Rendering/SceneRasterPresenter.cs) 与 [IndexedImageRuns.cs](file://Junevy.Imaging.Wpf/Rendering/IndexedImageRuns.cs) 采用按视口分辨率按需合成策略，避免整图复制：

- **外层行带并行 + 拉式 2px 轮廓**：视口像素数达到 50 万以上时启用行带并行（并行度上限 4），每个工作线程复用 1 份 4 行滚动覆盖窗口，在行带内按图层一次合成底图、处理域、区域与叠加，消除整图中间缓冲。
- **列连续 SIMD 快路径**：对 `Mono8`、`Rgb24`、`Bgr24` 的 1:1/列连续采样、`DimOutside` / `DimAll` 以及 32 像素拉式轮廓判定提供向量化路径（AVX2/SSSE3 自动回退标量）。
- **细小区域不丢失**：`IndexedImageRuns.FillCoverageRow` 采用逐源行快判/二分裁剪 + `Math.BigMul` 64 位定点乘法逆元计算屏幕格覆盖，缩小 16 倍查看高分辨率图时细小条码/单像素线仍保持可见。
- **25% 平移保护边复用**：同场景、同缩放比例下平移越出已绘区域时，`ImageSceneView` 在四周各扩展 25% 保护边（受 `MaxRasterSide` 反算上限约束），保护边内平移零重绘；新场景、缩放与笔刷编辑不扩画。
- **后台装载与同步缓存快路径**：`SceneOverlayLoader` 在后台异步读取 `IRegion` 行程并按区域实例引用缓存 `IndexedImageRuns`；场景替换时立即取消未完成的后台读取；若新场景不含 `FilledAnnotation` 且所有处理域与区域均已命中上一场景缓存，直接在 UI 线程走同步快路径回填，不经过线程池调度。
- **离屏自动释放**：控件触发 `Unloaded` 时立即释放 `WriteableBitmap` 与全部行程索引，仅保留 `Scene` 引用；重新 `Loaded` 时按当前 `Scene` 重新装载。

### 显式样式与默认绘制

`ImageScene.Styles` 中按 ID 的 `RoiObjects` 和按全场景非空对象顺序的 `RegionObjects` 优先于 `Roi`、`Region` 默认样式。命中样式时以两个不透明度为准；`SceneVectorLayer` 对 `Opacity == 0` 的 `ContourAnnotation` 直接短路跳过。未命中时保留原填充开关、主题 ROI 画刷和区域 2 屏幕像素轮廓。`ImageScene.Regions` 在赋值时快照列表，区域本身仍由宿主保活。`OverlayStyles.AssignRegionColors` 与 `ResolveRegion` 同时服务于显示和导出，场景级 `Region` 与逐对象 `RegionObjects` 的固定色均参与邻居避让，全固定色时 `O(N)` 早退跳过邻接图。`SceneOverlayLoader` 在源索引序列完全一致且同为无约束样式（含 `Styles == null`）或同一不可变样式实例时直接复用自动分色。显式区域轮廓按原图像素生成，在初次装载或线宽变化时后台计算，单独改色时复用索引。独立区域以直通 Alpha 合成，带底图时按通道混合；实心覆盖与半透明混色在行带入口分派，支持 `Vector256` 的设备按 32 字节掩码跳过全空块，不透明满块直接批量填充，有底图的半透明满块以 AVX2 16 位精确移位恒等式一次混合 8 像素（与 `BlendOverOpaque` 逐字节一致），混合块仅写覆盖位。

## 3. 交互绘制与编辑组件

### 3.1 `SceneRoiDraftController`（主画面草稿 ROI 绘制）

[SceneRoiDraftController.cs](file://Junevy.Imaging.Wpf/Tools/SceneRoiDraftController.cs) 附加到 `ImageSceneView` 上，提供独立于任何业务框架的草稿 ROI 交互闭环：

- 命令：`BeginRectangleCommand`、`BeginRotatedRectangleCommand`、`BeginCircleCommand`、`ConfirmCommand`、`CancelCommand`。
- 属性、方法与事件：`IsReady`、`IsEditing`、`ActiveShape`、`FillDraft`、`DraftStyle`、`ReadGeometry()`、`DraftChanged`（`Action<RoiGeometry>`）、`DraftCommitted`（`Action<RoiGeometry>`）。
- 绘制期间通过轻量重绘叠加草稿手柄与轮廓（支持边框或半透明填充），确认后通过 `DraftCommitted` 发出不可变 `RoiGeometry`。

> 交互编辑架构（分块笔刷、预算历史、几何适配器、测量形状手柄、`EditorOperationRunner` 与手势规则）详见 [[图像处理基础设施/交互编辑与区域求值]]；软资源键清单与宿主接入详见 [[图像处理基础设施/视觉后端扩展与宿主接入指南]]。

### 3.2 `ImageRegionEditor` + `ImageEditorSession`（多对象 ROI 与笔刷掩膜编辑）

[ImageRegionEditor.xaml](file://Junevy.Imaging.Wpf/Views/ImageRegionEditor.xaml) 是纯画布控件，内部组合了 `ImageSceneView`、`ReadOnlyCanvas`（只读预览对象）、`RoiCanvas`（可编辑对象与缩放/旋转手柄）以及可放置自定义工具栏的 `OverlayContent` 槽位：

- **`ImageEditorSession`**（[ImageEditorSession.cs](file://Junevy.Imaging.Wpf/Editing/ImageEditorSession.cs)）：管理当前图像帧（及处理域行索引）、`EditorObjectCollection`（多几何对象增删改查与选中态）、`MaskBrushEditor`（画笔/橡皮擦二值掩膜，自动按处理域裁剪）、统一 `EditHistory`（撤销/重做合并几何拖动、笔划与元数据操作）、工具切换命令（选择/画笔/橡皮擦/添加矩形/旋转矩形/圆/重置视图）及自定义 `IImageEditorTool` 扩展。
- **宿主工具栏**：`OverlayContent` 与 `EditorRoot` 同级。槽位中的 UI 元素默认继承宿主上下文，可用 `DataContext="{Binding EditorSession}"` 切换到会话。槽位使用 `ContentControl` 将工具栏纳入逻辑树，即使编辑页初始未选中，也能在宿主稍后设置上下文时更新绑定。仅使用 `ContentPresenter` 展示 UI 元素会漏掉这种加载顺序。`CanEdit` 只控制画布，命令按钮各自遵循 `CanExecute`，只读时仍可复位。其他输入控件由宿主按需绑定 `IsEnabled`。
- **区域求值**：调用 `session.EvaluateRegionRuns()` 或 `session.EvaluateManagedRegion()`，经 [EditorRegionEvaluator.cs](file://Junevy.Imaging/Editing/EditorRegionEvaluator.cs) 将采用/排除几何与笔刷掩膜组合求值为规范化 `ImageRuns` 或纯托管 `ManagedRegion`。
- **互斥异步操作**：[EditorOperationRunner.cs](file://Junevy.Imaging.Wpf/Editing/EditorOperationRunner.cs) 负责在后台运行耗时算法前自动捕获 `EditorSnapshot`、锁定编辑态、支持取消并在换图时标记过期结果（`IsCurrent == false`）。

## 4. 离屏文字栅格化：`Junevy.Imaging.Text.Gdi`

屏幕显示文字由 `AnnotationTextLayer` 在 UI 线程以 WPF 矢量渲染；而需要把文字烧入像素（`ImageAnnotationBurner.Burn`）时通常运行在后台线程，因此将基于 GDI+ 的 [TextRasterizer.cs](file://Junevy.Imaging.Text.Gdi/TextRasterizer.cs) 拆分为独立扩展包 `Junevy.Imaging.Text.Gdi`（实现 `IAnnotationTextRasterizer`），在保持 `Junevy.Imaging.Wpf` 零 `System.Drawing.Common` 依赖的同时，保证屏幕矢量文字与离屏烧入文字位置与字号一致（详见 [[图像处理基础设施/图形叠加与离屏烧入]]）。
