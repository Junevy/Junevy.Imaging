using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Junevy.Imaging.Region;

namespace Junevy.Imaging.RegionAlgorithms;

public static partial class RegionAlgorithms
{
    /// <summary>
    /// 按相邻行区间重叠关系分割单个区域的连通分量（4 邻域或 8 邻域），追加到 <paramref name="output"/>。
    /// <para>
    /// 算法：双指针扫线 + 小根并查集（保证 <c>parents[i] &lt;= i</c> 且根恒为该分量首段下标，严格维持首段行优先输出顺序）
    /// + 一遍原地展平计数 + 精确尺寸散写。工作数组全部从 <see cref="ArrayPool{T}"/> 租借，无 Dictionary / List&lt;List&lt;int&gt;&gt;，
    /// 输出直接用 <see cref="ImageRuns.FromOwnedArrays"/> 零拷贝包装（避免公开构造函数的二次数组拷贝）。
    /// </para>
    /// </summary>
    public static void SplitConnected(
        ImageRuns runs,
        bool eightConnected,
        List<ImageRuns> output,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();

        // 保留空对象（HALCON 语义）；单段行程必为单个连通分量，零分配直接返回。
        if (runs.Count < 2)
        {
            output.Add(runs);
            return;
        }

        runs = RegionRunsAlgebra.Normalize(runs);
        int n = runs.Count;
        if (n < 2)
        {
            output.Add(runs);
            return;
        }

        int margin = eightConnected ? 1 : 0;
        var rows = runs.Rows;
        var starts = runs.ColumnStarts;
        var ends = runs.ColumnEnds;

        var parentsArr = ArrayPool<int>.Shared.Rent(n);
        int[]? countsArr = null;
        int[]? writePosArr = null;
        int[][]? outRowsArr = null;
        int[][]? outStartsArr = null;
        int[][]? outEndsArr = null;
        int groupCount = 0;

        try
        {
            ref int parents = ref MemoryMarshal.GetArrayDataReference(parentsArr);
            ref int rowRef = ref MemoryMarshal.GetReference(rows);
            ref int startRef = ref MemoryMarshal.GetReference(starts);
            ref int endRef = ref MemoryMarshal.GetReference(ends);

            int previous = 0, rowStart = 0;
            for (int i = 0; i < n; i++)
            {
                if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                Unsafe.Add(ref parents, i) = i;
                int curRow = Unsafe.Add(ref rowRef, i);
                if (curRow != Unsafe.Add(ref rowRef, rowStart))
                {
                    previous = (long)Unsafe.Add(ref rowRef, rowStart) + 1 == curRow ? rowStart : i;
                    rowStart = i;
                }

                long left = (long)Unsafe.Add(ref startRef, i) - margin;
                long right = (long)Unsafe.Add(ref endRef, i) + margin;
                while (previous < rowStart && Unsafe.Add(ref endRef, previous) < left) previous++;

                int rootI = i;
                for (int j = previous; j < rowStart && Unsafe.Add(ref startRef, j) <= right; j++)
                {
                    int rootJ = FindMinRoot(ref parents, j);
                    if (rootJ != rootI)
                    {
                        if (rootJ < rootI)
                        {
                            Unsafe.Add(ref parents, rootI) = rootJ;
                            rootI = rootJ;
                        }
                        else
                        {
                            Unsafe.Add(ref parents, rootJ) = rootI;
                        }
                    }
                }
            }

            // 第一遍正向扫描：利用 parents[i] <= i 不变量 O(1) 原地展平并按首段出现顺序分配组号与统计段数。
            countsArr = ArrayPool<int>.Shared.Rent(n);
            ref int counts = ref MemoryMarshal.GetArrayDataReference(countsArr);
            for (int i = 0; i < n; i++)
            {
                if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                int p = Unsafe.Add(ref parents, i);
                if (p == i)
                {
                    int g = groupCount++;
                    Unsafe.Add(ref parents, i) = g;
                    Unsafe.Add(ref counts, g) = 1;
                }
                else
                {
                    int g = Unsafe.Add(ref parents, p);
                    Unsafe.Add(ref parents, i) = g;
                    Unsafe.Add(ref counts, g)++;
                }
            }

            if (groupCount == 1)
            {
                output.Add(runs);
                return;
            }

            // 第二遍：按精确段数一次性分配输出数组并顺序散写（无需再按组件排序或规范化）。
            writePosArr = ArrayPool<int>.Shared.Rent(groupCount);
            writePosArr.AsSpan(0, groupCount).Clear();
            outRowsArr = ArrayPool<int[]>.Shared.Rent(groupCount);
            outStartsArr = ArrayPool<int[]>.Shared.Rent(groupCount);
            outEndsArr = ArrayPool<int[]>.Shared.Rent(groupCount);

            for (int g = 0; g < groupCount; g++)
            {
                int len = Unsafe.Add(ref counts, g);
                outRowsArr[g] = GC.AllocateUninitializedArray<int>(len);
                outStartsArr[g] = GC.AllocateUninitializedArray<int>(len);
                outEndsArr[g] = GC.AllocateUninitializedArray<int>(len);
            }

            ref int writePos = ref MemoryMarshal.GetArrayDataReference(writePosArr);
            for (int i = 0; i < n; i++)
            {
                if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                int g = Unsafe.Add(ref parents, i);
                int pos = Unsafe.Add(ref writePos, g)++;
                outRowsArr[g][pos] = Unsafe.Add(ref rowRef, i);
                outStartsArr[g][pos] = Unsafe.Add(ref startRef, i);
                outEndsArr[g][pos] = Unsafe.Add(ref endRef, i);
            }

            output.EnsureCapacity(output.Count + groupCount);
            for (int g = 0; g < groupCount; g++)
                output.Add(ImageRuns.FromOwnedArrays(outRowsArr[g], outStartsArr[g], outEndsArr[g]));
        }
        finally
        {
            ArrayPool<int>.Shared.Return(parentsArr);
            if (countsArr is not null) ArrayPool<int>.Shared.Return(countsArr);
            if (writePosArr is not null) ArrayPool<int>.Shared.Return(writePosArr);
            // 清空引用数组再归还，避免池中长期持有输出数组的引用导致无法回收。
            if (outRowsArr is not null) ArrayPool<int[]>.Shared.Return(outRowsArr, clearArray: true);
            if (outStartsArr is not null) ArrayPool<int[]>.Shared.Return(outStartsArr, clearArray: true);
            if (outEndsArr is not null) ArrayPool<int[]>.Shared.Return(outEndsArr, clearArray: true);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FindMinRoot(ref int parents, int index)
    {
        int p = Unsafe.Add(ref parents, index);
        while (p != index)
        {
            int gp = Unsafe.Add(ref parents, p);
            Unsafe.Add(ref parents, index) = gp;
            index = p;
            p = gp;
        }
        return index;
    }
}
