using Junevy.Imaging.Region;

namespace Junevy.Imaging.RegionAlgorithms;

public static partial class RegionAlgorithms
{
    /// <summary>
    /// 灰度闭区间阈值直接出行程：Mono8 像素落在 [<paramref name="minGray"/>, <paramref name="maxGray"/>] 内的属于区域。
    /// 只扫描处理域 <paramref name="domain"/> 覆盖的像素（<c>null</c> 为整图；必须已规范化），域落在图外的部分裁掉。
    /// 输出按图像坐标给出并已规范化。
    /// <para>
    /// 一遍扫描、不建中间掩膜、不做域求交，除输出行程外只用池化缓冲；耗时与域内像素数加命中段数成正比，域外像素不读。
    /// 扫描写法见 <see cref="RegionRunsAlgebra.ScanRange"/>。
    /// </para>
    /// <para>
    /// <paramref name="maxDegreeOfParallelism"/> &gt; 1 且域内像素够多时按行分带并行（每带一个行程构造器，最后按带依次拼接），
    /// 与 HALCON <c>threshold</c> 的按数据并行对应；线程数由调用方按后端配置给出，这里不读全局设置。
    /// </para>
    /// </summary>
    /// <param name="pixels">Mono8 像素，行跨度 <paramref name="stride"/>（允许行尾填充）；最后一行只需 <paramref name="width"/> 字节。</param>
    public static unsafe ImageRuns FromGrayRange(
        ReadOnlySpan<byte> pixels,
        int width,
        int height,
        int stride,
        ImageRuns? domain,
        byte minGray,
        byte maxGray,
        int maxDegreeOfParallelism = 1)
    {
        RegionRunsAlgebra.ValidateMaskLayout(pixels.Length, width, height, stride);
        if (minGray > maxGray || width == 0 || height == 0)
            return ImageRuns.Empty;

        var work = domain is null ? (long)width * height : RegionRunsAlgebra.Area(domain);
        var bands = (int)Math.Clamp(Math.Min(maxDegreeOfParallelism, work / ParallelBandPixels), 1, height);
        if (bands == 1)
        {
            var builder = new RunsBuilder(height);
            ScanBand(ref builder, pixels, width, height, stride, domain, 0, domain?.Count ?? height, minGray, maxGray);
            return builder.Build();
        }

        // 按行分带：无域时按行号均分；有域时按域行程下标均分，再挪到行的边界上（同一行的段只归一个带，带间不需要合并）。
        var cuts = new int[bands + 1];
        var total = domain?.Count ?? height;
        for (var i = 1; i < bands; i++)
        {
            var cut = (int)((long)total * i / bands);
            if (domain is not null)
                while (cut < total && cut > 0 && domain.Rows[cut] == domain.Rows[cut - 1]) cut++;
            cuts[i] = Math.Max(cut, cuts[i - 1]);
        }

        cuts[bands] = total;
        var builders = new RunsBuilder[bands];
        fixed (byte* basePointer = pixels)
        {
            var address = (nint)basePointer;
            var length = pixels.Length;
            Parallel.For(0, bands, new ParallelOptions { MaxDegreeOfParallelism = bands }, band =>
            {
                var local = new RunsBuilder(Math.Max(16, (cuts[band + 1] - cuts[band]) * 2));
                var span = new ReadOnlySpan<byte>((void*)address, length);
                ScanBand(ref local, span, width, height, stride, domain, cuts[band], cuts[band + 1], minGray, maxGray);
                builders[band] = local;
            });
        }

        var count = 0;
        foreach (var b in builders) count += b.Count;
        if (count == 0)
        {
            for (var i = 0; i < bands; i++) builders[i].Release();
            return ImageRuns.Empty;
        }

        var rows = GC.AllocateUninitializedArray<int>(count);
        var starts = GC.AllocateUninitializedArray<int>(count);
        var ends = GC.AllocateUninitializedArray<int>(count);
        var offset = 0;
        for (var i = 0; i < bands; i++)
        {
            var n = builders[i].Count;
            builders[i].CopyTo(rows.AsSpan(offset, n), starts.AsSpan(offset, n), ends.AsSpan(offset, n));
            builders[i].Release();
            offset += n;
        }

        return ImageRuns.FromOwnedArrays(rows, starts, ends);
    }

    /// <summary>每个并行带至少这么多像素，带太小时线程调度开销超过扫描本身。</summary>
    private const long ParallelBandPixels = 256 * 1024;

    /// <summary>
    /// 扫描一带：无域时 [<paramref name="from"/>, <paramref name="to"/>) 是行号，有域时是域行程下标。
    /// 域已规范化（同行各段不相邻、按行与起点有序），各段的命中段也就有序且不相邻，输出无需再规范化。
    /// </summary>
    private static void ScanBand(
        ref RunsBuilder builder, ReadOnlySpan<byte> pixels, int width, int height, int stride,
        ImageRuns? domain, int from, int to, byte minGray, byte maxGray)
    {
        if (domain is null)
        {
            for (var y = from; y < to; y++)
                RegionRunsAlgebra.ScanRange(ref builder, pixels.Slice(y * stride, width), y, 0, minGray, maxGray);
            return;
        }

        var rows = domain.Rows;
        var starts = domain.ColumnStarts;
        var ends = domain.ColumnEnds;
        for (var i = from; i < to; i++)
        {
            var y = rows[i];
            if ((uint)y >= (uint)height)
                continue;
            var x0 = Math.Max(starts[i], 0);
            var x1 = Math.Min(ends[i], width - 1);
            if (x0 > x1)
                continue;
            RegionRunsAlgebra.ScanRange(ref builder, pixels.Slice(y * stride + x0, x1 - x0 + 1), y, x0, minGray, maxGray);
        }
    }
}
