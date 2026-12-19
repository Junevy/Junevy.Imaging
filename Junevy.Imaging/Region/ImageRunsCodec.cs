using System.Text;

namespace Junevy.Imaging.Region;

/// <summary>图像域的二进制行程，每段为三个小端 Int32（行、首列、末列）。空流代表显式空域。</summary>
public static class ImageRunsCodec
{
    public static void Write(Stream stream, ImageRuns runs, CancellationToken token)
    {
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        for (int i = 0; i < runs.Count; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            writer.Write(runs.Rows[i]);
            writer.Write(runs.ColumnStarts[i]);
            writer.Write(runs.ColumnEnds[i]);
        }
    }

    public static ImageRuns Read(Stream stream, long length, int width, int height, CancellationToken token)
    {
        if (width <= 0 || height <= 0 || length < 0 || length % 12 != 0 ||
            length / 12 > ((width + 1L) / 2) * height || length / 12 > Array.MaxLength)
            throw new InvalidDataException("示教处理域的长度无效。");
        int count = (int)(length / 12);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var rows = new int[count];
        var starts = new int[count];
        var ends = new int[count];
        for (int i = 0; i < count; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            int row = reader.ReadInt32(), start = reader.ReadInt32(), end = reader.ReadInt32();
            if ((uint)row >= height || start < 0 || end < start || end >= width ||
                i > 0 && (row < rows[i - 1] || row == rows[i - 1] && start <= ends[i - 1] + 1L))
                throw new InvalidDataException("示教处理域的行程越界或未规范化。");
            rows[i] = row;
            starts[i] = start;
            ends[i] = end;
        }
        if (stream.ReadByte() != -1) throw new InvalidDataException("示教处理域含有多余数据。");
        return ImageRuns.FromOwnedArrays(rows, starts, ends);
    }
}
