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

- **零第三方 UI 库依赖**：`Junevy.Imaging.Wpf` 只提供画布渲染、交互手势、命令（`ICommand`）与依赖属性，不内置具体按钮工具栏皮肤。调用方可使用任意 WPF 控件库自定义工具栏与属性表单，直接绑定会话命令和控件属性；也可通过 `ImageRegionEditor.OverlayContent` 放入自定义悬浮工具栏。
- **零视觉后端即可开箱运行**：内置纯托管 `ManagedRegion`、`ManagedImageDomainFactory` 与 `EditorRegionEvaluator`，无需安装任何原生视觉引擎即可完成 `Mono8`/`Rgb24`/`Bgr24` 图像显示、ROI 绘制/显示、区域绘制（几何布尔与笔刷掩膜）与多对象相邻分色显示。
- **高性能视口光栅化**：`ImageSceneView` 按当前视口分辨率采样到单个 `WriteableBitmap`（零整图复制），大视口启用行带并行 + SIMD 与拉式 2px 轮廓判定，同场景同比例平移启用 25% 保护边光栅复用，离屏（`Unloaded`）自动释放光栅与区域索引。
- **主题与本地化无强耦合**：保留 `Theme.Brush.*` 软资源键并内置纯 WPF `DefaultBrushes` 兜底；棋盘格深浅与像素探针支持通过 `UseDarkCheckerboard`、`PixelProbeFormatter` 与静态 `ImageSceneView.DefaultPixelProbeFormatter` 定制。

## 快速上手

### 1. 显示图像与叠加层（`ImageSceneView`）

```xml
<views:ImageSceneView x:Name="SceneView"
                      ShowPixelProbe="True"
                      ShowCenterCrosshair="False" />
```

```csharp
using Junevy.Imaging.Frame;
using Junevy.Imaging.Region;
using Junevy.Imaging.ROI;
using Junevy.Imaging.Wpf.Scene;

// 从已租约化的 IImageFrame 构造场景（支持 Mono8 / Rgb24 / Bgr24、处理域、多对象区域、轮廓、ROI、图形叠加）
using var region = ManagedRegion.FromRuns(ImageRuns.Rectangle(100, 100, 300, 250));
SceneView.Scene = new ImageScene
{
    Image = frame,
    Regions = [region],
    Rois = new RoiSet([new Roi(Guid.NewGuid(), "Search", new RectangleGeometry(50, 50, 350, 300))]),
};
SceneView.FitToWindow();
```

### 2. 主画面草稿 ROI 绘制（`SceneRoiDraftController`）

```csharp
using Junevy.Imaging.Wpf.Tools;

var draft = new SceneRoiDraftController();
draft.Attach(SceneView);
draft.DraftCommitted += roi => { /* 提交新 ROI */ };

// 任意自定义按钮可直接绑定：
// draft.BeginRectangleCommand / BeginRotatedRectangleCommand / BeginCircleCommand / ConfirmCommand / CancelCommand
```

### 3. 区域与掩膜交互编辑（`ImageRegionEditor` + `ImageEditorSession`）

```xml
<views:ImageRegionEditor Session="{Binding EditorSession}" ShowPixelProbe="True">
    <views:ImageRegionEditor.OverlayContent>
        <StackPanel Orientation="Horizontal" VerticalAlignment="Bottom"
                    DataContext="{Binding EditorSession}">
            <Button Content="+旋转矩形" Command="{Binding AddRotatedRectangleCommand}" />
            <Button Content="复位" Command="{Binding ResetViewCommand}" />
        </StackPanel>
    </views:ImageRegionEditor.OverlayContent>
</views:ImageRegionEditor>
```

槽位中的 UI 元素默认继承宿主的 `DataContext`。上例通过 `EditorSession` 绑定会话命令。只读时画布禁用，工具栏按钮由各自的 `CanExecute` 控制，复位仍可用。需要随编辑状态禁用的滑块等控件可单独绑定 `IsEnabled="{Binding CanEdit}"`。

```csharp
using Junevy.Imaging.Editing;
using Junevy.Imaging.Wpf.Editing;

await session.SetImageAsync(frame);
session.SetBrushMask();
session.CanEdit = true;

// 将几何 ROI（采用/排除）与笔刷掩膜求值为纯托管区域
using var region = session.EvaluateManagedRegion();
```

### 4. 离屏烧入叠加与文字（`ImageAnnotationBurner` + `Junevy.Imaging.Text.Gdi`）

```csharp
using Junevy.Imaging.Annotation;
using Junevy.Imaging.Text.Gdi;

using var burned = ImageAnnotationBurner.Burn(frame, annotations, new TextRasterizer());
```

### 5. 自定义形状、相邻分色与烧入

```csharp
var style = new OverlayStyle(Stroke: new(255, 180, 20), Fill: new(0, 160, 255),
    FillOpacity: 96, LineWidth: 2);
var star = PolygonGeometry.Regular(180, 160, 100, 5, innerRadius: 42);
session.AddObject(new EditorObject(Guid.NewGuid(), "五角星", star, style));
var scene = new ImageScene
{
    Image = frame,
    Rois = EditorRegionEvaluator.BuildRoiSet(session.Objects),
    Styles = OverlayStyles.FromEditorObjects(session.Objects)
};
SceneView.Scene = scene;
using var result = ImageAnnotationBurner.Burn(frame, await scene.BuildOverlayAnnotationsAsync());
```

若显示区域，使用 `Regions = [region]` 并设置 `Styles = new OverlayStyles { Region = new OverlayStyle(FillOpacity: 90) }`。边框与填充颜色留空即沿用相邻分色。最多 256 个对象时，自动色尽量避开邻居可见的指定色，两个显式同色的对象仍按用户选择绘制。超过 256 个对象按序轮换，单个输入超过 2048 个对象先取并集。可按 ROI 的 ID（`RoiObjects`）或场景内非空区域对象的零基顺序（`RegionObjects`）替换整套样式。透明度 0 关闭该通道，255 完全不透明。未设样式的对象沿用 `FillRois` 和 `FillRegions`。

默认区域烧入按原图 1:1 复现两像素屏幕轮廓。图外区域参与邻域判断，仅画幅内的边界向右、向下加粗。显式区域线宽以原图像素计。场景复制区域列表，区域资源仍由调用方保活。后台导出时应向标注构建和烧入传入同一个取消令牌，示例使用共享帧和共享区域保护作业寿命。

`ImageSceneView.UpdateDraft` 只接受与当前草稿运行时类型相同的几何。使用草稿控制器时，通过 `SceneRoiDraftController.Begin` 切换形状。直接操作视图时，通过 `ImageSceneView.BeginEdit` 切换。

迁移时将 `EditorObject.ColorArgb/FillArgb` 改为 `Style`，将草稿的两项 ARGB 配置改为 `DraftStyle`。宿主可派生 `CustomRoiGeometry`，实现闭合轮廓与光栅化，在 `view.GeometryTools`、`session.GeometryTools` 分别注册同一类型的交互适配器。[示例代码](samples/Junevy.Imaging.Showcase/MainWindow.Overlays.cs) 演示了约束星角旋转缩放、保留相邻分色及切换烧入预览。

完整纯原生 WPF 演示见 [`samples/Junevy.Imaging.Showcase`](samples/Junevy.Imaging.Showcase/)。

## 构建、测试与打包

```powershell
# 运行全部纯托管与 WPF 自动化测试（串行）
dotnet test Junevy.Imaging.sln -c Release -m:1

# 运行独立光栅性能探针（Release x64）
dotnet test tests/Junevy.Imaging.Wpf.Tests/Junevy.Imaging.Wpf.Tests.csproj -c Release --filter "Category=Perf"

# 一键打包四个库项目（测试与示例项目已设为 IsPackable=false，输出至 artifacts/packages，含 .snupkg）
dotnet pack Junevy.Imaging.sln -c Release

# 或直接打包发布四个 NuGet 包（含 .snupkg）至本地源
dotnet pack Junevy.Imaging.sln -c Release -o "D:\Documents\Nuget\Local"
```

## 许可协议

本项目采用 [MIT + NO CLAUDE License (MITNC-1.0)](LICENSE)（`LicenseRef-MITNC-1.0`）许可协议，公共 NuGet 发布元数据统一配置在 [Directory.Build.props](Directory.Build.props)。

## 文档

- 简易 API 速查与核心功能演示：[docs/API-QuickStart.md](docs/API-QuickStart.md)
- 开发契约与架构边界：[AGENTS.md](AGENTS.md)
- 知识库（Obsidian Vault）：[Junevy.Imaging.Wiki/知识库首页.md](Junevy.Imaging.Wiki/知识库首页.md)
