namespace Resonite.Assets.Textures;

// The cubics are Mitchell-Netravali with (B,C) = (0,1/2), (1/3,1/3) and (1,0).
public enum MipFilter { Box, Linear, CatmullRom, Mitchell, BSpline, Gaussian, Kaiser, Lanczos, Nearest }

public enum EdgeMode { Wrap, Clamp }

// Srgb averages colour channels in linear light, Linear the stored values (masks, roughness, HDR).
public enum ColourSpace { Srgb, Linear }

public sealed record ChainSettings
{
    public MipFilter Filter { get; init; } = MipFilter.Box;
    public IReadOnlyDictionary<int, MipFilter> LevelFilters { get; init; } = new Dictionary<int, MipFilter>();
    public EdgeMode Edge { get; init; } = EdgeMode.Wrap;
    public ColourSpace ColourSpace { get; init; } = ColourSpace.Srgb;
    // RGB decoded as a unit vector, averaged and renormalised.
    public bool NormalMap { get; init; }
    // When set, each generated level keeps level 0's share of texels with alpha at or above the cutoff.
    public float? AlphaCutoff { get; init; }
    // Level index to an image placed there unchanged, which generated levels never read.
    public IReadOnlyDictionary<int, RgbaImage> SuppliedLevels { get; init; } = new Dictionary<int, RgbaImage>();

    public MipFilter FilterFor(int level) => LevelFilters.TryGetValue(level, out MipFilter filter) ? filter : Filter;
}

public readonly record struct ResampleTap(int Source, double Weight);

public static class MipChain
{
    public const int LanczosLobes = 3;
    public const double KaiserHalfWidth = 3.0;
    public const double KaiserAlpha = 4.0;
    public const double GaussianSigma = 0.5;
    public const double GaussianHalfWidth = 4 * GaussianSigma;
    private const double CubicHalfWidth = 2.0;
    private const int CoverageScaleSearchSteps = 24;
    private const float CoverageScaleCeiling = 64f;
    private const double NormalLengthFloor = 1e-8;
    private const double BesselSeriesTolerance = 1e-17;

    public static double SrgbToLinear(double encoded) =>
        encoded <= 0.04045 ? encoded / 12.92 : Math.Pow((encoded + 0.055) / 1.055, 2.4);

    public static double LinearToSrgb(double linear)
    {
        double clipped = Math.Max(linear, 0.0);
        return clipped <= 0.0031308 ? clipped * 12.92 : 1.055 * Math.Pow(clipped, 1.0 / 2.4) - 0.055;
    }

    private static double Sinc(double x) => x == 0.0 ? 1.0 : Math.Sin(Math.PI * x) / (Math.PI * x);

    // Modified Bessel function of the first kind, order 0, by its power series.
    private static double BesselI0(double x)
    {
        double sum = 1.0, term = 1.0, halfSquared = x * x / 4.0;
        for (int k = 1; term > BesselSeriesTolerance * sum; k++)
        {
            term *= halfSquared / ((double)k * k);
            sum += term;
        }
        return sum;
    }

    private static double Lanczos(double distance)
    {
        distance = Math.Abs(distance);
        return distance < LanczosLobes ? Sinc(distance) * Sinc(distance / LanczosLobes) : 0.0;
    }

    private static double Kaiser(double distance)
    {
        if (Math.Abs(distance) >= KaiserHalfWidth) return 0.0;
        double ratio = distance / KaiserHalfWidth;
        double window = BesselI0(KaiserAlpha * Math.Sqrt(Math.Max(1.0 - ratio * ratio, 0.0))) / BesselI0(KaiserAlpha);
        return Sinc(distance) * window;
    }

    private static double Tent(double distance) => Math.Max(0.0, 1.0 - Math.Abs(distance));

    private static double Gaussian(double distance) =>
        Math.Abs(distance) >= GaussianHalfWidth ? 0.0 : Math.Exp(-distance * distance / (2 * GaussianSigma * GaussianSigma));

    private static double Cubic(double distance, double b, double c)
    {
        double x = Math.Abs(distance);
        if (x < 1) return ((12 - 9 * b - 6 * c) * x * x * x + (-18 + 12 * b + 6 * c) * x * x + (6 - 2 * b)) / 6;
        if (x < 2) return ((-b - 6 * c) * x * x * x + (6 * b + 30 * c) * x * x + (-12 * b - 48 * c) * x + (8 * b + 24 * c)) / 6;
        return 0.0;
    }

    private static (Func<double, double> Kernel, double HalfWidth) KernelOf(MipFilter filter) => filter switch
    {
        MipFilter.Linear => (Tent, 1.0),
        MipFilter.CatmullRom => (distance => Cubic(distance, 0, 0.5), CubicHalfWidth),
        MipFilter.Mitchell => (distance => Cubic(distance, 1.0 / 3, 1.0 / 3), CubicHalfWidth),
        MipFilter.BSpline => (distance => Cubic(distance, 1, 0), CubicHalfWidth),
        MipFilter.Gaussian => (Gaussian, GaussianHalfWidth),
        MipFilter.Lanczos => (Lanczos, LanczosLobes),
        MipFilter.Kaiser => (Kaiser, KaiserHalfWidth),
        _ => throw new ArgumentOutOfRangeException(nameof(filter), filter, "Box and nearest have no kernel."),
    };

    private static int EdgeIndex(int index, int length, EdgeMode edge) =>
        edge == EdgeMode.Wrap ? ((index % length) + length) % length : Math.Clamp(index, 0, length - 1);

    // The normalised source taps of every target texel along one axis, in source order.
    public static ResampleTap[][] ResampleTaps(int sourceLength, int targetLength, MipFilter filter, EdgeMode edge)
    {
        double scale = (double)sourceLength / targetLength;
        var taps = new ResampleTap[targetLength][];
        for (int target = 0; target < targetLength; target++)
        {
            if (filter == MipFilter.Nearest)
            {
                taps[target] = [new ResampleTap(Math.Min((int)((target + 0.5) * scale), sourceLength - 1), 1.0)];
                continue;
            }
            var texels = new List<(int Texel, double Weight)>();
            if (filter == MipFilter.Box)
            {
                double start = target * scale, end = (target + 1) * scale;
                for (int texel = (int)Math.Floor(start); texel < (int)Math.Ceiling(end); texel++)
                    texels.Add((texel, Math.Min(texel + 1, end) - Math.Max(texel, start)));
            }
            else
            {
                (Func<double, double> kernel, double halfWidth) = KernelOf(filter);
                double stretch = Math.Max(scale, 1.0);
                double support = halfWidth * stretch;
                double centre = (target + 0.5) * scale - 0.5;
                for (int texel = (int)Math.Floor(centre - support); texel <= (int)Math.Ceiling(centre + support); texel++)
                    texels.Add((texel, kernel((texel - centre) / stretch)));
            }
            texels.RemoveAll(entry => entry.Weight == 0.0);
            double total = 0.0;
            foreach ((_, double weight) in texels) total += weight;
            taps[target] = texels.Select(entry => new ResampleTap(EdgeIndex(entry.Texel, sourceLength, edge), entry.Weight / total)).ToArray();
        }
        return taps;
    }

    // Separable, each sum taken in tap order in double as the other ports do, so all give the same floats.
    public static RgbaImage Resample(RgbaImage image, int width, int height, MipFilter filter, EdgeMode edge)
    {
        const int channels = RgbaImage.Channels;
        ResampleTap[][] vertical = ResampleTaps(image.Height, height, filter, edge);
        ResampleTap[][] horizontal = ResampleTaps(image.Width, width, filter, edge);
        int sourceRow = image.Width * channels;
        var columnsDone = new double[height * sourceRow];
        float[] source = image.Pixels;
        Parallel.For(0, height, targetY =>
        {
            Span<double> row = columnsDone.AsSpan(targetY * sourceRow, sourceRow);
            foreach (ResampleTap tap in vertical[targetY])
            {
                ReadOnlySpan<float> sourceSpan = source.AsSpan(tap.Source * sourceRow, sourceRow);
                for (int index = 0; index < sourceRow; index++) row[index] += tap.Weight * sourceSpan[index];
            }
        });
        var result = new RgbaImage(width, height);
        float[] target = result.Pixels;
        Parallel.For(0, height, targetY =>
        {
            ReadOnlySpan<double> row = columnsDone.AsSpan(targetY * sourceRow, sourceRow);
            for (int targetX = 0; targetX < width; targetX++)
            {
                double red = 0, green = 0, blue = 0, alpha = 0;
                foreach (ResampleTap tap in horizontal[targetX])
                {
                    int offset = tap.Source * channels;
                    red += tap.Weight * row[offset];
                    green += tap.Weight * row[offset + 1];
                    blue += tap.Weight * row[offset + 2];
                    alpha += tap.Weight * row[offset + 3];
                }
                int destination = (targetY * width + targetX) * channels;
                target[destination] = (float)red;
                target[destination + 1] = (float)green;
                target[destination + 2] = (float)blue;
                target[destination + 3] = (float)alpha;
            }
        });
        return result;
    }

    public static double AlphaCoverage(ReadOnlySpan<float> alpha, float cutoff)
    {
        int covered = 0;
        foreach (float value in alpha)
        {
            if (value >= cutoff) covered++;
        }
        return (double)covered / alpha.Length;
    }

    public static float[] AlphaChannel(RgbaImage image)
    {
        var alpha = new float[image.Width * image.Height];
        for (int texel = 0; texel < alpha.Length; texel++) alpha[texel] = image.Pixels[texel * RgbaImage.Channels + 3];
        return alpha;
    }

    private static float[] ScaledAlpha(float[] alpha, float scale)
    {
        var scaled = new float[alpha.Length];
        for (int index = 0; index < alpha.Length; index++) scaled[index] = Math.Clamp(alpha[index] * scale, 0f, 1f);
        return scaled;
    }

    // Scales alpha by bisection until the share at or above the cutoff matches (Castano's method).
    public static float[] PreserveCoverage(float[] alpha, float cutoff, double targetCoverage)
    {
        float low = 0f, high = CoverageScaleCeiling;
        for (int step = 0; step < CoverageScaleSearchSteps; step++)
        {
            float middle = (low + high) / 2f;
            if (AlphaCoverage(ScaledAlpha(alpha, middle), cutoff) < targetCoverage) low = middle;
            else high = middle;
        }
        double lowError = Math.Abs(AlphaCoverage(ScaledAlpha(alpha, low), cutoff) - targetCoverage);
        double highError = Math.Abs(AlphaCoverage(ScaledAlpha(alpha, high), cutoff) - targetCoverage);
        return ScaledAlpha(alpha, lowError <= highError ? low : high);
    }

    // Level 0 converted, once and only when a filter needs it, into the space the filter averages in.
    private sealed class PreparedSource
    {
        private readonly ChainSettings settings;
        private readonly RgbaImage levelZero;
        private RgbaImage? converted;
        private readonly float[] minimum = new float[RgbaImage.Channels];
        private readonly float[] maximum = new float[RgbaImage.Channels];
        private readonly double? coverage;

        public PreparedSource(RgbaImage levelZero, ChainSettings settings)
        {
            this.settings = settings;
            this.levelZero = levelZero;
            Array.Fill(minimum, float.PositiveInfinity);
            Array.Fill(maximum, float.NegativeInfinity);
            float[] source = levelZero.Pixels;
            for (int index = 0; index < source.Length; index++)
            {
                int channel = index % RgbaImage.Channels;
                minimum[channel] = Math.Min(minimum[channel], source[index]);
                maximum[channel] = Math.Max(maximum[channel], source[index]);
            }
            if (settings.AlphaCutoff is { } cutoff) coverage = AlphaCoverage(AlphaChannel(levelZero), cutoff);
        }

        private RgbaImage Converted()
        {
            if (converted != null) return converted;
            converted = levelZero.Clone();
            float[] source = levelZero.Pixels, pixels = converted.Pixels;
            for (int texel = 0; texel < pixels.Length; texel += RgbaImage.Channels)
            {
                for (int channel = 0; channel < 3; channel++)
                {
                    float value = source[texel + channel];
                    if (settings.NormalMap) pixels[texel + channel] = value * 2f - 1f;
                    else if (settings.ColourSpace == ColourSpace.Srgb) pixels[texel + channel] = (float)SrgbToLinear(value);
                }
            }
            return converted;
        }

        public RgbaImage Level(int width, int height, MipFilter filter)
        {
            // Nearest skips conversion, as a round trip through linear light would drift the values it keeps.
            bool converts = filter != MipFilter.Nearest;
            RgbaImage resampled = Resample(converts ? Converted() : levelZero, width, height, filter, settings.Edge);
            float[] pixels = resampled.Pixels;
            for (int texel = 0; texel < pixels.Length; texel += RgbaImage.Channels)
            {
                if (converts && settings.NormalMap)
                {
                    double x = pixels[texel], y = pixels[texel + 1], z = pixels[texel + 2];
                    double length = Math.Sqrt(x * x + y * y + z * z);
                    if (length > NormalLengthFloor) (x, y, z) = (x / length, y / length, z / length);
                    else (x, y, z) = (0.0, 0.0, 1.0);
                    pixels[texel] = (float)(x * 0.5 + 0.5);
                    pixels[texel + 1] = (float)(y * 0.5 + 0.5);
                    pixels[texel + 2] = (float)(z * 0.5 + 0.5);
                }
                else if (converts && settings.ColourSpace == ColourSpace.Srgb)
                {
                    for (int channel = 0; channel < 3; channel++) pixels[texel + channel] = (float)LinearToSrgb(pixels[texel + channel]);
                }
                // Negative-lobe kernels ring past level 0's range, so clamp, but not a renormalised normal.
                for (int channel = converts && settings.NormalMap ? 3 : 0; channel < RgbaImage.Channels; channel++)
                    pixels[texel + channel] = Math.Clamp(pixels[texel + channel], minimum[channel], maximum[channel]);
            }
            if (coverage is { } targetCoverage)
            {
                float[] kept = PreserveCoverage(AlphaChannel(resampled), settings.AlphaCutoff!.Value, targetCoverage);
                for (int texel = 0; texel < kept.Length; texel++) pixels[texel * RgbaImage.Channels + 3] = kept[texel];
            }
            return resampled;
        }
    }

    private static void RefuseChangedValues(RgbaImage levelZero, ChainSettings settings, int levelCount)
    {
        MipFilter[] filters = [.. Enumerable.Range(1, levelCount - 1).Where(index => !settings.SuppliedLevels.ContainsKey(index)).Select(settings.FilterFor)];
        if (filters.Length == 0) return;
        bool decodesSrgb = !settings.NormalMap && settings.ColourSpace == ColourSpace.Srgb && filters.Any(filter => filter != MipFilter.Nearest);
        bool rings = filters.Any(filter => filter is MipFilter.CatmullRom or MipFilter.Mitchell or MipFilter.Kaiser or MipFilter.Lanczos);
        float[] pixels = levelZero.Pixels;
        for (int index = 0; index < pixels.Length; index++)
        {
            float value = pixels[index];
            int channel = index % RgbaImage.Channels;
            string? reason =
                decodesSrgb && channel < 3 && value < 0f ? "negative colour has no sRGB value"
                : rings && float.IsInfinity(value) ? "this filter has negative weights, which make NaN of infinity"
                : null;
            if (reason is null) continue;
            int texel = index / RgbaImage.Channels;
            string shown = float.IsPositiveInfinity(value) ? "infinity" : float.IsNegativeInfinity(value) ? "-infinity" : value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            throw new ArgumentException($"Level 0 texel ({texel % levelZero.Width}, {texel / levelZero.Width}) channel {"RGBA"[channel]} is {shown}: {reason}.", nameof(levelZero));
        }
    }

    // Each generated level is resampled from level 0, so a supplied level changes only the level it names.
    public static IReadOnlyList<RgbaImage> Build(RgbaImage levelZero, ChainSettings settings)
    {
        if (settings.AlphaCutoff is { } cutoff && !(cutoff > 0f && cutoff < 1f))
            throw new ArgumentException($"Alpha cutoff {cutoff} must lie strictly between 0 and 1.", nameof(settings));
        var sizes = DdsFormat.MipSizes(levelZero.Width, levelZero.Height);
        foreach ((int index, RgbaImage supplied) in settings.SuppliedLevels)
        {
            if (index == 0) throw new ArgumentException("Level 0 is the source image; pass it as the source, not as a supplied level.", nameof(settings));
            if (index < 0 || index >= sizes.Count)
                throw new ArgumentException($"Supplied level {index}: a {sizes[0]} chain has levels 0 to {sizes.Count - 1}.", nameof(settings));
            if (supplied.Width != sizes[index].Width || supplied.Height != sizes[index].Height)
                throw new ArgumentException($"Supplied level {index} is {supplied.Width}x{supplied.Height}, level {index} of {sizes[0]} is {sizes[index]}.", nameof(settings));
        }
        foreach (int index in settings.LevelFilters.Keys)
        {
            if (index == 0) throw new ArgumentException("Level 0 is the source image; it has no filter.", nameof(settings));
            if (index < 0 || index >= sizes.Count)
                throw new ArgumentException($"Filter for level {index}: a {sizes[0]} chain has levels 0 to {sizes.Count - 1}.", nameof(settings));
        }
        RefuseChangedValues(levelZero, settings, sizes.Count);
        PreparedSource? source = null;
        var chain = new List<RgbaImage> { levelZero };
        for (int index = 1; index < sizes.Count; index++)
        {
            if (settings.SuppliedLevels.TryGetValue(index, out RgbaImage? supplied))
            {
                chain.Add(supplied);
                continue;
            }
            source ??= new PreparedSource(levelZero, settings);
            chain.Add(source.Level(sizes[index].Width, sizes[index].Height, settings.FilterFor(index)));
        }
        return chain;
    }

    // The chain for DdsFormat.Encode, each level rounded to the smallest storage holding inputs exactly.
    public static DdsImage BuildDds(RgbaImage levelZero, ChainSettings settings, DdsStorage? requested = null)
    {
        DdsStorage storage = DdsStorages.Choose([levelZero, .. settings.SuppliedLevels.Values], requested);
        return new DdsImage(storage, Build(levelZero, settings).Select(level => DdsStorages.Quantize(level, storage)).ToList());
    }
}
