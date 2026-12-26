using System.Globalization;
using System.Text.RegularExpressions;

namespace Resonite.Assets.Unity;

// The one grammar of the numbers in Unity text: ASCII digits, and Infinity or NaN spelt out.
internal static partial class UnityText
{
    public static long Whole(string text, string path, long minimum = long.MinValue, long maximum = long.MaxValue) =>
        WholePattern().IsMatch(text) && long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long value) && value >= minimum && value <= maximum
            ? value : throw new InvalidDataException($"{path} is not an integer in range: '{text}'.");

    public static int Int32(string text, string path) => (int)Whole(text, path, int.MinValue, int.MaxValue);

    // The double a float32 is rounded from, with one NaN pattern whatever the platform parses.
    public static double Number(string text, string path)
    {
        if (!NumberPattern().IsMatch(text))
            throw new InvalidDataException($"{path} is '{text}', not a number.");
        double value = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (float.IsInfinity((float)value) && !text.EndsWith("Infinity", StringComparison.Ordinal))
            throw new InvalidDataException($"{path} is '{text}', which does not fit a 32-bit float.");
        return double.IsNaN(value) ? BitConverter.Int64BitsToDouble(0x7FF8000000000000) : value;
    }

    public static float Single(string text, string path) => (float)Number(text, path);

    [GeneratedRegex(@"\A[+-]?[0-9]+\z")]
    private static partial Regex WholePattern();

    [GeneratedRegex(@"\A(NaN|[+-]?(Infinity|([0-9]+(\.[0-9]*)?|\.[0-9]+)([eE][+-]?[0-9]+)?))\z")]
    private static partial Regex NumberPattern();
}
