using System.Text.Json;
using Resonite.Assets.Animations;
using Resonite.Assets.Conversion;
using Resonite.Assets.Values;

namespace Resonite.Assets.Gltf;

public sealed class GltfAnimationOptions
{
    public int? AnimationIndex { get; init; }
    public string? AnimationName { get; init; }
    public IReadOnlyCollection<string> AllowedLosses { get; init; } = [];

    /// <summary>Adds slerp keys inside linear rotation segments so nlerp keeps the file motion.</summary>
    public bool SubdivideLinearRotations { get; init; }
}

public enum GltfAnimationPath
{
    Translation,
    Rotation,
    Scale,
    Weights,
}

/// <summary>What a track animates: the glTF node by index and name, and for morph weights the target it drives.</summary>
public sealed record GltfAnimationTarget(int TrackIndex, int NodeIndex, string NodeName, GltfAnimationPath Path, int? MorphTargetIndex, string? MorphTargetName);

public sealed record GltfAnimationConversion(Animation Animation, IReadOnlyList<GltfAnimationTarget> Targets, IReadOnlyList<ConversionLoss> Losses, IReadOnlyList<string> Warnings)
{
    /// <summary>The slerp keys SubdivideLinearRotations added inside linear rotation segments.</summary>
    public int AddedRotationKeys { get; init; }
}

/// <summary>One glTF animation as AnimX keys, times and interpolations in the engine's mirrored space.</summary>
public static class GltfToAnimation
{
    public const string RotationLinearNlerp = "rotation-linear-nlerp";
    public const string AnimationPointerChannels = "animation-pointer-channels";
    public const string ChannelsWithoutNode = "channels-without-node";

    public static IReadOnlyList<string> LossNames { get; } = [AnimationPointerChannels, ChannelsWithoutNode, RotationLinearNlerp];

    public const string PositionProperty = "Position";
    public const string RotationProperty = "Rotation";
    public const string ScaleProperty = "Scale";
    public const string BlendShapePropertyPrefix = "BlendShape/";

    /// <summary>Radians below which one segment's nlerp and slerp read the same in float32.</summary>
    internal const double NlerpNoiseRadians = 1e-6;
    private const int NlerpSamples = 512;

    public static GltfAnimationConversion Convert(string path, GltfAnimationOptions? options = null)
    {
        using GltfFile file = GltfFile.Read(path);
        return Convert(file, options);
    }

    public static GltfAnimationConversion Convert(GltfFile file, GltfAnimationOptions? options = null)
    {
        options ??= new GltfAnimationOptions();
        var ledger = new LossLedger(LossNames, options.AllowedLosses);
        int animationIndex = SelectAnimation(file, options);
        JsonElement animation = file.Item("animations", animationIndex);
        var converter = new Converter(file, animation, ledger, options.SubdivideLinearRotations);
        converter.Run();
        var result = new Animation { Name = NameOf(animation) is { Length: > 0 } name ? name : $"animations[{animationIndex}]" };
        result.Tracks.AddRange(converter.Tracks);
        IReadOnlyList<ConversionLoss> losses = ledger.RequireAllowed();
        if (result.Tracks.Count == 0)
            throw new InvalidDataException($"Animation {animationIndex} has no channel this conversion can hold.");
        result.GlobalDuration = result.MaxTrackDuration;
        return new GltfAnimationConversion(result, converter.Targets, losses, Warnings(file, animationIndex, converter)) { AddedRotationKeys = converter.SubdivisionKeys };
    }

    private static List<string> Warnings(GltfFile file, int animationIndex, Converter converter)
    {
        var warnings = new List<string>();
        if (file.Count("animations") > 1)
            warnings.Add($"Animation {animationIndex} is converted alone; the file has {file.Count("animations")}.");
        if (converter.SignFlips > 0)
            warnings.Add($"{converter.SignFlips} rotation key{(converter.SignFlips == 1 ? " has" : "s have")} its sign flipped to stay in the hemisphere of the key before, which is the same rotation and makes the engine's nlerp take the short way.");
        if (converter.EqualTimeSteps > 0)
            warnings.Add($"{converter.EqualTimeSteps} key{(converter.EqualTimeSteps == 1 ? " shares" : "s share")} its time with the key before; the file's order is kept.");
        if (converter.DuplicateTracks > 0)
            warnings.Add($"{converter.DuplicateTracks} track{(converter.DuplicateTracks == 1 ? " repeats" : "s repeat")} a node and property of an earlier track; both are kept, told apart by their node index.");
        if (converter.SubdivisionKeys > 0)
            warnings.Add($"{converter.SubdivisionKeys} slerp key{(converter.SubdivisionKeys == 1 ? " was" : "s were")} added inside linear rotation segments, so the engine's nlerp stays within a millionth of a radian of glTF's slerp.");
        if (converter.LargestNlerpDeviationRadians > 0)
            warnings.Add($"Linear rotation keys play as nlerp in the engine and as slerp in glTF; the paths part by at most {converter.LargestNlerpDeviationRadians * 180 / Math.PI:0.####} degrees.");
        return warnings;
    }

    private static int SelectAnimation(GltfFile file, GltfAnimationOptions options)
    {
        int count = file.Count("animations");
        if (options.AnimationIndex is int index)
            return index >= 0 && index < count ? index : throw new ArgumentException($"Animation {index} does not exist; the file has {count}.");
        if (options.AnimationName is string name)
        {
            int[] matches = [.. Enumerable.Range(0, count).Where(candidate => NameOf(file.Item("animations", candidate)) == name)];
            return matches.Length == 1 ? matches[0] : throw new ArgumentException($"{matches.Length} animations are named '{name}'.");
        }
        return count switch
        {
            1 => 0,
            0 => throw new InvalidDataException("The file has no animations."),
            _ => throw new ArgumentException($"The file has {count} animations ({string.Join(", ", Enumerable.Range(0, count).Select(candidate => $"{candidate}: '{NameOf(file.Item("animations", candidate))}'"))}); choose one by index or name."),
        };
    }

    private static string NameOf(JsonElement element) => element.TryGetProperty("name", out JsonElement name) ? name.GetString() ?? "" : "";

    private sealed class Converter(GltfFile file, JsonElement animation, LossLedger ledger, bool subdivideLinearRotations)
    {
        public List<AnimationTrack> Tracks { get; } = [];
        public List<GltfAnimationTarget> Targets { get; } = [];
        public int SignFlips { get; private set; }
        public int EqualTimeSteps { get; private set; }
        public int DuplicateTracks { get; private set; }
        public double LargestNlerpDeviationRadians { get; private set; }
        public int SubdivisionKeys { get; private set; }

        public void Run()
        {
            if (!animation.TryGetProperty("channels", out JsonElement channels) || channels.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("The animation has no channels.");
            if (!animation.TryGetProperty("samplers", out JsonElement samplers) || samplers.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("The animation has no samplers.");
            int channelIndex = 0;
            foreach (JsonElement channel in channels.EnumerateArray())
            {
                AddChannel(channel, samplers, channelIndex);
                channelIndex++;
            }
        }

        private void AddChannel(JsonElement channel, JsonElement samplers, int channelIndex)
        {
            JsonElement target = channel.GetProperty("target");
            string path = target.GetProperty("path").GetString() ?? "";
            if (path == "pointer")
            {
                ledger.Add(AnimationPointerChannels);
                return;
            }
            if (!target.TryGetProperty("node", out JsonElement nodeElement))
            {
                ledger.Add(ChannelsWithoutNode);
                return;
            }
            int sampler = channel.GetProperty("sampler").GetInt32();
            if (sampler < 0 || sampler >= samplers.GetArrayLength())
                throw new InvalidDataException($"Channel {channelIndex} names sampler {sampler}; the animation has {samplers.GetArrayLength()}.");
            int node = nodeElement.GetInt32();
            JsonElement nodeDescription = file.Item("nodes", node);
            string nodeName = NodeName(node, nodeDescription);
            JsonElement samplerElement = samplers[sampler];
            string interpolationName = samplerElement.TryGetProperty("interpolation", out JsonElement named) ? named.GetString() ?? "LINEAR" : "LINEAR";
            KeyframeInterpolation interpolation = interpolationName switch
            {
                "LINEAR" => KeyframeInterpolation.Linear,
                "STEP" => KeyframeInterpolation.Hold,
                "CUBICSPLINE" => KeyframeInterpolation.CubicBezier,
                _ => throw new InvalidDataException($"Channel {channelIndex} has the interpolation '{interpolationName}'."),
            };
            int inputAccessor = samplerElement.GetProperty("input").GetInt32();
            int outputAccessor = samplerElement.GetProperty("output").GetInt32();
            float[] times = file.ReadFloats(inputAccessor);
            float[] output = file.ReadFloats(outputAccessor);
            CheckTimes(times, channelIndex);
            int outputsPerKey = interpolation == KeyframeInterpolation.CubicBezier ? 3 : 1;
            if (times.Length == 0)
                throw new InvalidDataException($"Channel {channelIndex} has no keys.");
            if (interpolation == KeyframeInterpolation.CubicBezier && times.Length < 2)
                throw new InvalidDataException($"Channel {channelIndex} is a cubic spline of {times.Length} key; glTF needs at least two.");

            switch (path)
            {
                case "translation":
                    AddVector(node, nodeName, GltfAnimationPath.Translation, PositionProperty, times, output, interpolation, outputsPerKey, channelIndex, mirror: true);
                    break;
                case "scale":
                    AddVector(node, nodeName, GltfAnimationPath.Scale, ScaleProperty, times, output, interpolation, outputsPerKey, channelIndex, mirror: false);
                    break;
                case "rotation":
                    AddRotation(node, nodeName, times, output, interpolation, outputsPerKey, channelIndex);
                    break;
                case "weights":
                    AddWeights(node, nodeName, nodeDescription, times, output, interpolation, outputsPerKey, channelIndex);
                    break;
                default:
                    throw new InvalidDataException($"Channel {channelIndex} animates '{path}'.");
            }
        }

        private string NodeName(int node, JsonElement description)
        {
            string name = NameOf(description);
            // Assimp names an unnamed node after its place in the file.
            return name.Length > 0 ? name : $"nodes[{node}]";
        }

        private void CheckTimes(float[] times, int channelIndex)
        {
            for (int index = 0; index < times.Length; index++)
            {
                if (!float.IsFinite(times[index]) || times[index] < 0f)
                    throw new InvalidDataException($"Channel {channelIndex} key {index} is at time {times[index]}; glTF times are finite and not negative.");
                if (index > 0 && times[index] < times[index - 1])
                    throw new InvalidDataException($"Channel {channelIndex} key {index} is at time {times[index]}, before the key ahead of it at {times[index - 1]}.");
                if (index > 0 && times[index] == times[index - 1])
                    EqualTimeSteps++;
            }
        }

        private void Register(AnimationTrack track, int node, string nodeName, string property, GltfAnimationPath path, int? morphIndex, string? morphName)
        {
            track.Node = nodeName;
            track.Property = property;
            if (Tracks.Any(existing => existing.Node == nodeName && existing.Property == property))
                DuplicateTracks++;
            Targets.Add(new GltfAnimationTarget(Tracks.Count, node, nodeName, path, morphIndex, morphName));
            Tracks.Add(track);
        }

        private void AddVector(int node, string nodeName, GltfAnimationPath path, string property, float[] times, float[] output, KeyframeInterpolation interpolation, int outputsPerKey, int channelIndex, bool mirror)
        {
            RequireOutput(output, times.Length * outputsPerKey * 3, channelIndex, "vec3");
            Float3 Element(int slot) => mirror ? new Float3(-output[slot * 3], output[slot * 3 + 1], output[slot * 3 + 2]) : new Float3(output[slot * 3], output[slot * 3 + 1], output[slot * 3 + 2]);
            var track = BuildTrack(times, interpolation, outputsPerKey, Element, Combine);
            Register(track, node, nodeName, property, path, null, null);
        }

        private static Float3 Combine(Float3 value, Float3 tangent, float scale, int sign) =>
            new(value.X + sign * tangent.X * scale, value.Y + sign * tangent.Y * scale, value.Z + sign * tangent.Z * scale);

        private void AddRotation(int node, string nodeName, float[] times, float[] output, KeyframeInterpolation interpolation, int outputsPerKey, int channelIndex)
        {
            RequireOutput(output, times.Length * outputsPerKey * 4, channelIndex, "vec4");
            FloatQ Element(int slot) => new(output[slot * 4], -output[slot * 4 + 1], -output[slot * 4 + 2], output[slot * 4 + 3]);
            var track = BuildTrack(times, interpolation, outputsPerKey, Element, Combine);
            if (interpolation == KeyframeInterpolation.Linear)
                ContinueHemisphere(track);
            Register(track, node, nodeName, RotationProperty, GltfAnimationPath.Rotation, null, null);
        }

        private static FloatQ Combine(FloatQ value, FloatQ tangent, float scale, int sign) =>
            new(value.X + sign * tangent.X * scale, value.Y + sign * tangent.Y * scale, value.Z + sign * tangent.Z * scale, value.W + sign * tangent.W * scale);

        // A negative dot with the key before is the same rotation one sign over, so it is flipped.
        private void ContinueHemisphere(CurveTrack<FloatQ> track)
        {
            for (int index = 1; index < track.Keyframes.Count; index++)
            {
                FloatQ previous = track.Keyframes[index - 1].Value;
                FloatQ current = track.Keyframes[index].Value;
                if (Dot(previous, current) < 0f)
                {
                    track.Keyframes[index] = track.Keyframes[index] with { Value = new FloatQ(-current.X, -current.Y, -current.Z, -current.W) };
                    SignFlips++;
                }
            }
            if (subdivideLinearRotations)
                Subdivide(track);
            for (int index = 0; index + 1 < track.Keyframes.Count; index++)
            {
                double deviation = NlerpDeviationRadians(track.Keyframes[index].Value, track.Keyframes[index + 1].Value);
                if (deviation > NlerpNoiseRadians)
                {
                    ledger.Add(RotationLinearNlerp);
                    LargestNlerpDeviationRadians = Math.Max(LargestNlerpDeviationRadians, deviation);
                }
            }
        }

        // Each part gets half the noise limit, leaving room for float32 rounding of the written keys.
        private void Subdivide(CurveTrack<FloatQ> track)
        {
            var keys = new List<Keyframe<FloatQ>>(track.Keyframes.Count);
            for (int index = 0; index < track.Keyframes.Count; index++)
            {
                Keyframe<FloatQ> from = track.Keyframes[index];
                keys.Add(from);
                if (index + 1 == track.Keyframes.Count)
                    break;
                Keyframe<FloatQ> to = track.Keyframes[index + 1];
                double arc = HalfArc(from.Value, to.Value);
                int parts = PartsWithin(arc, NlerpNoiseRadians / 2);
                // A segment of no duration has no in-between to play.
                if (parts == 1 || to.Time <= from.Time)
                    continue;
                for (int part = 1; part < parts; part++)
                {
                    double along = (double)part / parts;
                    float time = (float)(from.Time + (to.Time - from.Time) * along);
                    if (time <= keys[^1].Time || time >= to.Time)
                        continue;
                    keys.Add(new Keyframe<FloatQ>(time, Slerp(from.Value, to.Value, arc, along)));
                    SubdivisionKeys++;
                }
            }
            track.Keyframes.Clear();
            track.Keyframes.AddRange(keys);
        }

        private static float Dot(FloatQ a, FloatQ b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;

        private void AddWeights(int node, string nodeName, JsonElement nodeDescription, float[] times, float[] output, KeyframeInterpolation interpolation, int outputsPerKey, int channelIndex)
        {
            int perKey = times.Length * outputsPerKey;
            if (output.Length == 0 || output.Length % perKey != 0)
                throw new InvalidDataException($"Channel {channelIndex} has {output.Length} weights for {times.Length} keys.");
            int targetCount = output.Length / perKey;
            string[] names = TargetNames(nodeDescription, targetCount, channelIndex);
            for (int target = 0; target < targetCount; target++)
            {
                int offset = target;
                CurveTrack<float> track = BuildTrack(times, interpolation, outputsPerKey, slot => output[slot * targetCount + offset], (value, tangent, scale, sign) => value + sign * tangent * scale);
                string? name = names[target].Length > 0 ? names[target] : null;
                Register(track, node, nodeName, BlendShapePropertyPrefix + target, GltfAnimationPath.Weights, target, name);
            }
        }

        private string[] TargetNames(JsonElement nodeDescription, int targetCount, int channelIndex)
        {
            if (!nodeDescription.TryGetProperty("mesh", out JsonElement meshElement))
                throw new InvalidDataException($"Channel {channelIndex} animates weights on a node without a mesh.");
            JsonElement mesh = file.Item("meshes", meshElement.GetInt32());
            int meshTargets = mesh.TryGetProperty("primitives", out JsonElement primitives) && primitives.GetArrayLength() > 0 && primitives[0].TryGetProperty("targets", out JsonElement targets) ? targets.GetArrayLength() : 0;
            if (meshTargets != targetCount)
                throw new InvalidDataException($"Channel {channelIndex} has {targetCount} weights per key; the node's mesh has {meshTargets} morph targets.");
            string[] declared = GltfToMesh.TargetNames(mesh);
            return [.. Enumerable.Range(0, targetCount).Select(index => index < declared.Length ? declared[index] : "")];
        }

        private static void RequireOutput(float[] output, int expected, int channelIndex, string kind)
        {
            if (output.Length != expected)
                throw new InvalidDataException($"Channel {channelIndex} has {output.Length / (kind == "vec3" ? 3 : 4)} {kind} values for its keys and interpolation; it needs {expected / (kind == "vec3" ? 3 : 4)}.");
        }

        // Cubic keys hold in-tangent, value and out-tangent, which become the engine's Bezier control points.
        private static CurveTrack<T> BuildTrack<T>(float[] times, KeyframeInterpolation interpolation, int outputsPerKey, Func<int, T> element, Func<T, T, float, int, T> offset)
        {
            var track = new CurveTrack<T> { SharedInterpolation = interpolation };
            int count = times.Length;
            T ValueOf(int key) => element(key * outputsPerKey + (outputsPerKey == 3 ? 1 : 0));
            for (int key = 0; key < count; key++)
                track.Keyframes.Add(new Keyframe<T>(times[key], ValueOf(key)));
            if (interpolation != KeyframeInterpolation.CubicBezier)
                return track;
            track.Tangents = [];
            for (int key = 0; key < count; key++)
            {
                T value = ValueOf(key);
                T left = value;
                T right = value;
                if (key > 0)
                    left = offset(value, element(key * 3), (times[key] - times[key - 1]) / 3f, -1);
                if (key + 1 < count)
                    right = offset(value, element(key * 3 + 2), (times[key + 1] - times[key]) / 3f, 1);
                track.Tangents.Add(new Tangents<T>(left, right));
            }
            return track;
        }
    }

    /// <summary>The most the nlerp path between two unit quaternions strays from slerp, as an angle.</summary>
    internal static double NlerpDeviationRadians(FloatQ from, FloatQ to) => NlerpDeviationRadians(HalfArc(from, to));

    // The angle between two quaternions on the unit sphere, half the turn between the rotations they are.
    private static double HalfArc(FloatQ from, FloatQ to) =>
        Math.Acos(Math.Min(1.0, Math.Abs((double)from.X * to.X + (double)from.Y * to.Y + (double)from.Z * to.Z + (double)from.W * to.W)));

    // The fewest equal parts of a segment whose nlerp stays within the limit.
    internal static int PartsWithin(double arc, double limitRadians)
    {
        int parts = 1;
        while (NlerpDeviationRadians(arc / parts) > limitRadians)
            parts++;
        return parts;
    }

    // glTF's spherical interpolation, in double, between keys already in one hemisphere.
    internal static FloatQ Slerp(FloatQ from, FloatQ to, double arc, double along)
    {
        double sine = Math.Sin(arc);
        double fromWeight = Math.Sin((1 - along) * arc) / sine;
        double toWeight = Math.Sin(along * arc) / sine;
        return new FloatQ(
            (float)(fromWeight * from.X + toWeight * to.X), (float)(fromWeight * from.Y + toWeight * to.Y),
            (float)(fromWeight * from.Z + toWeight * to.Z), (float)(fromWeight * from.W + toWeight * to.W));
    }

    private static double NlerpDeviationRadians(double arc)
    {
        double largest = 0;
        for (int sample = 1; sample < NlerpSamples; sample++)
        {
            double t = (double)sample / NlerpSamples;
            double along = Math.Atan2(t * Math.Sin(arc), (1 - t) + t * Math.Cos(arc));
            largest = Math.Max(largest, Math.Abs(along - t * arc));
        }
        return 2 * largest;
    }
}
