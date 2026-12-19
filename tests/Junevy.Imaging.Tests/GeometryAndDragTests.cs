using Junevy.Imaging.Editing;
using Junevy.Imaging.Frame;
using Junevy.Imaging.Geometry;
using Junevy.Imaging.ROI;

namespace Junevy.Imaging.Tests;

public sealed class GeometryAndDragTests
{
    [Fact]
    public void ExactImageMemory_RetiresOnlyAfterOutstandingLeaseEnds()
    {
        var owner = OwnedImageMemory.Allocate(17);
        owner.Memory.Span.Fill(123);
        var memory = owner.Memory;
        var frame = PooledImageFrame.Create(owner, 17, 1, 17, ImagePixelFormat.Mono8, 17);
        var lease = frame.AcquireLease();
        frame.Dispose();
        Assert.Equal(123, lease.Memory.Span[16]);
        lease.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { var span = memory.Span; });
        frame.Dispose();
    }

    [Fact]
    public void RoiHandles_ResizeRotatedRectangleAlongItsOwnAxes_MoveEveryShapeAndKeepMinimumSize()
    {
        var rotated = Assert.IsType<RotatedRectangleGeometry>(RoiDragGeometry.Apply(
            new RotatedRectangleGeometry(50, 50, Math.PI / 2, 20, 10), RoiDragHandle.Right, 50, 30, 50, 20));
        Assert.Equal(50, rotated.CenterX, 8);
        Assert.Equal(45, rotated.CenterY, 8);
        Assert.Equal(25, rotated.HalfWidth, 8);
        Assert.Equal(10, rotated.HalfHeight, 8);
        Assert.Equal(Math.PI / 2, rotated.AngleRadians, 8);

        Assert.Equal(new RotatedRectangleGeometry(53, 54, 0.3, 20, 10), RoiDragGeometry.Apply(
            new RotatedRectangleGeometry(50, 50, 0.3, 20, 10), RoiDragHandle.Move, 0, 0, 3, 4));
        Assert.Equal(new CircleGeometry(13, 14, 4), RoiDragGeometry.Apply(
            new CircleGeometry(10, 10, 4), RoiDragHandle.Move, 0, 0, 3, 4));
        Assert.Equal(new RectangleGeometry(13, 24, 93, 64), RoiDragGeometry.Apply(
            new RectangleGeometry(10, 20, 90, 60), RoiDragHandle.Move, 0, 0, 3, 4));

        Assert.Equal(new RectangleGeometry(89, 20, 90, 60), RoiDragGeometry.Apply(
            new RectangleGeometry(10, 20, 90, 60), RoiDragHandle.Left, 10, 40, 200, 40));
    }

    [Fact]
    public void RoiHandles_ResizeAndRotateInPointerDirection()
    {
        var r = Assert.IsType<RectangleGeometry>(RoiDragGeometry.Apply(new RectangleGeometry(10, 20, 90, 60),
            RoiDragHandle.TopLeft, 10, 20, 5, 12));
        Assert.Equal(new RectangleGeometry(5, 12, 90, 60), r);
        var rotated = Assert.IsType<RotatedRectangleGeometry>(RoiDragGeometry.Apply(
            new RotatedRectangleGeometry(50, 50, 0, 20, 10), RoiDragHandle.Rotate, 70, 50, 50, 30));
        Assert.Equal(Math.PI / 2, rotated.AngleRadians, 8);
        Assert.Equal(50, rotated.CenterX);
        Assert.Equal(50, rotated.CenterY);
        var circle = Assert.IsType<CircleGeometry>(RoiDragGeometry.Apply(new CircleGeometry(10, 10, 4),
            RoiDragHandle.Radius, 14, 10, 10, 20));
        Assert.Equal(10, circle.Radius);
    }

    [Fact]
    public void GeometryTypes_ValidateFinitePositiveConstraints()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Point2D(double.NaN, 1.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Point2D(1.0, double.PositiveInfinity));
        Assert.Throws<ArgumentException>(() => new Segment2D(10.0, 20.0, 10.0, 20.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Circle2D.Full(10.0, 20.0, 0.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Circle2D(10.0, 20.0, 5.0, 0.0, 0.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Circle2D(10.0, 20.0, 5.0, 0.0, (2.0 * Math.PI) + 0.01));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RotatedRectangle2D(0.0, 0.0, 0.0, 0.0, 5.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RotatedRectangle2D(0.0, 0.0, 0.0, 5.0, -1.0));
    }

    [Fact]
    public void Circle2D_CanonicalizesFullCircleAndCrossZeroArc()
    {
        var fullA = new Circle2D(100.0, 200.0, 50.0, 1.23, 2.0 * Math.PI);
        var fullB = Circle2D.Full(100.0, 200.0, 50.0);
        Assert.True(fullA.IsFullCircle);
        Assert.Equal(fullB, fullA);
        Assert.Equal(0.0, fullA.StartAngle);

        var arc = new Circle2D(100.0, 200.0, 50.0, -0.5, 1.5);
        Assert.False(arc.IsFullCircle);
        Assert.Equal((2.0 * Math.PI) - 0.5, arc.StartAngle, 12);
        Assert.Equal(1.5, arc.SweepAngle, 12);

        var wrappedArc = Circle2D.FromStartEndAngles(100.0, 200.0, 50.0, 5.5, 0.5);
        Assert.Equal(5.5, wrappedArc.StartAngle, 12);
        Assert.Equal((2.0 * Math.PI) - 5.5 + 0.5, wrappedArc.SweepAngle, 12);
    }

    [Theory]
    [InlineData(10.0, 5.0, 3.0)]
    [InlineData(30.0, 10.5, 6.3)]
    [InlineData(200.0, 70.0, 42.0)]
    public void DirectionArrow_HeadScalesWithCaliperLength(double caliperLength, double headLength, double headHalfWidth)
    {
        var segment = new Segment2D(100.0, 300.0, 600.0, 300.0);
        var preview = CaliperPreviewGeometry.BuildSegmentCalipers(segment, 4, caliperLength, 10.0);

        var head = preview.DirectionArrow.Contours[1].Points;
        Assert.Equal(3, head.Count);
        var tip = head[1];
        Assert.Equal(300.0 + (0.5 * caliperLength), tip.Y, 9);
        Assert.Equal(headLength, tip.Y - head[0].Y, 9);
        Assert.Equal(2.0 * headHalfWidth, Math.Abs(head[0].X - head[2].X), 9);
    }

    [Fact]
    public void BuildSegmentCalipers_ReturnsEmptyWhenTooShortOrTooFewCalipers()
    {
        var segment = new Segment2D(0.0, 0.0, 10.0, 0.0);
        Assert.True(CaliperPreviewGeometry.BuildSegmentCalipers(segment, 5, 20.0, 10.0).IsEmpty);
        Assert.True(CaliperPreviewGeometry.BuildSegmentCalipers(new Segment2D(0.0, 0.0, 100.0, 0.0), 1, 20.0, 10.0).IsEmpty);
    }

    [Fact]
    public void BuildCircleCalipers_ReturnsEmptyWhenArcTooShortForInset()
    {
        var shortArc = new Circle2D(100.0, 100.0, 50.0, 0.2, 0.15);
        var preview = CaliperPreviewGeometry.BuildCircleCalipers(shortArc, 6, 30.0, 10.0);
        Assert.True(preview.IsEmpty);
    }
}
