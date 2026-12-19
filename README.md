# Junevy.Imaging

纯托管 .NET 8 图像处理基础库、区域游程代数与零第三方 UI 依赖的 WPF 图像显示/交互绘制控件套件。

## 包清单

| 包名 | 目标框架 | 依赖 | 说明 |
| --- | --- | --- | --- |
| `Junevy.Imaging` | `net8.0` | 无（0 第三方包） | 零拷贝图像帧租约、RLE 区域与集合代数、`ManagedRegion`、ROI 模型与光栅化、图形叠加与离屏烧入、二值掩膜笔刷编辑、二维几何与标定 |
| `Junevy.Imaging.Wpf` | `net8.0-windows` | `Junevy.Imaging`（纯 WPF，0 第三方 UI 库） | 无外壳纯画布控件 `ImageSceneView` 与 `ImageRegionEditor`（行带并行 + SIMD 视口光栅器、保护边平移复用、矢量层、文字层）、`ImageEditorSession`（全部 `ICommand` 与状态属性）、`SceneRoiDraftController` |
| `Junevy.Imaging.RegionAlgorithms` | `net8.0` | `Junevy.Imaging` | 纯托管阈值、形态学、连通分量、行程几何变换、区域特征与形状光栅化 |
| `Junevy.Imaging.Text.Gdi` | `net8.0-windows` | `Junevy.Imaging`、`System.Drawing.Common` | 可选的线程安全 GDI+ 抗锯齿文字测量与 RLE 栅格化器（供 `ImageAnnotationBurner` 离屏烧入文字） |

## 设计原则

- **零第三方 UI 库依赖**：`Junevy.Imaging.Wpf` 只提供画布渲染、交互手势、命令（`ICommand`）与依赖属性，不内置具体按钮工具栏皮肤。调用方可使用任意 WPF 控件库自定义工具栏与属性表单，直接绑定会话命令和控件属性。
- **开箱即用**：内置纯托管 `ManagedRegion` 与 `EditorRegionEvaluator`，不安装 HALCON 或 OpenCV 也可完成图像显示（`Mono8`/`Rgb24`/`Bgr24`）、ROI 绘制/显示、区域绘制（几何布尔与笔刷掩膜）/多对象分色显示。
