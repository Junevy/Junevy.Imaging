using Junevy.Imaging.Region;

namespace Junevy.Imaging.ROI;

/// <summary>返回按行排序、合并并裁剪到图像内的游程。实现必须可重入。</summary>
public interface IRoiRasterizer
{
    ImageRuns Rasterize(int width, int height, CancellationToken token = default);
}

/// <summary>由宿主提供闭合外轮廓和精确游程算法。编辑行为在视图与会话各自的 GeometryTools 注册。</summary>
public abstract record CustomRoiGeometry : RoiGeometry, IRoiRasterizer
{
    public sealed override RoiShape Shape => RoiShape.Custom;
    public abstract IReadOnlyList<(double X, double Y)> Outline { get; }
    public abstract ImageRuns Rasterize(int width, int height, CancellationToken token = default);
}

/// <summary>不可变闭合轮廓，顶点使用像素中心坐标，首尾自动连接。派生类型可重写求值和拖动重建。</summary>
public record PolygonGeometry : RoiGeometry, IRoiRasterizer
{
    public PolygonGeometry(IEnumerable<(double X, double Y)> vertices) => Vertices = CopyVertices(vertices);

    private static IReadOnlyList<(double X, double Y)> CopyVertices(IEnumerable<(double X, double Y)> vertices)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        var points = vertices.ToArray();
        if (points.Length < 3) throw new ArgumentException("至少需要三个顶点。", nameof(vertices));
        foreach (var (x, y) in points) { Finite(x, nameof(vertices)); Finite(y, nameof(vertices)); }
        return Array.AsReadOnly(points);
    }

    public sealed override RoiShape Shape => RoiShape.Polygon;
    public IReadOnlyList<(double X, double Y)> Vertices { get; private init; }

    // 使用记录克隆保留派生形状的运行时类型。参数化形状可自行约束顶点。
    public virtual PolygonGeometry WithVertices(IEnumerable<(double X, double Y)> vertices)
        => this with { Vertices = CopyVertices(vertices) };

    /// <summary>一次手势相对原始顶点的只读投影。-1 表示整体移动，投影不会串联。</summary>
    public sealed class VertexOffset : IReadOnlyList<(double X, double Y)>, IEquatable<VertexOffset>
    {
        internal VertexOffset(IReadOnlyList<(double X, double Y)> source, int index, double dx, double dy)
            => (Source, Index, Dx, Dy) = (source, index, dx, dy);

        public IReadOnlyList<(double X, double Y)> Source { get; }
        public int Index { get; }
        public double Dx { get; }
        public double Dy { get; }
        public int Count => Source.Count;
        public (double X, double Y) this[int index]
        {
            get
            {
                var p = Source[index];
                return Index < 0 || Index == index ? (p.X + Dx, p.Y + Dy) : p;
            }
        }
        // O(1) 值相等判断，避免拖动期间重复停留在同一坐标时触发多余的模型替换与重绘。
        public bool Equals(VertexOffset? other)
            => other is not null && ReferenceEquals(Source, other.Source)
               && Index == other.Index && Dx == other.Dx && Dy == other.Dy;
        public override bool Equals(object? obj) => Equals(obj as VertexOffset);
        public override int GetHashCode()
            => HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Source), Index, Dx, Dy);
        public IEnumerator<(double X, double Y)> GetEnumerator()
        {
            for (int i = 0; i < Count; i++) yield return this[i];
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>拖动预览。参数化派生形状仍经 WithVertices 重建，提交时调用 Materialize。</summary>
    public PolygonGeometry OffsetVertex(int index, double dx, double dy)
    {
        if (index < -1 || index >= Vertices.Count) throw new ArgumentOutOfRangeException(nameof(index));
        Finite(dx, nameof(dx));
        Finite(dy, nameof(dy));
        if (dx == 0 && dy == 0) return this;
        var delta = new VertexOffset(Materialize().Vertices, index, dx, dy);
        // 极端位移可能使有限坐标溢出，沿用完整验证。
        return GetType() == typeof(PolygonGeometry) && Math.Abs(dx) < 1e290 && Math.Abs(dy) < 1e290
            ? this with { Vertices = delta } : WithVertices(delta);
    }

    public PolygonGeometry Materialize() => Vertices is VertexOffset ? WithVertices(Vertices) : this;

    public static PolygonGeometry Regular(double x, double y, double radius, int sides,
        double angleRadians = Math.PI / 2, double? innerRadius = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sides, 3);
        Positive(radius, nameof(radius));
        if (innerRadius is double inner) Positive(inner, nameof(innerRadius));
        // 交替使用内外半径构造凹星形，角度逆时针为正。
        var n = innerRadius.HasValue ? checked(2 * sides) : sides;
        var points = new (double, double)[n];
        for (var i = 0; i < n; i++)
        {
            var a = angleRadians + Math.Tau * i / n;
            var r = (i & 1) == 0 ? radius : innerRadius ?? radius;
            points[i] = (x + r * Math.Cos(a), y - r * Math.Sin(a));
        }
        return new PolygonGeometry(points);
    }

    private readonly record struct Edge(int First, int Last, double X, double Y, double EndX, double EndY);

    public virtual ImageRuns Rasterize(int width, int height, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        token.ThrowIfCancellationRequested();
        const double eps = 1e-9;
        var edges = new List<Edge>(Vertices.Count);
        for (var i = 0; i < Vertices.Count; i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            var a = Vertices[i];
            var b = Vertices[(i + 1) % Vertices.Count];
            if (a.Y > b.Y) (a, b) = (b, a);
            var first = (int)Math.Clamp(Math.Ceiling(a.Y - eps), 0, height);
            var last = (int)Math.Clamp(Math.Floor(b.Y + eps), -1, height - 1);
            if (first <= last) edges.Add(new(first, last, a.X, a.Y, b.X, b.Y));
        }
        if (edges.Count == 0) return ImageRuns.Empty;
        edges.Sort(static (a, b) => a.First.CompareTo(b.First));
        var active = new List<Edge>();
        var crossings = new List<double>();
        var spans = new List<(double Left, double Right)>();
        var builder = new RunsBuilder(64);
        try
        {
            // 活动边表只遍历与当前行相交的边。奇偶填充按上闭下开计数，水平边和下端点单独补齐。
            int next = 0;
            for (var y = edges[0].First; next < edges.Count || active.Count > 0; y++)
            {
                token.ThrowIfCancellationRequested();
                if (active.Count == 0) y = edges[next].First;
                while (next < edges.Count && edges[next].First == y) active.Add(edges[next++]);
                crossings.Clear();
                spans.Clear();
                int retained = 0;
                for (var k = 0; k < active.Count; k++)
                {
                    var e = active[k];
                    if (e.Last > y) active[retained++] = e;
                    // 补齐近水平边的覆盖与奇偶计数独立。端点分居容差界线两侧时仍须计一次交点，
                    // 否则相邻边只有一条进入交点表，凹形右侧的整段区域会丢失。
                    if (e.EndY - e.Y <= eps)
                    {
                        spans.Add((Math.Min(e.X, e.EndX), Math.Max(e.X, e.EndX)));
                        // 入表条件为 ceil(Y - eps) <= y，出表同样采用上闭下开规则。
                        if (y < e.EndY - eps) crossings.Add(e.X);
                    }
                    else if (y >= e.EndY - eps)
                        spans.Add((e.EndX, e.EndX));
                    else
                    {
                        var t = Math.Max(0, (y - e.Y) / (e.EndY - e.Y));
                        crossings.Add((1 - t) * e.X + t * e.EndX);
                    }
                }
                active.RemoveRange(retained, active.Count - retained);
                bool extraSpans = spans.Count != 0;
                crossings.Sort();
                for (var k = 1; k < crossings.Count; k += 2)
                    spans.Add((crossings[k - 1], crossings[k]));
                // 交点对本身已排序，仅水平边或端点补段需要重新排序。
                if (extraSpans) spans.Sort();
                foreach (var span in spans)
                {
                    int left = (int)Math.Clamp(Math.Ceiling(span.Left - eps), 0, width);
                    int right = (int)Math.Clamp(Math.Floor(span.Right + eps), -1, width - 1);
                    if (left <= right) builder.Add(y, left, right);
                }
            }
            return builder.Build();
        }
        catch { builder.Release(); throw; }
    }
}
