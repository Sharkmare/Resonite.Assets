using System.Globalization;

namespace Resonite.Assets.Values;

// Spells a number the same way in every language's refusal messages.
internal static class NumberWords
{
    public static string Of(double value) =>
        double.IsNaN(value) ? "NaN" : double.IsPositiveInfinity(value) ? "infinity" : double.IsNegativeInfinity(value) ? "-infinity" : value.ToString(CultureInfo.InvariantCulture);
}
