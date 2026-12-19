using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media.Imaging;
using Junevy.Imaging;
using Junevy.Imaging.Annotation;
using Junevy.Imaging.Editing;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Region;
using Junevy.Imaging.Wpf.Rendering;
using Xunit.Abstractions;

using Xunit;

namespace Junevy.Imaging.Wpf.Tests;

/// <summary>
/// <see cref="SceneRasterPresenter"/> 光栅合成逐字节像素快照回归：
/// 在优化实施前于基线实现上生成 SHA-256 哈希，覆盖小图边界与超过并行门槛（>65 万像素）的综合场景，
/// 任何优化阶段都必须保持全部快照逐字节一致。
/// </summary>
public sealed class SceneRasterSnapshotTests
{
    private readonly record struct SnapshotCase(string Name, int ExpectedWidth, int ExpectedHeight, string ExpectedSha256);

    [Fact]
    public void SnapshotMatrix_MatchesBaselineByteForByte() => OnSta(() =>
    {
        var actual = RunMatrix();

        // 阶段 0 基线锁定值（未改动任何产品代码前生成）。
        SnapshotCase[] expected =
        [
            new("Mono8_Reduced_Plain", 208, 156, "4019B22D6082CCFC472196BD33B01B154E957243FCE7DD68DEA097EFCD67484E"),
            new("Mono8_1to1_Plain", 181, 141, "02EEC0E7D33E19A062EEF0CC040B01C16264DFFDAEC70A338D8E31149DB05835"),
            new("Mono8_Zoom4x_Plain", 60, 45, "D46C40DE4836044F8025ADB151B675E87BFFA4BE4310C0FC55AB17B195138753"),
            new("Rgb24_Reduced_Domain", 224, 168, "935AE746FDBCE267AA670E084D58DB30A7277534C29DC149A6929167F85E8DA1"),
            new("Bgr24_1to1_Domain", 240, 180, "11DB5F3EB40731410FE2699DA3FB332A3AEDA2CAC411431D34D01D4B0F3FF8F5"),
            new("Bgr24_Zoom4x_DomainAndRegions", 280, 200, "C82C319CE6C2F07E6489E0B00CE4D566A6410F924AC76639C73D39F924731E17"),
            new("Rgb24_EmptyDomain_DimAll", 256, 192, "27984ABC0D0935639F9B13C14EBB5DF24D492035EB548F2B1E2A4D3914BFE45C"),
            new("Mono8_ViewportEdgeAdjacent_1to1", 100, 100, "34305192B2E425A7BDC4390050333A889278E5F6E985B42BA100397CA0F8D8FB"),
            new("Mono8_ViewportEdgeAdjacent_Reduced", 73, 73, "15DE68183C7C7920245FC0816031839FBFA9235FCDB1EA176ACB7FE3A5765D46"),
            new("Mono8_SparseRegions_Outline_Reduced", 196, 144, "162D4AF71F1FE9F4B60E81E9E12B27839762713352887BC331BDEAA571D515BB"),
            new("Mono8_TouchingRegions_Fill_1to1", 320, 240, "59D69A6F46A8E3846F1940663CB56C1580804EDD6BC312119A06255F67443F1E"),
            new("Mono8_TouchingRegions_Fill_Reduced", 176, 132, "5115300A607312E2A9A268AD6EE460EA432B86049CA735A67E86E3966A810691"),
            new("NoFrame_NegativeOrigin_Outline", 165, 128, "6751F600150BD11CD2D4EF43C1727E95F81E009C011A8A4FD89C485D310E2B2F"),
            new("NoFrame_NegativeOrigin_Fill_Reduced", 79, 61, "F16F94ED37A8022F1507E8D585602491A42573163770791DD4C91E373E0A067C"),
            new("Rgb24_FilledAnnotations_1to1", 320, 240, "226FA0D4949BA079A8558F8CD33A7962E010535CDE2475C40BF733E88D04DAEF"),
            new("Bgr24_FilledAnnotations_Reduced", 174, 126, "3D04457DB74A65EFB8F4756D4B8FE77E47A7F538FE4D8E3CD23D8A1B6C080FC0"),
            new("Mono8_BrushEditor_WithDomain", 238, 170, "DE44126EC463B4653B396AC27C63FC324F875150604F290AB9AFDF9660F04314"),
            new("Mono8_CustomTarget_1to1", 200, 150, "E25B15F78C12AD2116EFD354BDD89ED53D10C7C19E8EDBC1A0D77E90367D981B"),
            new("Large_Mono8_Reduced_Domain_240Objs_Filled", 1024, 640, "72610AE1A051F5A760BD5FC60862B85513C020BC13D9695CEA70A55CAEE79EA7"),
            new("Large_Bgr24_Reduced_Stripes_Domain", 1025, 641, "50B0FFECD3ABBBE0C01D0FD81FA2D699156F5AFA60527B33FB09CB5AB2D9EC59"),
            new("Large_Mono8_1to1_Stripes_240Objs_Filled", 1024, 640, "E3145829DE4F1EED3B4E99FF56E9B7D0D3782733061853613C28018AA0FDD4D6"),
            new("Large_Bgr24_Zoom2_5x_Domain_Regions", 1025, 640, "06EFFA26B4159EA85107B09374AC150FABA9FBC6441AE9E249B36D650DD97F1B"),
            new("Large_Mono8_BrushEditor_Parallel", 1024, 640, "58974CCBA6722AC06F3CCF9A0567EE406AD388AC88D22E836540B07B62B602B3"),
        ];

        Assert.Equal(expected.Length, actual.Count);
        for (var i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], actual[i]);
    });

    private static List<SnapshotCase> RunMatrix()
    {
        var results = new List<SnapshotCase>();
        using var presenter = new SceneRasterPresenter();

        // 1. 小尺寸精确边界矩阵（含行尾填充、非整数视野、负坐标、视口紧贴区域边缘等）。
        using var mono = CreatePatternFrame(320, 240, ImagePixelFormat.Mono8, extraStride: 13);
        using var rgb = CreatePatternFrame(320, 240, ImagePixelFormat.Rgb24, extraStride: 7);
        using var bgr = CreatePatternFrame(320, 240, ImagePixelFormat.Bgr24, extraStride: 11);
        var boundsSmall = new Rect(0, 0, 320, 240);

        var domainWithHole = IndexedImageRuns.Create(
            RegionRunsAlgebra.Difference(
                ImageRuns.Rectangle(20, 24, 215, 295),
                ImageRuns.Rectangle(80, 90, 150, 210)));
        var sparseRegions = BuildMultiObjectLayers(20, 320, 240);
        var touchingRegions = new SceneOverlayLoader.RegionLayer[]
        {
            new(IndexedImageRuns.Create(ImageRuns.Rectangle(40, 30, 140, 120)), OverlayPalette.RegionObjects[0]),
            new(IndexedImageRuns.Create(ImageRuns.Rectangle(40, 121, 140, 210)), OverlayPalette.RegionObjects[1]),
            new(IndexedImageRuns.Create(ImageRuns.Rectangle(90, 80, 190, 180)), OverlayPalette.RegionObjects[2]),
        };
        var edgeTouchingRegion = new SceneOverlayLoader.RegionLayer[]
        {
            // 紧贴可见窗口左/上外侧（0..19 列与 0..19 行），视野从 (20, 20) 开始，验证拉写法不把视口外轮廓拉进屏幕。
            new(IndexedImageRuns.Create(ImageRuns.Rectangle(0, 0, 19, 239)), OverlayPalette.RegionObjects[0]),
            new(IndexedImageRuns.Create(ImageRuns.Rectangle(0, 0, 319, 19)), OverlayPalette.RegionObjects[1]),
            new(IndexedImageRuns.Create(ImageRuns.Rectangle(20, 20, 21, 21)), OverlayPalette.RegionObjects[2]),
            new(IndexedImageRuns.Create(ImageRuns.Rectangle(119, 119, 125, 125)), OverlayPalette.RegionObjects[3]),
        };
        var filledLayers = new SceneRasterPresenter.FilledLayer[]
        {
            new(IndexedImageRuns.Create(ImageRuns.Rectangle(30, 40, 160, 180)), new AnnotationColor(255, 80, 40), 128),
            new(IndexedImageRuns.Create(ImageRuns.Rectangle(100, 100, 200, 260)), new AnnotationColor(40, 200, 255), 255),
        };

        void Capture(string name, IImageFrame? frame, Rect content, Rect visible, double scale,
            SceneOverlayLoader.Overlays overlays, bool fillRegions = false, EditorRaster? editor = null)
        {
            var rendered = presenter.Render(frame, content, visible, scale, overlays, fillRegions, editor);
            Assert.True(rendered, $"场景 {name} 应当渲染出位图");
            var (w, h, hash) = HashBitmap(presenter.CurrentBitmap!);
            results.Add(new SnapshotCase(name, w, h, hash));
        }

        // 底图与色彩格式
        Capture("Mono8_Reduced_Plain", mono, boundsSmall, boundsSmall, 0.65, SceneOverlayLoader.Overlays.Empty);
        Capture("Mono8_1to1_Plain", mono, boundsSmall, new Rect(15.3, 10.7, 180.5, 140.2), 1.0, SceneOverlayLoader.Overlays.Empty);
        Capture("Mono8_Zoom4x_Plain", mono, boundsSmall, new Rect(40, 30, 60, 45), 4.0, SceneOverlayLoader.Overlays.Empty);
        Capture("Rgb24_Reduced_Domain", rgb, boundsSmall, boundsSmall, 0.7, new([domainWithHole], [], []));
        Capture("Bgr24_1to1_Domain", bgr, boundsSmall, new Rect(10, 12, 240, 180), 1.0, new([domainWithHole], [], []));
        Capture("Bgr24_Zoom4x_DomainAndRegions", bgr, boundsSmall, new Rect(60, 50, 70, 50), 4.0, new([domainWithHole], touchingRegions, []));

        // 空处理域整幅压暗
        Capture("Rgb24_EmptyDomain_DimAll", rgb, boundsSmall, boundsSmall, 0.8, new([IndexedImageRuns.Empty], [], []));

        // 视口边缘贴边（验证拉写法不从视口外拉入假轮廓）
        Capture("Mono8_ViewportEdgeAdjacent_1to1", mono, boundsSmall, new Rect(20, 20, 100, 100), 1.0, new([], edgeTouchingRegion, []));
        Capture("Mono8_ViewportEdgeAdjacent_Reduced", mono, boundsSmall, new Rect(20, 20, 100, 100), 0.73, new([], edgeTouchingRegion, []));

        // 稀疏/相邻区域与填充模式
        Capture("Mono8_SparseRegions_Outline_Reduced", mono, boundsSmall, new Rect(12.4, 8.2, 260, 190), 0.75, new([domainWithHole], sparseRegions, []));
        Capture("Mono8_TouchingRegions_Fill_1to1", mono, boundsSmall, boundsSmall, 1.0, new([], touchingRegions, []), fillRegions: true);
        Capture("Mono8_TouchingRegions_Fill_Reduced", mono, boundsSmall, boundsSmall, 0.55, new([], touchingRegions, []), fillRegions: true);

        // 无底图独立区域浏览（含负坐标非零原点）
        var negRuns = IndexedImageRuns.Create(
            RegionRunsAlgebra.Union(
                ImageRuns.Rectangle(-40, -50, 30, 20),
                ImageRuns.Rectangle(10, 15, 60, 80)));
        var negBounds = new Rect(-50, -40, 131, 101);
        Capture("NoFrame_NegativeOrigin_Outline", null, negBounds, new Rect(-45, -35, 110, 85), 1.5,
            new([], [new(negRuns, OverlayPalette.RegionObjects[0])], []));
        Capture("NoFrame_NegativeOrigin_Fill_Reduced", null, negBounds, negBounds, 0.6,
            new([], [new(negRuns, OverlayPalette.RegionObjects[1])], []), fillRegions: true);

        // 填充类叠加（半透明 + 不透明多层叠加）
        Capture("Rgb24_FilledAnnotations_1to1", rgb, boundsSmall, boundsSmall, 1.0, new([domainWithHole], touchingRegions, filledLayers));
        Capture("Bgr24_FilledAnnotations_Reduced", bgr, boundsSmall, new Rect(5, 5, 290, 210), 0.6, new([domainWithHole], sparseRegions, filledLayers));

        // 笔刷编辑（MaskBrushEditor + EffectiveBits）与自定义 IMaskEditTarget
        using var brushEditor = new MaskBrushEditor(320, 240);
        brushEditor.BeginStroke(30, 30, 15, BrushMode.Paint);
        brushEditor.ContinueStroke(280, 200);
        brushEditor.EndStroke();
        var effectiveBits = BuildEffectiveBits(320, 240);
        Capture("Mono8_BrushEditor_WithDomain", mono, boundsSmall, new Rect(10, 15, 280, 200), 0.85,
            new([domainWithHole], [], []), editor: new EditorRaster(brushEditor, effectiveBits));
        Capture("Mono8_CustomTarget_1to1", mono, boundsSmall, new Rect(0, 0, 200, 150), 1.0,
            new([domainWithHole], [], []), editor: new EditorRaster(new CustomMaskTarget(320, 240), effectiveBits));

        // 2. 超过并行行带阈值（> 65 万输出像素，1024×640 = 655,360 像素）的综合场景：
        // 确保阶段 2 并行路径与基线单线程逐字节完全一致。
        using var largeMono = CreatePatternFrame(1600, 1000, ImagePixelFormat.Mono8, extraStride: 16);
        using var largeBgr = CreatePatternFrame(1600, 1000, ImagePixelFormat.Bgr24, extraStride: 12);
        var largeBounds = new Rect(0, 0, 1600, 1000);
        var largeDomain = IndexedImageRuns.Create(
            RegionRunsAlgebra.Difference(
                ImageRuns.Rectangle(60, 80, 930, 1510),
                ImageRuns.Rectangle(320, 500, 620, 1020)));
        var largeMultiObjects = BuildMultiObjectLayers(240, 1600, 1000);
        var largeStripes = IndexedImageRuns.Create(BuildStripedRuns(1600, 1000, step: 16, widthPerRun: 7));
        var largeFilled = new SceneRasterPresenter.FilledLayer[]
        {
            new(IndexedImageRuns.Create(ImageRuns.Rectangle(120, 140, 840, 1280)), new AnnotationColor(255, 160, 20), 128),
        };
        using var largeBrush = new MaskBrushEditor(1600, 1000);
        largeBrush.BeginStroke(150, 120, 31, BrushMode.Paint);
        largeBrush.ContinueStroke(1400, 880);
        largeBrush.EndStroke();
        var largeEffective = BuildEffectiveBits(1600, 1000);

        // 1024×640 缩小综合（域 + 240 对象 + 半透明填充）
        Capture("Large_Mono8_Reduced_Domain_240Objs_Filled", largeMono, largeBounds, largeBounds, 0.64,
            new([largeDomain], largeMultiObjects, largeFilled));
        // 1024×640 缩小密集细条纹（压测行带光晕与 FillCoverageRow）
        Capture("Large_Bgr24_Reduced_Stripes_Domain", largeBgr, largeBounds, new Rect(100.3, 60.7, 1400, 875), 1024.0 / 1400.0,
            new([largeDomain], [new(largeStripes, OverlayPalette.RegionObjects[0])], []));
        // 1024×640 1:1 密集细条纹 + 240 对象 + 填充
        Capture("Large_Mono8_1to1_Stripes_240Objs_Filled", largeMono, largeBounds, new Rect(180, 120, 1024, 640), 1.0,
            new([largeDomain], [new(largeStripes, OverlayPalette.RegionObjects[3]), .. largeMultiObjects.Take(40)], largeFilled));
        // 1024×640 放大 2.5× 轮廓（屏幕分辨率栅格化 + 行带并行）
        Capture("Large_Bgr24_Zoom2_5x_Domain_Regions", largeBgr, largeBounds, new Rect(300, 200, 409.6, 256), 2.5,
            new([largeDomain], largeMultiObjects, []));
        // 1024×640 二值笔刷 + 处理域（验证 MaskBrushEditor 并行路径）
        Capture("Large_Mono8_BrushEditor_Parallel", largeMono, largeBounds, new Rect(120, 90, 1024, 640), 1.0,
            new([largeDomain], [], []), editor: new EditorRaster(largeBrush, largeEffective));

        return results;
    }

    private static (int Width, int Height, string Sha256) HashBitmap(WriteableBitmap bitmap)
    {
        var width = bitmap.PixelWidth;
        var height = bitmap.PixelHeight;
        var stride = width * 4;
        var bytes = new byte[stride * height];
        bitmap.CopyPixels(bytes, stride, 0);
        return (width, height, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    private static PooledImageFrame CreatePatternFrame(int width, int height, ImagePixelFormat format, int extraStride)
    {
        var bpp = format == ImagePixelFormat.Mono8 ? 1 : 3;
        var stride = width * bpp + extraStride;
        var length = stride * height;
        var owner = OwnedImageMemory.Allocate(length);
        var span = owner.Memory.Span;
        span.Fill(0xCD); // 行尾填充哨兵字节，误读会直接影响哈希。
        for (var y = 0; y < height; y++)
        {
            var rowOffset = y * stride;
            for (var x = 0; x < width; x++)
            {
                if (bpp == 1)
                {
                    span[rowOffset + x] = (byte)((x * 5 + y * 11 + (x ^ y)) & 255);
                }
                else
                {
                    var idx = rowOffset + x * 3;
                    span[idx] = (byte)((x * 3 + y * 7) & 255);
                    span[idx + 1] = (byte)((x * 13 + y * 5 + 40) & 255);
                    span[idx + 2] = (byte)((x * 7 + y * 17 + 90) & 255);
                }
            }
        }

        return PooledImageFrame.Create(owner, width, height, stride, format, length);
    }

    private static SceneOverlayLoader.RegionLayer[] BuildMultiObjectLayers(int count, int width, int height)
    {
        var palette = OverlayPalette.RegionObjects;
        var cols = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(count * (double)width / height)));
        var rows = Math.Max(1, (count + cols - 1) / cols);
        var cellW = Math.Max(6, width / cols);
        var cellH = Math.Max(6, height / rows);
        var layers = new SceneOverlayLoader.RegionLayer[count];
        for (var i = 0; i < count; i++)
        {
            var r = i / cols;
            var c = i % cols;
            var x0 = Math.Min(width - 4, c * cellW + 2);
            var y0 = Math.Min(height - 4, r * cellH + 2);
            var x1 = Math.Min(width - 2, x0 + Math.Max(3, cellW - 4));
            var y1 = Math.Min(height - 2, y0 + Math.Max(3, cellH - 4));
            layers[i] = new SceneOverlayLoader.RegionLayer(
                IndexedImageRuns.Create(ImageRuns.Rectangle(y0, x0, y1, x1)),
                palette[i % palette.Count]);
        }

        return layers;
    }

    private static ImageRuns BuildStripedRuns(int width, int height, int step, int widthPerRun)
    {
        var runsPerRow = width / step;
        var total = runsPerRow * height;
        var rows = new int[total];
        var starts = new int[total];
        var ends = new int[total];
        var idx = 0;
        for (var r = 0; r < height; r++)
        {
            for (var k = 0; k < runsPerRow; k++)
            {
                var c = k * step;
                rows[idx] = r;
                starts[idx] = c;
                ends[idx] = Math.Min(width - 1, c + widthPerRun - 1);
                idx++;
            }
        }

        return new ImageRuns(rows, starts, ends);
    }

    private static ReadOnlyMemory<byte> BuildEffectiveBits(int width, int height)
    {
        var packedStride = BinaryMaskBitmap.Stride(width);
        var bits = new byte[packedStride * height];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                if (((x / 9) + (y / 7)) % 2 == 0)
                    bits[y * packedStride + (x >> 3)] |= (byte)(1 << (x & 7));
        return bits;
    }

    private sealed class CustomMaskTarget(int width, int height) : IMaskEditTarget
    {
        public int Width => width;
        public int Height => height;
        public EditHistory History { get; } = new();
        public bool IsStrokeActive => false;
        public event EventHandler<MaskChangedEventArgs>? MaskChanged { add { } remove { } }
        public void BeginStroke(double x, double y, int size, BrushMode mode) { }
        public void ContinueStroke(double x, double y) { }
        public bool EndStroke() => false;
        public void CancelStroke() { }
        public bool Clear() => false;
        public IEditorMaskSnapshot CreateEditSnapshot() => throw new NotSupportedException();
        public uint GetDisplayColor(int x, int y) => ((x / 11 + y / 13) % 4) switch
        {
            0 => 0u,
            1 => 0x80FF4040u,
            2 => 0x6040FF40u,
            _ => 0xC04080FFu,
        };
        public void Dispose() { }
    }

    private static void OnSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}

