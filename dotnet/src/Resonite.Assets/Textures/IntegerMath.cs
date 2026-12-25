namespace Resonite.Assets.Textures;

internal static class IntegerMath
{
    public static int DivideUp(int value, int divisor) => (int)(((long)value + divisor - 1) / divisor);
}
