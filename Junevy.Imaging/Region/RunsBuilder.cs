using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Junevy.Imaging.Region;

/// <summary>
/// 按行、列升序追加不重叠区间的小工具。调用方负责追加顺序（本文件的归并天然有序），这里只顺手合并与上一段首尾相邻的区间，保证输出规范化。
/// <para>
/// 增长缓冲从 <see cref="ArrayPool{T}"/> 租用，<see cref="Build"/> 时按实际段数精确分配一次输出并归还缓冲：
/// 段数事先未知（阈值、掩膜转行程可达百万段），按倍增直接 new 会留下约 2 倍于输出的 LOH 垃圾（实测 500 万像素噪声图 63 MB 对 14 MB）。
/// 中途抛异常时租用的缓冲不归还，交给 GC 回收即可（池只是少了几个数组，不泄漏）。
/// </para>
/// </summary>
internal struct RunsBuilder
{
    private int[] rows;
    private int[] starts;
    private int[] ends;
    private int count;

    public RunsBuilder(int capacity)
    {
        capacity = Math.Max(capacity, 16);
        rows = ArrayPool<int>.Shared.Rent(capacity);
        starts = ArrayPool<int>.Shared.Rent(capacity);
        ends = ArrayPool<int>.Shared.Rent(capacity);
        count = 0;
    }

    public void Add(int row, int start, int end)
    {
        if (count > 0 && rows[count - 1] == row && ends[count - 1] != int.MaxValue && start <= ends[count - 1] + 1)
        {
            if (end > ends[count - 1]) ends[count - 1] = end;
            return;
        }

        if (count == rows.Length || count == starts.Length || count == ends.Length)
            Grow();

        rows[count] = row;
        starts[count] = start;
        ends[count] = end;
        count++;
    }

    public readonly int Count => count;

    /// <summary>保证还能再追加 <paramref name="extra"/> 段（配合 <see cref="AppendUnchecked"/>，热循环里不逐段检查容量）。</summary>
    public void EnsureCapacity(int extra)
    {
        while (count + extra > rows.Length || count + extra > starts.Length || count + extra > ends.Length)
            Grow();
    }

    /// <summary>
    /// 不检查容量、不与上一段合并的追加：只给已知彼此不相邻、且已 <see cref="EnsureCapacity"/> 的调用方（位图扫描）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AppendUnchecked(int row, int start, int end)
    {
        Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(rows), count) = row;
        Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(starts), count) = start;
        Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(ends), count) = end;
        count++;
    }

    public ImageRuns Build()
    {
        var result = ImageRuns.Empty;
        if (count > 0)
        {
            // 输出马上被整段覆盖，不必清零（百万段时省掉十几 MB 的清零）。
            var outRows = GC.AllocateUninitializedArray<int>(count);
            var outStarts = GC.AllocateUninitializedArray<int>(count);
            var outEnds = GC.AllocateUninitializedArray<int>(count);
            CopyTo(outRows, outStarts, outEnds);
            result = ImageRuns.FromOwnedArrays(outRows, outStarts, outEnds);
        }

        Release();
        return result;
    }

    /// <summary>把已追加的段复制到目标（并行分带时按带依次拼接）。</summary>
    public readonly void CopyTo(Span<int> targetRows, Span<int> targetStarts, Span<int> targetEnds)
    {
        rows.AsSpan(0, count).CopyTo(targetRows);
        starts.AsSpan(0, count).CopyTo(targetStarts);
        ends.AsSpan(0, count).CopyTo(targetEnds);
    }

    /// <summary>归还租用的缓冲；之后本实例不可再用。</summary>
    public void Release()
    {
        ArrayPool<int>.Shared.Return(rows);
        ArrayPool<int>.Shared.Return(starts);
        ArrayPool<int>.Shared.Return(ends);
        rows = starts = ends = [];
        count = 0;
    }

    private void Grow()
    {
        var size = checked(Math.Max(Math.Max(rows.Length, starts.Length), ends.Length) * 2);
        rows = Regrow(rows, size, count);
        starts = Regrow(starts, size, count);
        ends = Regrow(ends, size, count);
    }

    private static int[] Regrow(int[] old, int size, int count)
    {
        var next = ArrayPool<int>.Shared.Rent(size);
        old.AsSpan(0, count).CopyTo(next);
        ArrayPool<int>.Shared.Return(old);
        return next;
    }
}
