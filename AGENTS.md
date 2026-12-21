# Junevy.Imaging 开发与架构约束

最后核对：2026-12-19。本仓库承载纯托管 .NET 8 图像处理基础库、区域游程代数与零第三方 UI 依赖 WPF 图像显示/交互编辑控件套件（解决方案 `Junevy.Imaging.sln`）。知识库位于仓库内 `Junevy.Imaging.Wiki/`。
## 0. 铁律
1. 核心逻辑代码必须书写简体中文注释。
2. 代码修改完毕后，必须更新对应的Wiki内容，若涉及Readme、Agents中的内容变更，必须同步更新。
3. 时间复杂度为核心目标，若有建议、更优的实施方式，必须提出并询问。

## 1. 包与依赖红线

| 项目                                | TFM              | 允许依赖                                     | 不可越过的边界                                                                                                                                                                                                                                                                            |
| --------------------------------- | ---------------- | ---------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `Junevy.Imaging`                  | `net8.0`         | **0 外部 NuGet 包**                         | 不依赖 WPF、GDI+、第三方日志库、DI 容器或原生视觉引擎；仅对 `Junevy.Imaging.RegionAlgorithms` 与 `Junevy.Imaging.Tests` 开放 `InternalsVisibleTo`                                                                                                                                                             |
| `Junevy.Imaging.Wpf`              | `net8.0-windows` | 仅 `Junevy.Imaging`（纯 WPF）                | **无外壳纯画布**：严禁依赖第三方 UI 控件库、宿主资源项目、DI/MVVM 框架、日志库、`System.Drawing.Common` 或任何原生视觉引擎（由 `HeadlessControlsTests` 反射断言守护）；只通过 `ICommand`、事件、`OverlayContent` 槽位与依赖属性暴露能力；保留 `Theme.Brush.*` 软资源键并以 `DefaultBrushes` 兜底，无主题字典也可直接运行；仅对 `Junevy.Imaging.Wpf.Tests` 开放 `InternalsVisibleTo` |
| `Junevy.Imaging.RegionAlgorithms` | `net8.0`         | 仅 `Junevy.Imaging`                       | 纯托管区域算法（阈值、形态学、连通分量、行程几何、区域特征、形状光栅化），不依赖宿主部署目标或原生视觉库                                                                                                                                                                                                                               |
| `Junevy.Imaging.Text.Gdi`         | `net8.0-windows` | `Junevy.Imaging`、`System.Drawing.Common` | 可选的后台线程安全 GDI+ 文字测量与抗锯齿 RLE 栅格化器（`TextRasterizer`），避免让 `Junevy.Imaging.Wpf` 强拖 `System.Drawing.Common`                                                                                                                                                                             |

## 2. 图像帧、租约与处理域契约

- **租约所有权**：像素只经租约读取，`IImageFrame` / `IImageMask` 不暴露不计租约的 `Memory`。租约计数规则统一在 `LeasedResource`（退役后拒绝新租约；已退役且无租约的那一刻释放，只释放一次，释放在锁外）：帧与掩膜经内部 `LeasedMemory` 派生自它，新增需要"退役后等最后一个租约"的资源同样派生，不再手写计数。
- **处理域不变量**：`IImageFrame.Domain`（`null` = 整图）一帧一域、创建后不可变，**且恰好是一个区域对象**（`ObjectCount == 1`，空区域也是一个对象）；由 `PooledImageFrame.Create` 统一校验，不满足抛 `ArgumentException`。
- **域寿命绑定像素存储**：`DomainMemoryOwner` 在最后一个租约结束时**先释放像素、再释放域**，帧不单独释放域；读取域并借用其区域前须已持有帧租约。
- **派生共享**：`ImageFrameSharing.Share(source)` 借用源域（源租约保证寿命）；`Share(source, domain)` 接管新域，任一失败都释放新域与租约；传入源帧自己的域直接拒绝且不释放它。
- **纯托管区域**：`IRegion` 暴露后端无关游程读取契约（`ReadRunsAsync`、`ReadUnionRunsAsync`、`Bounds`）；无视觉后端时使用 `ManagedRegion`（不可变单/多对象实现，`FromRuns`/`FromObjects`/`FromRoiSet`/`FromMask`/`FromBinaryBuffer`）与 `ManagedImageDomainFactory`；区域集合运算、掩膜转换、域外填充与内边界提取统一由 `RegionRunsAlgebra` 与 `RegionOutline` 提供，多对象相邻分色由 `RegionObjectColoring` 与 `OverlayPalette` 提供。

## 3. 坐标系、渲染性能与烧入契约

- **编辑器槽位**：`EditorRoot` 绑定会话，`Viewport` 绑定 `CanEdit`。`OverlayContent` 的 UI 元素默认继承宿主上下文，须放在两者之外，保留只读时的复位等操作。
- **样式与分色**：编辑对象、草稿、场景及烧入使用 `OverlayStyle`。默认沿用 `FillRois` / `FillRegions` 和 2 屏幕像素区域轮廓。同屏区域通过 `OverlayStyles` 统一解析，场景级 `Region` 与逐对象 `RegionObjects` 的可见指定色均参与邻接避让，指定色冲突时保留用户选择；所有对象均已全指定色时 $O(N)$ 早退跳过邻接图，否则按外接框上边界排序做扫描线剪枝。`SceneOverlayLoader` 在源索引序列一致且同为无约束样式（含 `Styles == null`）或同一不可变样式实例时复用自动分色。邻接窗口和距离运算采用 64 位整数，防止域外坐标溢出。默认区域烧入先按完整区域求四邻域内边界，再对画幅内的边界向右、向下加粗。显式区域轮廓用 `RegionOutline` 的图像像素线宽，索引按源与线宽复用。
- **扩展形状**：多边形按像素中心奇偶规则扫描（纵跨 $\le \varepsilon$ 的近水平边保留完整横向区间，跨越扫描线容差界线时仍计一次交点），直接输出裁剪后的游程。自定义计算型 ROI 派生 `CustomRoiGeometry`，提供不可变闭合轮廓和可重入的 `IRoiRasterizer` 实现，交互适配器分别在视图和会话注册。纯显示型 `EditorGeometry` 不参与区域求值。

- **统一坐标换算**：图像与控件坐标只经 `SceneViewMapping` 换算：视野（`ImagePart`）、光栅底图、文字与像素拾取使用**像素边缘坐标**；轮廓、ROI、测量形状与交互编辑使用**像素中心坐标**（= 边缘 − 0.5），与 `ImageAnnotationBurner` 离屏烧入一致。因矢量几何落在像素中心而光栅区域占用整数像素格 `[ceil(L), ceil(L)+1)`，同图叠加显示时矢量边与光栅边存在 `[-0.5, +0.5)` 像素固有差异——界面不应把同一几何的矢量 ROI 与光栅 `IRegion` 同时叠画在一起。
- **光栅合成性能纪律**：
  - 禁止整图复制、大临时数组与全分辨率显示缓冲。`ImageSceneView` 经 `SceneRasterPresenter` 在当前视口分辨率下按需采样绘制到单个 `WriteableBitmap`：大视口（≥ 50 万像素）走外层行带并行（并行度上限 4）+ 行带内按图层推进 + 拉式 2px 轮廓判定（每线程复用 1 份 4 行窗口）；列连续 `Mono8`/`Rgb24`/`Bgr24`、`DimOutside`/`DimAll`、32 像素轮廓与实心/半透明区域叠加走 SIMD 快路径。
  - `IndexedImageRuns.FillCoverageRow` 使用逐源行快判/二分裁剪 + `Math.BigMul` 64 位定点乘法逆元，保证缩小时细小区域（如细条码）在采样中心之间不丢失；放大有区域轮廓时按设备像素分辨率栅格化，轮廓恒为 2 个屏幕像素。
  - `SceneOverlayLoader` 在后台读取区域行程并按实例复用索引，全部缓存命中时走同步快路径（不排线程池）；离屏（`Unloaded`）立即释放光栅位图与行程索引，只保留 `Scene` 值，重新上屏（`Loaded`）时重新装载。
  - `ImageSceneView` 在同场景、同比例平移越界时四周各扩 25% 保护边（受 `MaxRasterSide` 反算上限约束），保护边内平移零重绘；新场景、缩放与笔刷编辑不扩画。
  - 所有光栅优化必须通过 `SceneRasterSnapshotTests`（23 组逐字节 SHA-256 快照）与 `IndexedImageRunsCoverageTests`（307 组属性测试）验证零视觉退化。
- **矢量与离屏烧入**：轮廓、ROI、测量形状在 `SceneVectorLayer` 绘制，文字在最上层 `AnnotationTextLayer` 按屏幕分辨率清晰渲染；画进像素统一经 `ImageAnnotationBurner`（灰度配灰色保持 Mono8，否则 Bgr24；先画非文字项再画文字，含文字时必传 `IAnnotationTextRasterizer`，如 `Junevy.Imaging.Text.Gdi.TextRasterizer`）。
- **交互编辑**：`ImageEditorSession` 持有撤销/重做历史、笔刷掩膜（`MaskBrushEditor`）、对象集合与 `EditorOperationRunner`（互斥异步作业与不可变 `EditorSnapshot`）；ROI/掩膜组合求值统一走 `EditorRegionEvaluator`；普通多边形拖动采用只读顶点投影，提交时固化，零位移不记历史。二值笔刷按脏行更新游程，回放和取消也须失效缓存。`UpdateDraft` 只同步相同运行时类型的几何，切换形状走 `Begin` 或 `BeginEdit`。主视图草稿绘制由 `SceneRoiDraftController` 驱动。

## 4. 二维几何与标定契约

- `Geometry2D`（`Point2D`/`Segment2D`/`Circle2D`/`RotatedRectangle2D`）、`AffineTransform2D`、`CaliperPreviewGeometry`、`CameraModel`、`Homography2D`、`PlaneCalibration` 均为纯托管不可变值类型/记录，不持有原生资源。
- `AffineTransform2D` 的几何变换仅允许相似变换（错切、镜像、全零结构体抛异常）。

## 5. 测试、打包与知识库维护

- 修改后须串行执行 `dotnet test Junevy.Imaging.sln -c Release -m:1` 验证 `Junevy.Imaging.Tests` 与 `Junevy.Imaging.Wpf.Tests` 全通过；涉及光栅热路径时另跑 `SceneRasterPerfProbeTests`（`--filter "Category=Perf"`）。
- 发布至本地源 `D:\Documents\Nuget\Local` 时，若覆盖同一预发布版本号，须同步清理 `%USERPROFILE%\.nuget\packages\junevy.imaging*\<版本>` 缓存；正式版递增语义化版本号。
- 变更公共契约、包结构或渲染/租约规则时，同步更新本文件、`README.md` 与 `Junevy.Imaging.Wiki/`（`项目结构快照.md` 及对应主题笔记）。
