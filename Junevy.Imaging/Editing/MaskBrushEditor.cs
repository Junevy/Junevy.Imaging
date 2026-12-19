using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using Junevy.Imaging.Mask;
using Junevy.Imaging.Region;

namespace Junevy.Imaging.Editing;

/// <summary>
/// 单一所有者的二值掩膜笔刷编辑器。像素逐字节存 0/255，行间无填充。
/// 历史按 <see cref="TileSize"/> 像素的块保存修改前后的位图：一次手势里每个块只在首次被改动前
/// 捕获一次，撤销/重做只回放变化块；预算由 <see cref="EditHistory"/> 决定，只淘汰更早的操作。
/// </summary>
public sealed class MaskBrushEditor : IMaskEditTarget
{
    public const int TileSize = 32;

    /// <summary>已涂像素的显示色（ARGB）。显示层的二值快速路径与 <see cref="GetDisplayColor"/> 共用这一个值。</summary>
    public const uint PaintedColorArgb = 0x73FF6E6E;

    private const byte Painted = 255;

    private readonly ImageRuns? domain;
    private readonly bool ownsHistory;
    private readonly int tileColumns;
    private IMemoryOwner<byte>? pixelOwner;
    private Memory<byte> pixels;
    // 非 null 即手势进行中：块编号 → 该块在本次手势开始时的位图。
    private Dictionary<int, byte[]>? originals;
    private byte strokeValue;
    private double radius;
    private ImagePoint previous;
    private bool disposed;

    // 初始空掩膜不创建行缓存。写入和历史回放都只标记实际触及的行，增量统计总段数以单次精准分配输出。
    private List<(int Left, int Right)>?[]? rowRuns;
    private ImageRuns? cachedRuns = ImageRuns.Empty;
    private bool[]? dirtyRows;
    private int firstDirty = int.MaxValue, lastDirty = -1;
    private int totalRuns;

    private void InvalidateRows(int begin, int end)
    {
        cachedRuns = null;
        dirtyRows ??= new bool[Height];
        dirtyRows.AsSpan(begin, end - begin + 1).Fill(true);
        firstDirty = Math.Min(firstDirty, begin);
        lastDirty = Math.Max(lastDirty, end);
    }

    /// <summary>按需刷新变化行并生成不可变游程，重复求值直接返回上一次快照。</summary>
    public ImageRuns GetRuns(CancellationToken token = default)
    {
        Check();
        token.ThrowIfCancellationRequested();
        if (cachedRuns != null) return cachedRuns;
        rowRuns ??= new List<(int, int)>?[Height];
        if (firstDirty <= lastDirty)
        {
            var dirtyFlags = dirtyRows!;
            for (int y = firstDirty; y <= lastDirty; y++)
            {
                token.ThrowIfCancellationRequested();
                if (!dirtyFlags[y]) continue;
                var row = pixels.Span.Slice(y * Width, Width);
                var spans = rowRuns[y];
                int previousCount = spans?.Count ?? 0;
                spans?.Clear();
                int x = 0;
                while (x < Width)
                {
                    int offset = row[x..].IndexOfAnyExcept((byte)0);
                    if (offset < 0) break;
                    int start = x + offset;
                    int length = row[start..].IndexOf((byte)0);
                    x = length < 0 ? Width : start + length;
                    spans ??= rowRuns[y] = new(1);
                    spans.Add((start, x - 1));
                }
                totalRuns += (spans?.Count ?? 0) - previousCount;
                // 逐行清除脏标记：若中途被取消，下次求值跳过已刷新的行。
                dirtyFlags[y] = false;
            }
            firstDirty = int.MaxValue;
            lastDirty = -1;
        }

        if (totalRuns == 0)
            return cachedRuns = ImageRuns.Empty;

        // 已知精确游程总数，单次未初始化分配直接填充，免去 RunsBuilder 扩容与二次拷贝。
        var outRows = GC.AllocateUninitializedArray<int>(totalRuns);
        var outStarts = GC.AllocateUninitializedArray<int>(totalRuns);
        var outEnds = GC.AllocateUninitializedArray<int>(totalRuns);
        int cursor = 0;
        for (int y = 0; y < Height; y++)
        {
            if ((y & 255) == 0) token.ThrowIfCancellationRequested();
            if (rowRuns[y] is not { Count: > 0 } spans) continue;
            for (int i = 0; i < spans.Count; i++)
            {
                var (left, right) = spans[i];
                outRows[cursor] = y;
                outStarts[cursor] = left;
                outEnds[cursor] = right;
                cursor++;
            }
        }
        return cachedRuns = ImageRuns.FromOwnedArrays(outRows, outStarts, outEnds);
    }

    /// <param name="history">编辑会话共享的历史；为 null 时编辑器自带一份默认预算的历史，并在释放时清空。
    /// 历史预算只由 <see cref="EditHistory"/> 决定。</param>
    /// <param name="domain">可落笔的像素范围，null 表示全图。</param>
    public MaskBrushEditor(int width, int height, IImageMask? initialMask = null, EditHistory? history = null,
        ImageRuns? domain = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        this.domain = domain is null ? null : RegionRunsAlgebra.Normalize(domain);
        Width = width;
        Height = height;
        tileColumns = (width + TileSize - 1) / TileSize;
        ownsHistory = history is null;
        History = history ?? new EditHistory();
        pixelOwner = OwnedImageMemory.Allocate(checked(width * height));
        pixels = pixelOwner.Memory;
        try
        {
            if (initialMask is null) pixels.Span.Clear();
            else
            {
                CopyBinary(initialMask, pixels.Span, width, height);
                // 旧示教掩膜可能来自更大的域，恢复时就清掉域外值，避免撤销或保存带回。
                if (this.domain is { } allowed) ClipInitialMask(allowed);
                InvalidateRows(0, height - 1);
            }
        }
        catch
        {
            pixelOwner.Dispose();
            pixelOwner = null;
            throw;
        }
    }

    public int Width { get; }
    public int Height { get; }
    public EditHistory History { get; }
    public ReadOnlyMemory<byte> Memory { get { Check(); return pixels; } }
    public bool IsStrokeActive => originals is not null;
    public event EventHandler<MaskChangedEventArgs>? MaskChanged;

    public void BeginStroke(double imageX, double imageY, int brushSize, BrushMode mode)
    {
        CheckIdle();
        ValidatePoint(imageX, imageY);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(brushSize);
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        originals = [];
        strokeValue = mode == BrushMode.Paint ? Painted : (byte)0;
        radius = brushSize / 2.0;
        previous = new(imageX, imageY);
        Sweep(previous, previous);
    }

    public void ContinueStroke(double imageX, double imageY)
    {
        Check();
        ValidatePoint(imageX, imageY);
        if (originals is null) throw new InvalidOperationException("请先开始笔划。");
        var next = new ImagePoint(imageX, imageY);
        Sweep(previous, next);
        previous = next;
    }

    /// <summary>结束手势并把实际变化的块记入历史；没有像素变化时不记录，返回 false。</summary>
    public bool EndStroke()
    {
        Check();
        if (originals is not { } captured) return false;
        originals = null;
        var tiles = new List<MaskTileDelta>(captured.Count);
        var changedPixels = 0;
        foreach (var (key, before) in captured)
        {
            var bounds = TileBounds(key);
            var after = ReadTile(bounds);
            var changed = CountDifferentBits(before, after);
            if (changed == 0) continue;
            changedPixels += changed;
            tiles.Add(new(bounds, before, after));
        }
        if (tiles.Count == 0) return false;
        // 像素在手势过程中已经显示；提交历史不是第二次重绘，不再通知。
        History.RecordApplied(new BrushAction(this, new MaskStrokeDelta(tiles.ToArray(), changedPixels)));
        return true;
    }

    /// <summary>放弃手势：把被触及的块恢复成手势开始时的样子，不留历史。</summary>
    public void CancelStroke()
    {
        Check();
        if (originals is not { } captured) return;
        originals = null;
        var dirty = default(ImageDirtyRectangle);
        foreach (var (key, before) in captured)
        {
            var bounds = TileBounds(key);
            WriteTile(bounds, before);
            dirty = dirty.Union(bounds);
        }
        Notify(dirty);
    }

    /// <summary>清空掩膜，作为一步可撤销操作；本来就为空时返回 false。</summary>
    public bool Clear()
    {
        CheckIdle();
        originals = [];
        var dirty = default(ImageDirtyRectangle);
        for (var y = 0; y < Height; y++)
            FillRow(y, 0, Width - 1, 0, ref dirty);
        var changed = EndStroke();
        Notify(dirty);
        return changed;
    }

    public IEditorMaskSnapshot CreateEditSnapshot()
    {
        CheckIdle();
        var owner = OwnedImageMemory.Allocate(pixels.Length);
        try
        {
            pixels.Span.CopyTo(owner.Memory.Span);
            return new BinaryMaskSnapshot(PooledImageMask.Create(owner, Width, Height, Width, pixels.Length));
        }
        catch
        {
            owner.Dispose();
            throw;
        }
    }

    public uint GetDisplayColor(int x, int y) => pixels.Span[y * Width + x] == 0 ? 0u : PaintedColorArgb;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        rowRuns = null;
        dirtyRows = null;
        cachedRuns = null;
        firstDirty = int.MaxValue;
        lastDirty = -1;
        totalRuns = 0;
        pixels = default;
        pixelOwner?.Dispose();
        pixelOwner = null;
        originals = null;
        if (ownsHistory) History.Clear();
        MaskChanged = null;
    }

    // 把初始掩膜逐行复制进来（源可带行尾填充），并把任意非零值规整为 255。
    private static void CopyBinary(IImageMask source, Span<byte> destination, int width, int height)
    {
        if (source.Width != width || source.Height != height || source.Stride < width)
            throw new ArgumentException("初始掩膜尺寸无效。", nameof(source));
        using var lease = source.AcquireLease();
        var sourcePixels = lease.Memory.Span;
        for (var row = 0; row < height; row++)
            sourcePixels.Slice(row * source.Stride, width).CopyTo(destination.Slice(row * width, width));
        for (var i = 0; i < destination.Length; i++)
            if (destination[i] != 0) destination[i] = Painted;
    }

    private void ClipInitialMask(ImageRuns allowed)
    {
        int cursor = 0;
        var span = pixels.Span;
        for (int i = 0; i < allowed.Count; i++)
        {
            int row = allowed.Rows[i];
            if ((uint)row >= Height) continue;
            int start = Math.Max(0, allowed.ColumnStarts[i]), end = Math.Min(Width - 1, allowed.ColumnEnds[i]);
            if (start > end) continue;
            span[cursor..(row * Width + start)].Clear();
            cursor = row * Width + end + 1;
        }
        span[cursor..].Clear();
    }

    /// <summary>把 a→b 这一段笔画扫过的像素写成当前笔画值，并通知实际变化的最小矩形。</summary>
    private void Sweep(ImagePoint a, ImagePoint b)
    {
        var capsule = new Capsule(a, b, radius);
        var firstRow = (int)Math.Clamp(Math.Ceiling(Math.Min(a.Y, b.Y) - radius), 0, Height);
        var lastRow = (int)Math.Clamp(Math.Floor(Math.Max(a.Y, b.Y) + radius), -1, Height - 1);
        var dirty = default(ImageDirtyRectangle);
        for (var y = firstRow; y <= lastRow; y++)
        {
            var (left, right) = capsule.RowExtent(y);
            // 不相交的行得到 left=+∞、right=-∞，钳制后 begin > end，FillRow 不做任何事。
            var begin = (int)Math.Clamp(Math.Ceiling(left - 1e-9), 0, Width);
            var end = (int)Math.Clamp(Math.Floor(right + 1e-9), -1, Width - 1);
            if (begin > end) continue;
            if (domain is null) FillRow(y, begin, end, strokeValue, ref dirty);
            else
            {
                // 先裁剪每个胶囊截面，再捕获撤销块，跨越孔洞的长笔画也不会写到域外。
                var rows = domain.Rows;
                int lo = 0, hi = rows.Length;
                while (lo < hi)
                {
                    int mid = lo + (hi - lo) / 2;
                    if (rows[mid] < y || rows[mid] == y && domain.ColumnEnds[mid] < begin) lo = mid + 1;
                    else hi = mid;
                }
                for (int i = lo; i < rows.Length && rows[i] == y && domain.ColumnStarts[i] <= end; i++)
                    FillRow(y, Math.Max(begin, domain.ColumnStarts[i]), Math.Min(end, domain.ColumnEnds[i]), strokeValue, ref dirty);
            }
        }
        Notify(dirty);
    }

    /// <summary>
    /// 把第 y 行 [begin, end] 写成 value。只处理首尾两个不等于 value 的像素之间的一段：
    /// 这一段跨到的块先捕获原貌再整段填充，块的查找按行按块进行，不按像素。
    /// </summary>
    private void FillRow(int y, int begin, int end, byte value, ref ImageDirtyRectangle dirty)
    {
        if (begin > end) return;
        var row = pixels.Span.Slice(y * Width + begin, end - begin + 1);
        var first = row.IndexOfAnyExcept(value);
        if (first < 0) return;
        var last = row.LastIndexOfAnyExcept(value);
        CaptureTiles(y, begin + first, begin + last);
        InvalidateRows(y, y);
        row[first..(last + 1)].Fill(value);
        dirty = dirty.Union(new(begin + first, y, last - first + 1, 1));
    }

    // 捕获必须先于写入；已在本次手势中捕获过的块保持首次捕获的原貌。
    private void CaptureTiles(int y, int firstX, int lastX)
    {
        var rowKey = y / TileSize * tileColumns;
        for (var column = firstX / TileSize; column <= lastX / TileSize; column++)
        {
            ref var original = ref CollectionsMarshal.GetValueRefOrAddDefault(originals!, rowKey + column, out var captured);
            if (!captured) original = ReadTile(TileBounds(rowKey + column));
        }
    }

    private ImageDirtyRectangle TileBounds(int key)
    {
        var x = key % tileColumns * TileSize;
        var y = key / tileColumns * TileSize;
        return new(x, y, Math.Min(TileSize, Width - x), Math.Min(TileSize, Height - y));
    }

    // 块位图：第 (y * 块宽 + x) 位对应块内像素 (x, y)，低位在前。
    private byte[] ReadTile(ImageDirtyRectangle bounds)
    {
        var bits = new byte[(bounds.Width * bounds.Height + 7) / 8];
        var source = pixels.Span;
        var bit = 0;
        for (var y = 0; y < bounds.Height; y++)
            foreach (var pixel in source.Slice((bounds.Y + y) * Width + bounds.X, bounds.Width))
            {
                if (pixel != 0) bits[bit >> 3] |= (byte)(1 << (bit & 7));
                bit++;
            }
        return bits;
    }

    private void WriteTile(ImageDirtyRectangle bounds, byte[] bits)
    {
        InvalidateRows(bounds.Y, bounds.Y + bounds.Height - 1);
        var destination = pixels.Span;
        var bit = 0;
        for (var y = 0; y < bounds.Height; y++)
            foreach (ref var pixel in destination.Slice((bounds.Y + y) * Width + bounds.X, bounds.Width))
            {
                pixel = (bits[bit >> 3] & (1 << (bit & 7))) != 0 ? Painted : (byte)0;
                bit++;
            }
    }

    private static int CountDifferentBits(byte[] before, byte[] after)
    {
        var count = 0;
        for (var i = 0; i < before.Length; i++)
            count += BitOperations.PopCount((uint)(before[i] ^ after[i]));
        return count;
    }

    private void Notify(ImageDirtyRectangle dirty)
    {
        if (!dirty.IsEmpty) MaskChanged?.Invoke(this, new(dirty));
    }

    private static void ValidatePoint(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || Math.Abs(x) > 1e9 || Math.Abs(y) > 1e9)
            throw new ArgumentOutOfRangeException(nameof(x));
    }

    private void Check() => ObjectDisposedException.ThrowIf(disposed, this);

    private void CheckIdle()
    {
        Check();
        if (IsStrokeActive) throw new InvalidOperationException("请先结束当前笔划。");
    }

    /// <summary>一次笔画的掩膜块增量，撤销/重做只回放变化块。</summary>
    private sealed class BrushAction(MaskBrushEditor editor, MaskStrokeDelta delta) : IEditAction
    {
        public long ByteCount => delta.ByteCount;
        public long ChangedPixels => delta.ChangedPixels;
        public void Undo() => Apply(after: false);
        public void Redo() => Apply(after: true);

        private void Apply(bool after)
        {
            editor.CheckIdle();
            var dirty = default(ImageDirtyRectangle);
            foreach (var tile in delta.Tiles)
            {
                editor.WriteTile(tile.Bounds, after ? tile.After : tile.Before);
                dirty = dirty.Union(tile.Bounds);
            }
            editor.Notify(dirty);
        }
    }

    /// <summary>
    /// 笔画的一段：以 a、b 为圆心的两个圆盘，加上连接它们的两条偏移边，围成一个凸的胶囊形。
    /// 凸形与一行的交集是一个区间，所以每行只需求出左右端点。
    /// </summary>
    private readonly struct Capsule
    {
        private readonly ImagePoint a, b;
        private readonly double radius, dx, dy, offsetX, offsetY;

        public Capsule(ImagePoint a, ImagePoint b, double radius)
        {
            this.a = a;
            this.b = b;
            this.radius = radius;
            dx = b.X - a.X;
            dy = b.Y - a.Y;
            var length = Math.Sqrt(dx * dx + dy * dy);
            // 垂直于线段、长度为半径的偏移量；零长线段退化成一个圆盘。
            offsetX = length == 0 ? 0 : -dy / length * radius;
            offsetY = length == 0 ? 0 : dx / length * radius;
        }

        /// <summary>第 y 行落在胶囊内的 X 区间；不相交时 Left 为 +∞、Right 为 -∞。</summary>
        public (double Left, double Right) RowExtent(int y)
        {
            double left = double.PositiveInfinity, right = double.NegativeInfinity;
            Disk(a, y, ref left, ref right);
            Disk(b, y, ref left, ref right);
            Edge(offsetX, offsetY, y, ref left, ref right);
            Edge(-offsetX, -offsetY, y, ref left, ref right);
            return (left, right);
        }

        private void Disk(ImagePoint center, int y, ref double left, ref double right)
        {
            var distance = y - center.Y;
            if (Math.Abs(distance) > radius) return;
            var extent = Math.Sqrt(Math.Max(0, radius * radius - distance * distance));
            left = Math.Min(left, center.X - extent);
            right = Math.Max(right, center.X + extent);
        }

        // 偏移边从 a+offset 到 b+offset；水平边不与行相交成一点，由两端圆盘覆盖。
        private void Edge(double ox, double oy, int y, ref double left, ref double right)
        {
            if (Math.Abs(dy) < 1e-12) return;
            var t = (y - a.Y - oy) / dy;
            if (t < 0 || t > 1) return;
            var x = a.X + ox + t * dx;
            left = Math.Min(left, x);
            right = Math.Max(right, x);
        }
    }
}
