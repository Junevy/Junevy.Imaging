namespace Junevy.Imaging.ROI;

public abstract record RoiGeometry : Junevy.Imaging.Editing.EditorGeometry
{
    private protected RoiGeometry() { }
    public abstract RoiShape Shape { get; }

    protected static double Finite(double value, string name)
        => double.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(name);

    protected static double Positive(double value, string name)
        => Finite(value, name) > 0 ? value : throw new ArgumentOutOfRangeException(name);
}

public sealed record RectangleGeometry : RoiGeometry
{
    public RectangleGeometry(double left, double top, double right, double bottom)
    {
        Left = Finite(left, nameof(left));
        Top = Finite(top, nameof(top));
        Right = Finite(right, nameof(right));
        Bottom = Finite(bottom, nameof(bottom));
        if (right <= left || bottom <= top)
            throw new ArgumentException("矩形必须具有正数宽度和高度。");
    }
    public override RoiShape Shape => RoiShape.Rectangle1;
    public double Left { get; }
    public double Top { get; }
    public double Right { get; }
    public double Bottom { get; }
}

/// <summary>AngleRadians is HALCON phi; half lengths map to HALCON length1/length2.</summary>
public sealed record RotatedRectangleGeometry : RoiGeometry
{
    public RotatedRectangleGeometry(double centerX, double centerY,
        double angleRadians, double halfWidth, double halfHeight)
    {
        CenterX = Finite(centerX, nameof(centerX));
        CenterY = Finite(centerY, nameof(centerY));
        AngleRadians = Finite(angleRadians, nameof(angleRadians));
        HalfWidth = Positive(halfWidth, nameof(halfWidth));
        HalfHeight = Positive(halfHeight, nameof(halfHeight));
    }
    public override RoiShape Shape => RoiShape.Rectangle2;
    public double CenterX { get; }
    public double CenterY { get; }
    public double AngleRadians { get; }
    public double HalfWidth { get; }
    public double HalfHeight { get; }
}

public sealed record CircleGeometry : RoiGeometry
{
    public CircleGeometry(double centerX, double centerY, double radius)
    {
        CenterX = Finite(centerX, nameof(centerX));
        CenterY = Finite(centerY, nameof(centerY));
        Radius = Positive(radius, nameof(radius));
    }
    public override RoiShape Shape => RoiShape.Circle;
    public double CenterX { get; }
    public double CenterY { get; }
    public double Radius { get; }
}
