namespace Junevy.Imaging.Region;

public static partial class RegionRunsAlgebra
{
    /// <summary>平移行程（行加 <paramref name="rowOffset"/>、列加 <paramref name="columnOffset"/>），规范性不变。</summary>
    public static ImageRuns Translate(ImageRuns runs, int rowOffset, int columnOffset)
    {
        ArgumentNullException.ThrowIfNull(runs);
        if (runs.Count == 0 || (rowOffset == 0 && columnOffset == 0))
        {
            return runs;
        }

        var count = runs.Count;
        var rows = new int[count];
        var starts = new int[count];
        var ends = new int[count];
        var r = runs.Rows; var c1 = runs.ColumnStarts; var c2 = runs.ColumnEnds;
        for (var i = 0; i < count; i++)
        {
            rows[i] = checked(r[i] + rowOffset);
            starts[i] = checked(c1[i] + columnOffset);
            ends[i] = checked(c2[i] + columnOffset);
        }

        return ImageRuns.FromOwnedArrays(rows, starts, ends);
    }

    /// <summary>裁剪到图像矩形 [0, <paramref name="width"/>) × [0, <paramref name="height"/>)，结果规范化。</summary>
    public static ImageRuns ClipToImage(ImageRuns runs, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentOutOfRangeException.ThrowIfNegative(width);
        ArgumentOutOfRangeException.ThrowIfNegative(height);
        if (runs.Count == 0 || width == 0 || height == 0)
        {
            return ImageRuns.Empty;
        }

        var bounds = ComputeBounds(runs);
        if (bounds.Left >= 0 && bounds.Top >= 0 && bounds.Right < width && bounds.Bottom < height)
        {
            return Normalize(runs);
        }

        var normalized = Normalize(runs);
        var builder = new RunsBuilder(normalized.Count);
        var r = normalized.Rows; var c1 = normalized.ColumnStarts; var c2 = normalized.ColumnEnds;
        for (var i = 0; i < normalized.Count; i++)
        {
            if (r[i] < 0 || r[i] >= height)
            {
                continue;
            }

            var start = Math.Max(c1[i], 0);
            var end = Math.Min(c2[i], width - 1);
            if (start <= end)
            {
                builder.Add(r[i], start, end);
            }
        }

        return builder.Build();
    }
}
