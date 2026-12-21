# Junevy.Imaging 简易 API 速查与核心功能演示

本手册整理自当前仓库实际代码，提供四个库包的核心公开 API 速查，以及覆盖**图像帧租约、区域游程代数、纯托管区域算法、离屏烧入、二维几何标定、WPF 画布显示与交互编辑**的精简可参考示例。

完整可运行的原生 WPF 演示项目位于 [samples/Junevy.Imaging.Showcase](../samples/Junevy.Imaging.Showcase/MainWindow.xaml.cs)。

---

## 一、包清单与选型

| 包名 | TFM | 外部依赖 | 适用场景 |
| --- | --- | --- | --- |
| [`Junevy.Imaging`](../Junevy.Imaging/Junevy.Imaging.csproj) | `net8.0` | 无 | 图像帧租约、处理域、RLE 区域与集合运算、ROI、笔刷掩膜、图形叠加与离屏烧入、二维几何与平面标定 |
| [`Junevy.Imaging.RegionAlgorithms`](../Junevy.Imaging.RegionAlgorithms/Junevy.Imaging.RegionAlgorithms.csproj) | `net8.0` | `Junevy.Imaging` | 纯托管灰度阈值、形态学（矩形/圆形核）、4/8 连通分量、矩/外接几何/拓扑特征、解析形状光栅化 |
| [`Junevy.Imaging.Text.Gdi`](../Junevy.Imaging.Text.Gdi/Junevy.Imaging.Text.Gdi.csproj) | `net8.0-windows` | `Junevy.Imaging`、`System.Drawing.Common` | 后台线程安全的 GDI+ 抗锯齿文字栅格化（仅在需要**离屏烧入文字**时引入） |
| [`Junevy.Imaging.Wpf`](../Junevy.Imaging.Wpf/Junevy.Imaging.Wpf.csproj) | `net8.0-windows` | `Junevy.Imaging`（纯 WPF） | 无外壳纯画布显示控件 `ImageSceneView`、草稿控制器 `SceneRoiDraftController`、交互编辑器 `ImageRegionEditor` + `ImageEditorSession` |

---

## 二、核心 API 速查

### 1. 图像帧与租约（`Junevy.Imaging.Frame`）

> 契约：像素只能通过 `AcquireLease()` 读取；帧 `Dispose()` 后立即退役并拒绝新租约，底层内存在**最后一个租约释放**时回收。

| 类型 | 关键成员 | 说明 |
| --- | --- | --- |
| [`OwnedImageMemory`](../Junevy.Imaging/OwnedImageMemory.cs) | `Allocate(int length)` / `FromHandle(SafeHandle pixels, int length)` | 分配或接管底层原生/非托管像素内存 |
| [`PooledImageFrame`](../Junevy.Imaging/Frame/PooledImageFrame.cs) | `Create(owner, width, height, stride, pixelFormat, length, domain = null)` | 创建不可变图像帧（支持 `Mono8` / `Rgb24` / `Bgr24`）；非 `null` 的 `domain` 必须满足 `ObjectCount == 1` |
| [`IImageFrame`](../Junevy.Imaging/Frame/IImageFrame.cs) | `Width`, `Height`, `Stride`, `PixelFormat`, `Domain`, `AcquireLease()` | 只读图像帧接口；获取 `IImageFrameLease` 后通过 `lease.Memory.Span` 读像素 |
| [`ImageFrameSharing`](../Junevy.Imaging/Frame/ImageFrameSharing.cs) | `Share(source)` / `Share(source, newDomain)` / `FromLease(...)` | 零拷贝共享像素：前者借用源域，后者接管新单对象处理域（失败自动释放新域） |
| [`ImageFrameTools`](../Junevy.Imaging/Frame/ImageFrameTools.cs) | `CopyMono8(ptr, w, h)` / `CopyPixels(...)` / `ValidateMono8Image(...)` | 从原生指针拷贝创建帧与格式校验 |

### 2. 区域游程、集合代数与分色（`Junevy.Imaging.Region`）

| 类型 | 关键成员 | 说明 |
| --- | --- | --- |
| [`ImageRuns`](../Junevy.Imaging/Region/ImageRuns.cs) | `Empty`, `Count`, `Rows`, `ColumnStarts`, `ColumnEnds`, `Rectangle(top, left, bottom, right)` | 不可变 RLE 游程（每段含闭区间 `[ColumnStarts[i], ColumnEnds[i]]`） |
| [`ManagedRegion`](../Junevy.Imaging/Region/ManagedRegion.cs) | `CreateEmpty()`, `FromRuns(runs)`, `FromObjects(list)`, `FromRoiSet(w, h, rois, domain)`, `FromMask(mask)`, `FromBinaryBuffer(span, w, h)`, `Share()` | 纯托管 `IRegion` 实现；提供 `ObjectCount`, `Objects`, `Area`, `CenterX`, `CenterY`, `Bounds`, `ReadRunsAsync`, `ReadUnionRunsAsync` |
| [`RegionRunsAlgebra`](../Junevy.Imaging/Region/RegionRunsAlgebra.cs) | `Normalize`, `Union`, `Intersect`, `Difference`, `Area`, `ComputeBounds`, `Translate`, `ClipToImage`, `FromMask`, `ToMask`, `FillOutside`, `SearchArea` | 纯托管游程布尔运算、裁剪平移、掩膜互转、域外填充与搜索区计算 |
| [`RegionOutline`](../Junevy.Imaging/Region/RegionOutline.cs) | `Outline(runs, lineWidth)` / `OutlineAsync(region, lineWidth)` / `FillAsync(region)` | 提取区域 8 邻域内边界游程 |
| [`RegionObjectColoring`](../Junevy.Imaging/Region/RegionObjectColoring.cs) | `ReadObjectsAsync(region)` / `Assign(objects, colorCount)` | 多对象按邻接图自动分色（≤256 对象做邻接避让） |
| [`ImageRunsCodec`](../Junevy.Imaging/Region/ImageRunsCodec.cs) | `Write(stream, runs, token)` / `Read(stream, length, w, h, token)` | 游程二进制流序列化/反序列化 |

### 3. ROI 模型与区域求值（`Junevy.Imaging.ROI` / `Junevy.Imaging.Editing`）

| 类型 | 关键成员 | 说明 |
| --- | --- | --- |
| [`RoiGeometry`](../Junevy.Imaging/ROI/RoiGeometry.cs) | `RectangleGeometry(left, top, right, bottom)`<br>`RotatedRectangleGeometry(cx, cy, angleRad, halfW, halfH)`<br>`CircleGeometry(cx, cy, radius)`<br>`PolygonGeometry(vertices)` / `PolygonGeometry.Regular(...)`<br>`CustomRoiGeometry`（自定义基类） | 像素中心坐标系下的不可变 ROI 几何；`PolygonGeometry` 与 `CustomRoiGeometry` 实现 `IRoiRasterizer` |
| [`Roi`](../Junevy.Imaging/ROI/Roi.cs) / [`RoiSet`](../Junevy.Imaging/ROI/RoiSet.cs) | `new Roi(id, name, geometry, RoiPurpose.Adopt/Reject, enabled)`<br>`RoiSet.Upsert(roi)` / `Remove(id)` | 不可变 ROI 与集合；`Adopt` 取并集、`Reject` 做差集 |
| [`MaskBrushEditor`](../Junevy.Imaging/Editing/MaskBrushEditor.cs) | `BeginStroke(x, y, size, mode)` / `ContinueStroke` / `EndStroke` / `CancelStroke` / `Clear` / `GetRuns()` | 32×32 分块增量二值笔刷（内置 `EditHistory` 撤销/重做与按脏行缓存游程） |
| [`EditorRegionEvaluator`](../Junevy.Imaging/Editing/EditorRegionEvaluator.cs) | `BuildRoiSet(objects)` / `EvaluateRuns(...)` / `EvaluateBrush(...)` / `EvaluateRegion(...)` | 将几何 ROI 与笔刷掩膜按 `BrushCombineMode` 合成最终 `ImageRuns` 或 `ManagedRegion` |

### 4. 纯托管区域算法（`Junevy.Imaging.RegionAlgorithms`）

所有方法集中在静态类 [`RegionAlgorithms`](../Junevy.Imaging.RegionAlgorithms/RegionAlgorithms.Threshold.cs)：

| 分类 | 核心方法 | 说明 |
| --- | --- | --- |
| **灰度阈值** | `FromGrayRange(pixels, w, h, stride, domain, minGray, maxGray, maxDegreeOfParallelism = 1)` | 单遍扫描 `Mono8` 像素直接产出游程，域外不读，支持行带并行 |
| **形态学** | `DilateRectangle` / `ErodeRectangle(runs, w, h, anchorX, anchorY)`<br>`DilateCircle` / `ErodeCircle(runs, diameter, anchor)`<br>`OpenCircle` / `CloseCircle(runs, diameter, anchor1, anchor2)` | 矩形核为 $O(R_{\text{in}}+R_{\text{out}})$ 纯行程可分离实现；圆形核为精确二维平方欧氏距离变换 |
| **连通分量** | `SplitConnected(runs, eightConnected, output)` / `CountConnectedComponents(runs)` | 双指针扫线 + 并查集切分 4/8 连通区域 |
| **区域特征** | `ComputeMoments(runs)`<br>`ComputeConvexHull(runs, dest)`<br>`ComputeSmallestRectangle2(hull)` / `ComputeSmallestCircle(hull)`<br>`ComputeMaxDiameter(hull)` / `ComputeInnerRectangle1(runs)` / `ComputeTopology(runs)` | $O(R)$ 零分配计算面积/重心/二阶中心矩/主轴方向、凸包、最小外接旋转矩形/圆、最大内接矩形及欧拉数/孔洞数 |
| **形状光栅化** | `CreateRectangle1(bounds)` / `CreateRectangle2(row, col, phi, l1, l2)` / `CreateCircle(row, col, r)` / `CreateEllipse(row, col, phi, ra, rb)` | 解析式直接生成标准区域游程 |
| **网格变换** | `Transform(runs, w, h, RunsGridTransform)` | 90°/180°/270° 旋转与水平/垂直翻转 |

### 5. 图形叠加、样式与离屏烧入（`Junevy.Imaging.Annotation` + `Junevy.Imaging.Text.Gdi`）

| 类型 | 关键成员 | 说明 |
| --- | --- | --- |
| [`ImageAnnotationSet`](../Junevy.Imaging/Annotation/ImageAnnotation.cs) | 组合 `FilledAnnotation`、`ContourAnnotation`、`TextAnnotation` | 不可变标注集合；`IsGray` 决定灰度底图烧入后是否保持 `Mono8` |
| [`OverlayStyle`](../Junevy.Imaging/Annotation/OverlayStyles.cs) / `OverlayStyles` | `Stroke`, `Fill`, `StrokeOpacity`, `FillOpacity`, `LineWidth`<br>`Roi`, `Region`, `RoiObjects`, `RegionObjects`<br>`FromEditorObjects(objects)` / `BuildAnnotationsAsync(...)` | 统一控制显示与烧入样式；颜色留空自动沿用 ROI 角色色或相邻分色 |
| [`ImageAnnotationBurner`](../Junevy.Imaging/Annotation/ImageAnnotationBurner.cs) | `Burn(source, annotations, textRasterizer = null, token = default)` / `OutputFormat(...)` | 纯托管离屏烧入生成新 `IImageFrame`（非文字项先画，文字项置顶） |
| [`TextRasterizer`](../Junevy.Imaging.Text.Gdi/TextRasterizer.cs) | `new TextRasterizer()`、`Measure(text, pixels)`、`Rasterize(text, output)` | 实现 `IAnnotationTextRasterizer`，后台线程安全，用完需 `Dispose()` |

### 6. 二维几何与平面标定（`Junevy.Imaging.Geometry`）

| 类型 | 关键成员 | 说明 |
| --- | --- | --- |
| [`Geometry2D`](../Junevy.Imaging/Geometry/Geometry2D.cs) | `Point2D`, `Segment2D`, `Circle2D`, `RotatedRectangle2D` | 纯托管不可变二维图元 |
| [`AffineTransform2D`](../Junevy.Imaging/Geometry/AffineTransform2D.cs) | `FromPoses(refX, refY, refAngle, x, y, angle, scale = 1)` / `Inverse()` / `Apply(shape)` | 2D 相似变换（仅允许刚体/等比相似，错切与镜像会抛异常） |
| [`Homography2D`](../Junevy.Imaging/Geometry/Homography2D.cs) / [`PlaneCalibration`](../Junevy.Imaging/Geometry/PlaneCalibration.cs) | `Homography2D.FromAffine` / `FromCameraPose` / `TryTransformPoint`<br>`PlaneCalibration.TryPixelToWorld` / `TryWorldToPixel` | 单应矩阵与像素 ↔ 世界坐标双向标定（可选叠加 `CameraModel` 畸变模型） |
| [`CaliperPreviewGeometry`](../Junevy.Imaging/Geometry/CaliperPreviewGeometry.cs) | `BuildCircleCalipers` / `BuildSegmentCalipers` / `BuildCrosses` | 生成找圆/找边卡尺预览轮廓与方向箭头 |

### 7. WPF 显示与交互编辑控件（`Junevy.Imaging.Wpf`）

| 类型 | 关键成员 | 说明 |
| --- | --- | --- |
| [`ImageScene`](../Junevy.Imaging.Wpf/Scene/ImageScene.cs) | `Image`, `Domain`, `Regions`, `FillRegions`, `Rois`, `FillRois`, `Contours`, `Annotations`, `Styles`, `BuildOverlayAnnotationsAsync()` | 不可变显示场景快照；`BuildOverlayAnnotationsAsync()` 可将当前场景叠加直接转为烧入标注 |
| [`ImageSceneView`](../Junevy.Imaging.Wpf/Views/ImageSceneView.cs) | `Scene`, `ImagePart`, `ShowPixelProbe`, `ShowCenterCrosshair`, `FitToWindow()`, `FitToWindowCommand`, `ZoomInCommand`, `ZoomOutCommand`, `TryWindowToImage` | 无外壳纯画布控件（行带并行 + SIMD 视口光栅化、25% 平移保护边缓存、滚轮缩放/拖拽平移） |
| [`SceneRoiDraftController`](../Junevy.Imaging.Wpf/Tools/SceneRoiDraftController.cs) | `Attach(view)`, `Begin(shape, initial, filled)`, `Confirm()`, `Cancel()`, `DraftCommitted` 及全套 `ICommand` | 挂接在 `ImageSceneView` 上的单草稿交互绘制控制器 |
| [`ImageRegionEditor`](../Junevy.Imaging.Wpf/Views/ImageRegionEditor.xaml.cs) + [`ImageEditorSession`](../Junevy.Imaging.Wpf/Editing/ImageEditorSession.cs) | 控件：`Session`, `OverlayContent`, `ShowPixelProbe`<br>会话：`SetImageAsync`, `SetBrushMask`, `CanEdit`, `Objects`, `EvaluateManagedRegion`, `UndoCommand`/`RedoCommand`/`UsePaintCommand`/`UseEraseCommand`/`AddRectangleCommand` 等 | 多对象 ROI + 笔刷掩膜交互编辑套件；自定义悬浮工具栏放进 `OverlayContent` 槽位即可 |

---

## 三、核心功能简易演示

### 演示 1：创建租约图像帧、绑定处理域与零拷贝共享

```csharp
using Junevy.Imaging.Frame;
using Junevy.Imaging.Region;

// 1. 分配像素内存并填充测试灰度图（Mono8，640×480）
const int width = 640, height = 480;
var owner = OwnedImageMemory.Allocate(width * height);
var pixels = owner.Memory.Span;
for (var y = 0; y < height; y++)
    for (var x = 0; x < width; x++)
        pixels[y * width + x] = (byte)((x + y) & 255);

using var frame = PooledImageFrame.Create(owner, width, height, width, ImagePixelFormat.Mono8, width * height);

// 2. 零拷贝派生一个带局部处理域的子帧（接管 domain 寿命，不复制像素）
// 注意：ImageRuns.Rectangle 参数顺序为 (top, left, bottom, right)
var roiDomain = ManagedRegion.FromRuns(ImageRuns.Rectangle(top: 100, left: 120, bottom: 380, right: 520));
using var reducedFrame = ImageFrameSharing.Share(frame, roiDomain);

// 3. 安全读取像素（必须通过 AcquireLease）
using (var lease = reducedFrame.AcquireLease())
{
    var centerPixel = lease.Memory.Span[(height / 2) * reducedFrame.Stride + (width / 2)];
    Console.WriteLine($"中心像素灰度: {centerPixel}, 域面积: {reducedFrame.Domain!.Area}");
}
```

### 演示 2：ROI 组合求值与区域游程集合代数

```csharp
using Junevy.Imaging.Region;
using Junevy.Imaging.ROI;

// 1. 构造采用（Adopt）与排除（Reject）ROI（支持矩形、旋转矩形、圆、正多边形）
var rois = new RoiSet([
    new Roi(Guid.NewGuid(), "外框", new RectangleGeometry(left: 50, top: 50, right: 450, bottom: 350), RoiPurpose.Adopt),
    new Roi(Guid.NewGuid(), "中心挖孔", new CircleGeometry(centerX: 250, centerY: 200, radius: 60), RoiPurpose.Reject),
    new Roi(Guid.NewGuid(), "附加六边形", PolygonGeometry.Regular(x: 460, y: 200, radius: 50, sides: 6), RoiPurpose.Adopt),
]);

// 2. 直接光栅化为纯托管区域（Adopt 取并集，Reject 做差集）
using var searchRegion = ManagedRegion.FromRoiSet(640, 480, rois);
Console.WriteLine($"搜索区面积: {searchRegion.Area:N0} px, 包围框: {searchRegion.Bounds}");

// 3. 纯托管游程集合运算（并/交/差 + 平移 + 内边界提取）
var r1 = ImageRuns.Rectangle(top: 10, left: 10, bottom: 80, right: 120);
var r2 = RegionRunsAlgebra.Translate(r1, rowOffset: 20, columnOffset: 40);
var diff = RegionRunsAlgebra.Difference(r1, r2);
var border = RegionOutline.Outline(diff, lineWidth: 2);
Console.WriteLine($"差集面积: {RegionRunsAlgebra.Area(diff)}, 2px 内边界行程数: {border.Count}");
```

### 演示 3：端到端纯托管视觉检测流水线（阈值 → 形态学 → 连通分量 → 特征提取 → 分色）

```csharp
using Junevy.Imaging.Frame;
using Junevy.Imaging.Region;
using Junevy.Imaging.RegionAlgorithms;

// 假设已有 Mono8 帧 frame 与可选处理域 domainRuns（null 表示整图）
ImageRuns thresholdRuns;
using (var lease = frame.AcquireLease())
{
    // 1. 灰度阈值直接生成行程（支持多核并行）
    thresholdRuns = RegionAlgorithms.FromGrayRange(
        lease.Memory.Span, frame.Width, frame.Height, frame.Stride,
        domain: null, minGray: 180, maxGray: 255, maxDegreeOfParallelism: 4);
}

// 2. 圆形核开运算去除孤立噪点（直径 5，腐蚀/膨胀锚点均为 2）
var cleaned = RegionAlgorithms.OpenCircle(thresholdRuns, diameter: 5, erosionAnchor: 2, dilationAnchor: 2);

// 3. 8 邻域连通分量分割
var blobs = new List<ImageRuns>();
RegionAlgorithms.SplitConnected(cleaned, eightConnected: true, blobs);

// 4. 逐目标提取矩、凸包、最小外接旋转矩形与拓扑（孔洞/欧拉数）
var qualified = new List<ImageRuns>();
foreach (var blob in blobs)
{
    var moments = RegionAlgorithms.ComputeMoments(blob);
    if (moments.Area < 50) continue; // 面积过滤

    qualified.Add(blob);
    var hullBuf = new RegionAlgorithms.IntPoint[Math.Max(16, blob.Count * 2)];
    var hullLen = RegionAlgorithms.ComputeConvexHull(blob, hullBuf);
    var minRect = RegionAlgorithms.ComputeSmallestRectangle2(hullBuf.AsSpan(0, hullLen));
    var topo = RegionAlgorithms.ComputeTopology(blob);

    Console.WriteLine(
        $"目标面积={moments.Area:F0}, 质心=({moments.CenterX:F1},{moments.CenterY:F1}), " +
        $"外接矩形=({minRect.Length1 * 2:F1}×{minRect.Length2 * 2:F1}), 孔洞数={topo.HolesNum}");
}

// 5. 封装为多对象区域并计算邻接避让配色索引
using var multiRegion = ManagedRegion.FromObjects(qualified);
var colorIndices = RegionObjectColoring.Assign(qualified, Junevy.Imaging.Annotation.OverlayPalette.RegionObjects.Count);
```

### 演示 4：离屏叠加与抗锯齿文字烧入（`ImageAnnotationBurner` + `Junevy.Imaging.Text.Gdi`）

```csharp
using Junevy.Imaging.Annotation;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Region;
using Junevy.Imaging.Text.Gdi;

// 1. 组装填充、轮廓与文字标注（非文字按序先画，文字自动置顶）
var defectRuns = ImageRuns.Rectangle(top: 120, left: 160, bottom: 200, right: 280);
var outlineRuns = RegionOutline.Outline(defectRuns, lineWidth: 2);

var annotations = new ImageAnnotationSet([
    new FilledAnnotation(defectRuns, new AnnotationColor(255, 60, 60), opacity: 70),
    new FilledAnnotation(outlineRuns, new AnnotationColor(255, 60, 60), opacity: 255),
    new TextAnnotation("NG: 划痕 120×80", emPixels: 18, left: 160, top: 96, new AnnotationColor(255, 220, 40)),
]);

// 2. 离屏烧入（Mono8 遇彩色标注自动升级为 Bgr24；纯灰标注则保持 Mono8）
using var textRasterizer = new TextRasterizer();
using var burnedFrame = ImageAnnotationBurner.Burn(frame, annotations, textRasterizer);
Console.WriteLine($"烧入完成，输出格式: {burnedFrame.PixelFormat}");
```

### 演示 5：二维相似变换、平面标定与卡尺预览

```csharp
using Junevy.Imaging.Geometry;

// 1. 根据模板参考位姿与当前匹配位姿构造 2D 相似变换，跟随变换检测线段
var transform = AffineTransform2D.FromPoses(
    refX: 100, refY: 100, refAngle: 0,
    x: 135, y: 120, angle: Math.PI / 12, scale: 1.0);

var templateEdge = new Segment2D(80, 100, 180, 100);
var trackedEdge = transform.Apply(templateEdge);

// 2. 生成找边卡尺预览轮廓（8 个卡尺，长 30px、宽 10px）
var caliperPreview = CaliperPreviewGeometry.BuildSegmentCalipers(
    trackedEdge, caliperCount: 8, caliperLength: 30, caliperWidth: 10);

// 3. 像素 ↔ 物理世界坐标平面标定（示例：0.05 mm/pixel，无镜头畸变模型）
var pixelToMm = Homography2D.FromAffine(new AffineTransform2D(0.05, 0, 0, 0.05, 0, 0));
var calibration = new PlaneCalibration(lens: null, pixelToMm, unit: "mm", kind: CalibrationKind.NPoint);
if (calibration.TryPixelToWorld(new Point2D(trackedEdge.StartX, trackedEdge.StartY), out var worldPt))
    Console.WriteLine($"起点物理坐标: ({worldPt.X:F3}, {worldPt.Y:F3}) {calibration.Unit}");
```

### 演示 6：WPF 画布显示、草稿 ROI 绘制与交互区域编辑

**XAML（无第三方控件库，悬浮工具栏放入 `OverlayContent` 槽位）：**

```xml
<Grid xmlns:views="clr-namespace:Junevy.Imaging.Wpf.Views;assembly=Junevy.Imaging.Wpf">
    <Grid.ColumnDefinitions>
        <ColumnDefinition Width="*" />
        <ColumnDefinition Width="*" />
    </Grid.ColumnDefinitions>

    <!-- 左：纯画布显示 + 草稿 ROI 绘制 -->
    <views:ImageSceneView x:Name="SceneView"
                          Grid.Column="0"
                          ShowPixelProbe="True"
                          ShowCenterCrosshair="True" />

    <!-- 右：多对象 ROI + 笔刷掩膜交互编辑器 -->
    <views:ImageRegionEditor Grid.Column="1"
                             Session="{Binding EditorSession}"
                             ShowPixelProbe="True">
        <views:ImageRegionEditor.OverlayContent>
            <StackPanel Orientation="Horizontal" VerticalAlignment="Bottom" Margin="8"
                        DataContext="{Binding EditorSession}">
                <Button Content="+矩形" Command="{Binding AddRectangleCommand}" />
                <Button Content="+圆" Command="{Binding AddCircleCommand}" />
                <Button Content="画笔" Command="{Binding UsePaintCommand}" />
                <Button Content="橡皮" Command="{Binding UseEraseCommand}" />
                <Button Content="撤销" Command="{Binding UndoCommand}" />
                <Button Content="复位" Command="{Binding ResetViewCommand}" />
            </StackPanel>
        </views:ImageRegionEditor.OverlayContent>
    </views:ImageRegionEditor>
</Grid>
```

**Code-Behind / ViewModel 核心驱动代码：**

```csharp
using Junevy.Imaging.Annotation;
using Junevy.Imaging.Editing;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Region;
using Junevy.Imaging.ROI;
using Junevy.Imaging.Wpf.Editing;
using Junevy.Imaging.Wpf.Scene;
using Junevy.Imaging.Wpf.Tools;

public ImageEditorSession EditorSession { get; } = new();
private readonly SceneRoiDraftController draftController = new() { FillDraft = true };
private IImageFrame? editorFrame;

// 1. 绑定显示视图与草稿控制器
draftController.Attach(SceneView);
draftController.DraftCommitted += geometry =>
{
    var roi = new Roi(Guid.NewGuid(), "绘制ROI", geometry, RoiPurpose.Adopt);
    SceneView.Scene = SceneView.Scene! with { Rois = (SceneView.Scene.Rois ?? RoiSet.Empty).Upsert(roi) };
};

// 2. 显示带处理域和多对象自动分色区域的场景
SceneView.Scene = new ImageScene
{
    Image = frame,
    Domain = domainRegion,                  // 域外自动压暗
    Regions = [multiRegion],                // 多对象自动邻接分色
    Styles = new OverlayStyles { Region = new OverlayStyle(FillOpacity: 90) }
};
SceneView.FitToWindow();

// 触发画矩形草稿（也可把 draftController.BeginRectangleCommand 直接绑到按钮）
draftController.Begin(RoiShape.Rectangle1, filled: true);

// 3. 初始化右侧交互编辑器（需 Mono8；用 Share 共享独立帧并保存在字段中，窗体关闭时再释放）
editorFrame = ImageFrameSharing.Share(frame);
await EditorSession.SetImageAsync(editorFrame);
EditorSession.SetBrushMask();
EditorSession.CanEdit = true;

// 4. 将编辑器中的几何 ROI 与笔刷掩膜求值为纯托管区域
using var finalRegion = EditorSession.EvaluateManagedRegion(BrushCombineMode.SubtractFromGeometry);

// 5. 直接把当前场景样式导出为烧入图（与屏幕上看到的分色/线宽一致）
var overlayAnnotations = await SceneView.Scene.BuildOverlayAnnotationsAsync();
using var snapshot = ImageAnnotationBurner.Burn(frame, overlayAnnotations);
```

---

## 四、使用注意事项（避坑清单）

1. **参数顺序区分**：
   - `ImageRuns.Rectangle(top, left, bottom, right)` 采用**行先列后**（与 HALCON 一致）；
   - `RectangleGeometry(left, top, right, bottom)` 采用**X(列) 先 Y(行) 后**。
2. **处理域契约**：传给 `PooledImageFrame.Create` 或 `ImageFrameSharing.Share(source, domain)` 的 `IRegion` 必须满足 `ObjectCount == 1`；多对象区域需先经 `ReadUnionRunsAsync()` 合并为单对象。
3. **坐标系与叠加纪律**：底图/视口/像素探针采用**像素边缘坐标**，矢量 ROI/轮廓采用**像素中心坐标（边缘 − 0.5）**。同一图形的矢量 `Rois` 与光栅 `Regions` 存在 `[-0.5, +0.5)` 固有差异，界面上建议分模式展示而不同时叠画。
4. **生命周期管理**：`ImageScene` 不接管 `Image` 与 `Regions` 的释放权，调用方需在场景不再使用（或窗体关闭、先置空 `Scene = null`）后再释放帧与区域；后台异步导出或跨控件共享时统一使用 `ImageFrameSharing.Share(...)` 与 `ManagedRegion.Share()` 独立保活。
