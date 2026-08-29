namespace Nitrate.Optimizations;

public struct AnimatedPoint(int x, int y, AnimatedPointType type)
{
    public int X { get; set; } = x;

    public int Y { get; set; } = y;

    public AnimatedPointType Type { get; set; } = type;
}

public enum AnimatedPointType
{
    AnimatedTile,
}
