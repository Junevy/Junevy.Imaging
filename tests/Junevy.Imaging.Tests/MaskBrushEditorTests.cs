using Junevy.Imaging.Editing;

namespace Junevy.Imaging.Tests;

public sealed class MaskBrushEditorTests
{
    [Fact]
    public void CachedRuns_MatchFullScanAcrossEditsAndHistory()
    {
        using var editor = new MaskBrushEditor(137, 81);
        void Verify()
        {
            var full = EditorRegionEvaluator.EvaluateRuns(editor.Width, editor.Height,
                binaryBrushPixels: editor.Memory.Span, brushMode: BrushCombineMode.BrushOnly);
            var actual = editor.GetRuns();
            Assert.Same(actual, editor.GetRuns());
            Assert.True(full.Rows.SequenceEqual(actual.Rows));
            Assert.True(full.ColumnStarts.SequenceEqual(actual.ColumnStarts));
            Assert.True(full.ColumnEnds.SequenceEqual(actual.ColumnEnds));
        }
        Verify();
        editor.BeginStroke(2, 4, 12, BrushMode.Paint);
        editor.ContinueStroke(100, 72);
        editor.EndStroke();
        Verify();
        editor.BeginStroke(50, 38, 18, BrushMode.Erase);
        Verify();
        editor.CancelStroke();
        Verify();
        editor.Clear();
        Verify();
        editor.History.Undo();
        Verify();
        editor.History.Redo();
        Verify();
        Assert.Same(Region.ImageRuns.Empty, editor.GetRuns());
        Assert.Throws<OperationCanceledException>(() =>
        {
            editor.History.Undo();
            editor.GetRuns(new CancellationToken(true));
        });
        Verify();
    }

    [Fact]
    public void FastStroke_IsContinuousClippedAndReportsSmallestDirtyRectangle()
    {
        using var editor = new MaskBrushEditor(12, 7);
        ImageDirtyRectangle? dirty = null;
        editor.MaskChanged += (_, args) => dirty = args.DirtyRectangle;

        editor.BeginStroke(-4, 3, brushSize: 1, BrushMode.Paint);
        editor.ContinueStroke(20, 3);
        Assert.True(editor.EndStroke());

        for (var x = 0; x < 12; x++)
            Assert.Equal(255, editor.Memory.Span[(3 * 12) + x]);
        Assert.Equal(new ImageDirtyRectangle(0, 3, 12, 1), dirty);
    }

    [Fact]
    public void ActiveStroke_PublishesDirtyRegionBeforeMouseRelease()
    {
        using var editor = new MaskBrushEditor(10, 3);
        var changes = 0;
        editor.MaskChanged += (_, _) => changes++;

        editor.BeginStroke(1, 1, 1, BrushMode.Paint);
        editor.ContinueStroke(8, 1);

        Assert.True(changes >= 2);
        Assert.Equal(255, editor.Memory.Span[(1 * 10) + 5]);
        Assert.True(editor.IsStrokeActive);
    }

    [Fact]
    public void DiagonalPaintThenErase_InterpolatesWithoutHoles()
    {
        using var editor = new MaskBrushEditor(10, 10);
        editor.BeginStroke(1, 1, 3, BrushMode.Paint);
        editor.ContinueStroke(8, 8);
        editor.EndStroke();

        for (var value = 1; value <= 8; value++)
            Assert.Equal(255, editor.Memory.Span[(value * 10) + value]);

        editor.BeginStroke(1, 1, 2, BrushMode.Erase);
        editor.ContinueStroke(8, 8);
        editor.EndStroke();
        for (var value = 1; value <= 8; value++)
            Assert.Equal(0, editor.Memory.Span[(value * 10) + value]);
    }

    [Fact]
    public void RepeatedVisits_RecordOriginalPixelOnceSoUndoIsExact()
    {
        using var editor = new MaskBrushEditor(5, 3);
        editor.BeginStroke(1, 1, 1, BrushMode.Paint);
        editor.ContinueStroke(3, 1);
        editor.ContinueStroke(1, 1);
        editor.EndStroke();

        Assert.True(editor.History.Undo());
        Assert.All(editor.Memory.ToArray(), value => Assert.Equal(0, value));
        Assert.True(editor.History.Redo());
        Assert.Equal([0, 255, 255, 255, 0], editor.Memory.Span.Slice(5, 5).ToArray());
    }

    [Fact]
    public void NewStrokeInvalidatesRedoAndClearIsOneUndoableOperation()
    {
        using var editor = new MaskBrushEditor(6, 2);
        PaintClick(editor, 0, 0);
        PaintClick(editor, 5, 1);
        Assert.True(editor.History.Undo());
        PaintClick(editor, 2, 0);
        Assert.False(editor.History.CanRedo);

        Assert.True(editor.Clear());
        Assert.All(editor.Memory.ToArray(), value => Assert.Equal(0, value));
        Assert.True(editor.History.Undo());
        Assert.Equal(255, editor.Memory.Span[0]);
        Assert.Equal(255, editor.Memory.Span[2]);
        Assert.Equal(0, editor.Memory.Span[11]);
    }

    [Fact]
    public void EditHistory_RejectsNonPositiveBudgetsAndNullActions()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new EditHistory(maxOperations: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new EditHistory(maxBytes: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new EditHistory(maxPixels: -1));
        var history = new EditHistory();
        Assert.Throws<ArgumentNullException>(() => history.Execute(null!));
    }

    [Fact]
    public void BoundedHistory_EvictsOldestByStrokeAndPixelBudget()
    {
        using var editor = new MaskBrushEditor(8, 1, history: new EditHistory(maxOperations: 2, maxPixels: 2));
        PaintClick(editor, 0, 0);
        PaintClick(editor, 1, 0);
        PaintClick(editor, 2, 0);

        Assert.True(editor.History.Undo());
        Assert.True(editor.History.Undo());
        Assert.False(editor.History.Undo());
        Assert.Equal(255, editor.Memory.Span[0]);
        Assert.Equal(0, editor.Memory.Span[1]);
        Assert.Equal(0, editor.Memory.Span[2]);
    }

    [Fact]
    public void DiagonalStroke_PaintsBothCorners()
    {
        using var editor = new MaskBrushEditor(10, 10);

        editor.BeginStroke(0, 0, 1, BrushMode.Paint);
        editor.ContinueStroke(9.99, 9.99);
        editor.EndStroke();

        Assert.Equal(255, editor.Memory.Span[0]);
        Assert.Equal(255, editor.Memory.Span[99]);
    }

    [Theory]
    [InlineData(10.2, 12.7, 80.4, 55.1, 9)]
    [InlineData(70, 5, 3, 60, 14)]
    [InlineData(-20, 33.5, 140, 33.5, 5)]
    [InlineData(50, -10, 50, 90, 31)]
    [InlineData(40.5, 40.5, 40.5, 40.5, 21)]
    public void Stroke_PaintsExactlyThePixelsWithinBrushRadiusOfTheSegment(
        double ax, double ay, double bx, double by, int brushSize)
    {
        const int width = 100, height = 70;
        using var editor = new MaskBrushEditor(width, height);
        editor.BeginStroke(ax, ay, brushSize, BrushMode.Paint);
        editor.ContinueStroke(bx, by);
        editor.EndStroke();

        var radius = brushSize / 2.0;
        var pixels = editor.Memory.Span;
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var distance = DistanceToSegment(x, y, ax, ay, bx, by);
                // 恰在边界上的像素取决于浮点舍入，不作断言。
                if (Math.Abs(distance - radius) < 1e-6) continue;
                Assert.True((distance < radius) == (pixels[y * width + x] == 255), $"({x},{y}) distance {distance}");
            }
    }

    [Fact]
    public void MultiTileStroke_UndoAndRedoRestoreExactPixels()
    {
        using var editor = new MaskBrushEditor(100, 70);
        Stroke(editor, 5, 5, 95, 65, 7, BrushMode.Paint);
        var before = editor.Memory.ToArray();

        Stroke(editor, 90, 3, 8, 60, 13, BrushMode.Paint);
        Stroke(editor, 0, 35, 99, 35, 9, BrushMode.Erase);
        var after = editor.Memory.ToArray();
        Assert.NotEqual(before, after);

        Assert.True(editor.History.Undo());
        Assert.True(editor.History.Undo());
        Assert.Equal(before, editor.Memory.ToArray());
        Assert.True(editor.History.Redo());
        Assert.True(editor.History.Redo());
        Assert.Equal(after, editor.Memory.ToArray());
    }

    [Fact]
    public void CancelStroke_RestoresPixelsLeavesNoHistoryAndReportsTouchedTiles()
    {
        using var editor = new MaskBrushEditor(100, 70);
        Stroke(editor, 5, 5, 95, 65, 7, BrushMode.Paint);
        var before = editor.Memory.ToArray();
        editor.History.Clear();
        ImageDirtyRectangle? dirty = null;

        editor.BeginStroke(40, 10, 5, BrushMode.Paint);
        editor.ContinueStroke(70, 40);
        editor.MaskChanged += (_, args) => dirty = args.DirtyRectangle;
        editor.CancelStroke();

        Assert.False(editor.IsStrokeActive);
        Assert.False(editor.History.CanUndo);
        Assert.Equal(before, editor.Memory.ToArray());
        // 撤回按 32 像素块回放：脏区是被触及块的并集。
        Assert.Equal(new ImageDirtyRectangle(32, 0, 64, 64), dirty);
    }

    [Fact]
    public void StrokeThatChangesNothing_IsNotRecorded()
    {
        using var editor = new MaskBrushEditor(40, 40);
        var changes = 0;
        editor.MaskChanged += (_, _) => changes++;

        editor.BeginStroke(10, 10, 5, BrushMode.Erase);
        editor.ContinueStroke(30, 30);

        Assert.False(editor.EndStroke());
        Assert.False(editor.History.CanUndo);
        Assert.Equal(0, changes);
    }

    [Fact]
    public void Clear_AcrossTilesIsExactOneStepAndReportsSmallestDirtyRectangle()
    {
        using var editor = new MaskBrushEditor(100, 70);
        PaintClick(editor, 3, 3);
        PaintClick(editor, 97, 68);
        var painted = editor.Memory.ToArray();
        ImageDirtyRectangle? dirty = null;
        editor.MaskChanged += (_, args) => dirty = args.DirtyRectangle;

        Assert.True(editor.Clear());

        Assert.False(editor.IsStrokeActive);
        Assert.All(editor.Memory.ToArray(), value => Assert.Equal(0, value));
        Assert.Equal(new ImageDirtyRectangle(3, 3, 95, 66), dirty);
        Assert.True(editor.History.Undo());
        Assert.Equal(painted, editor.Memory.ToArray());

        Assert.True(editor.Clear());
        dirty = null;
        Assert.False(editor.Clear());
        Assert.Null(dirty);
    }

    [Fact]
    public void UndoAndRedo_ReportTheTilesTheyRewrite()
    {
        using var editor = new MaskBrushEditor(100, 70);
        PaintClick(editor, 40, 40);
        var reported = new List<ImageDirtyRectangle>();
        editor.MaskChanged += (_, args) => reported.Add(args.DirtyRectangle);

        editor.History.Undo();
        editor.History.Redo();

        Assert.Equal([new(32, 32, 32, 32), new(32, 32, 32, 32)], reported);
    }

    [Fact]
    public void InitialMask_IsCopiedRowByRowAndNormalizedToBinary()
    {
        // 行尾带 2 字节填充，非零值各不相同。
        byte[] source = [0, 7, 99, 99, 255, 0, 99, 99, 1, 1, 99, 99];
        var owner = Junevy.Imaging.OwnedImageMemory.Allocate(source.Length);
        source.CopyTo(owner.Memory.Span);
        using var mask = Junevy.Imaging.Mask.PooledImageMask.Create(owner, 2, 3, 4, source.Length);

        using var editor = new MaskBrushEditor(2, 3, mask);

        Assert.Equal([0, 255, 255, 0, 255, 255], editor.Memory.ToArray());
        Assert.Equal(0u, editor.GetDisplayColor(0, 0));
        Assert.NotEqual(0u, editor.GetDisplayColor(1, 0));
    }

    [Fact]
    public void Snapshot_IsAnIndependentCopyOfTheCurrentMask()
    {
        using var editor = new MaskBrushEditor(40, 40);
        PaintClick(editor, 5, 5);
        using var snapshot = Assert.IsType<BinaryMaskSnapshot>(editor.CreateEditSnapshot());
        var expected = editor.Memory.ToArray();

        Assert.True(editor.Clear());

        using var lease = snapshot.Mask.AcquireLease();
        Assert.Equal(expected, lease.Memory.ToArray());
        Assert.Equal((40, 40, 40), (snapshot.Width, snapshot.Height, snapshot.Mask.Stride));
    }

    private static double DistanceToSegment(double x, double y, double ax, double ay, double bx, double by)
    {
        double dx = bx - ax, dy = by - ay;
        var lengthSquared = dx * dx + dy * dy;
        var t = lengthSquared == 0 ? 0 : Math.Clamp(((x - ax) * dx + (y - ay) * dy) / lengthSquared, 0, 1);
        return Math.Sqrt(Math.Pow(x - (ax + t * dx), 2) + Math.Pow(y - (ay + t * dy), 2));
    }

    private static void Stroke(MaskBrushEditor editor, double ax, double ay, double bx, double by, int size, BrushMode mode)
    {
        editor.BeginStroke(ax, ay, size, mode);
        editor.ContinueStroke(bx, by);
        editor.EndStroke();
    }

    private static void PaintClick(MaskBrushEditor editor, double x, double y)
    {
        editor.BeginStroke(x, y, 1, BrushMode.Paint);
        editor.EndStroke();
    }
}
