using Resonite.Assets.Animations;
using Resonite.Assets.Conversion;
using Resonite.Assets.Gltf;
using Resonite.Assets.Values;

namespace Resonite.Assets.Fbx;

public sealed class FbxAnimationOptions
{
    public int? StackIndex { get; init; }
    public string? StackName { get; init; }
    public IReadOnlyCollection<string> AllowedLosses { get; init; } = [];
}

public enum FbxAnimationProperty
{
    Translation,
    Rotation,
    Scale,
    BlendShape,
}

/// <summary>What a track animates: a part of a model's local transform or a blendshape channel.</summary>
public sealed record FbxAnimationTarget(int TrackIndex, FbxModel Model, FbxAnimationProperty Property, int? BlendShapeIndex, string? BlendShapeName);

public sealed record FbxAnimationConversion(Animation Animation, IReadOnlyList<FbxAnimationTarget> Targets, IReadOnlyList<ConversionLoss> Losses, IReadOnlyList<string> Warnings);

public sealed partial class FbxSceneFile
{
    public const string CubicTangents = "fbx-cubic-tangents";
    public const string MixedInterpolation = "fbx-mixed-interpolation-in-one-track";
    public const string BetweenKeyMotion = "fbx-between-key-motion-differs";
    public const string ShearedKeys = "fbx-sheared-keys";
    public const string NegativeKeyTimes = "fbx-negative-key-times-shifted";
    public const string UnsupportedCurveNodes = "fbx-unsupported-animated-properties";

    public static IReadOnlyList<string> AnimationLossNames { get; } = [BetweenKeyMotion, CubicTangents, MixedInterpolation, NegativeKeyTimes, ShearedKeys, UnsupportedCurveNodes];

    /// <summary>One animation stack as AnimX tracks with every key kept, in the engine's mirrored space.</summary>
    public FbxAnimationConversion ConvertAnimation(FbxAnimationOptions? options = null) => new FbxAnimationConverter(this, options ?? new FbxAnimationOptions()).Convert();
}

internal sealed class FbxAnimationConverter(FbxSceneFile file, FbxAnimationOptions options)
{
    private const double KTimeTicksPerSecond = 46186158000.0;
    private const int ConstantInterpolation = 0x2, LinearInterpolation = 0x4, CubicInterpolation = 0x8;
    private const int BetweenKeySamples = 16;
    private const double ValueNoise = 1e-5;

    private sealed record Curve(long[] Ticks, double[] Values, KeyframeInterpolation[] Interpolations);

    private readonly LossLedger ledger = new(FbxSceneFile.AnimationLossNames, options.AllowedLosses);
    private readonly List<AnimationTrack> tracks = [];
    private readonly List<FbxAnimationTarget> targets = [];
    private readonly List<string> warnings = [];
    private int cubicKeys;

    public FbxAnimationConversion Convert()
    {
        FbxNode stack = SelectStack();
        FbxNode[] layers = [.. file.Scene.Children(stack).Where(child => child.Name == "AnimationLayer")];
        if (layers.Length != 1)
            throw new NotSupportedException($"fbx-animation-layers: stack '{FbxScene.ObjectName(stack)}' has {layers.Length} layers, and only one layer plays without a blend this format cannot hold.");
        var curveNodes = new List<(FbxNode Node, long Id, FbxModel? Model, string Property, FbxNode? Channel)>();
        int unsupported = 0;
        foreach (FbxNode node in file.Scene.Children(layers[0]).Where(child => child.Name == "AnimationCurveNode"))
        {
            long id = FbxScene.AsLong(node.Properties[0])!.Value;
            (FbxNode? owner, string? property) = Owner(id);
            FbxModel? model = owner is null ? null : file.Models.FirstOrDefault(candidate => candidate.Node == owner);
            if (model is not null && property is "Lcl Translation" or "Lcl Rotation" or "Lcl Scaling")
                curveNodes.Add((node, id, model, property!, null));
            else if (owner is { Name: "Deformer" } && property == "DeformPercent")
                curveNodes.Add((node, id, null, property, owner));
            else
                unsupported++;
        }
        ledger.Add(FbxSceneFile.UnsupportedCurveNodes, unsupported);
        double earliest = 0;
        var curves = new Dictionary<long, Curve?[]>();
        foreach ((FbxNode node, long id, _, string property, _) in curveNodes)
        {
            Curve?[] components = property == "DeformPercent" ? [Component(id, "d|DeformPercent", false), null, null] : [Component(id, "d|X", true), Component(id, "d|Y", true), Component(id, "d|Z", true)];
            curves[id] = components;
            foreach (Curve? curve in components.Where(c => c is not null))
                if (curve!.Ticks.Length > 0)
                    earliest = Math.Min(earliest, curve.Ticks[0] / KTimeTicksPerSecond);
        }
        double shift = 0;
        if (earliest < 0)
        {
            ledger.Add(FbxSceneFile.NegativeKeyTimes);
            shift = -earliest;
        }
        var perModel = new Dictionary<FbxModel, Dictionary<string, (FbxNode Node, Curve?[] Components)>>();
        foreach ((FbxNode node, long id, FbxModel? model, string property, FbxNode? channel) in curveNodes)
        {
            if (model is null)
            {
                AddBlendShape(node, channel!, curves[id], shift);
                continue;
            }
            if (!perModel.TryGetValue(model, out Dictionary<string, (FbxNode, Curve?[])>? properties))
                perModel[model] = properties = [];
            properties[property] = (node, curves[id]);
        }
        foreach ((FbxModel model, Dictionary<string, (FbxNode Node, Curve?[] Components)> properties) in perModel)
            AddModel(model, properties, shift);
        if (cubicKeys > 0)
            ledger.Add(FbxSceneFile.CubicTangents, cubicKeys);
        IReadOnlyList<ConversionLoss> losses = ledger.RequireAllowed();
        if (tracks.Count == 0)
            throw new InvalidDataException($"Animation stack '{FbxScene.ObjectName(stack)}' has no curve this conversion can hold.");
        var animation = new Animation { Name = FbxScene.ObjectName(stack) };
        animation.Tracks.AddRange(tracks);
        animation.GlobalDuration = animation.MaxTrackDuration;
        if (shift > 0)
            warnings.Add($"Keys start at {-shift:0.######} seconds; every time is moved later by {shift:0.######} so the first is 0, as the engine's import does.");
        if (cubicKeys > 0)
            warnings.Add($"{cubicKeys} cubic key{(cubicKeys == 1 ? "" : "s")} play as linear: the FBX tangent modes are not evaluated here.");
        return new FbxAnimationConversion(animation, targets, losses, warnings);
    }

    private FbxNode SelectStack()
    {
        FbxNode[] stacks = [.. file.Scene.Objects.Where(node => node.Name == "AnimationStack")];
        if (stacks.Length == 0)
            throw new InvalidDataException("The file has no animation stack.");
        if (options.StackIndex is int index)
            return index >= 0 && index < stacks.Length ? stacks[index] : throw new ArgumentException($"Stack {index} does not exist; the file has {stacks.Length}.");
        if (options.StackName is string name)
        {
            FbxNode[] matches = [.. stacks.Where(stack => FbxScene.ObjectName(stack) == name)];
            return matches.Length == 1 ? matches[0] : throw new ArgumentException($"{matches.Length} animation stacks are named '{name}'.");
        }
        return stacks.Length == 1 ? stacks[0] : throw new ArgumentException($"The file has {stacks.Length} animation stacks ({string.Join(", ", stacks.Select(stack => $"'{FbxScene.ObjectName(stack)}'"))}); choose one by index or name.");
    }

    // The object a curve node animates and the property of it, from the node's own OP connection.
    private (FbxNode? Owner, string? Property) Owner(long curveNodeId)
    {
        foreach (FbxNode connection in file.Document.Node("Connections")?.Children ?? [])
        {
            if (connection.Name != "C" || connection.Properties.Count < 4 || FbxScene.Text(connection.Properties[0]) != "OP" || FbxScene.AsLong(connection.Properties[1]) != curveNodeId)
                continue;
            long owner = FbxScene.AsLong(connection.Properties[2])!.Value;
            return (file.Scene.Find(owner), FbxScene.Text(connection.Properties[3]));
        }
        return (null, null);
    }

    private Curve? Component(long curveNodeId, string component, bool transform)
    {
        foreach (FbxNode connection in file.Document.Node("Connections")?.Children ?? [])
        {
            if (connection.Name != "C" || connection.Properties.Count < 4 || FbxScene.Text(connection.Properties[0]) != "OP" || FbxScene.AsLong(connection.Properties[2]) != curveNodeId || FbxScene.Text(connection.Properties[3]) != component)
                continue;
            FbxNode? node = file.Scene.Find(FbxScene.AsLong(connection.Properties[1])!.Value);
            if (node is { Name: "AnimationCurve" })
                return ReadCurve(node, transform);
        }
        return null;
    }

    private Curve ReadCurve(FbxNode node, bool transform)
    {
        long[] ticks = node.Child("KeyTime")?.Properties[0].Value switch
        {
            long[] listed => listed,
            int[] listed => [.. listed.Select(value => (long)value)],
            null => [],
            _ => throw new InvalidDataException("KeyTime is not an integer array."),
        };
        double[] values = FbxScene.Doubles(node.Child("KeyValueFloat"), "KeyValueFloat") ?? [];
        if (ticks.Length != values.Length)
            throw new InvalidDataException($"Curve '{FbxScene.ObjectName(node)}' has {ticks.Length} times and {values.Length} values.");
        for (int index = 0; transform && index < values.Length; index++)
            FbxSceneReader.RequireUsable([values[index]], $"Curve '{FbxScene.ObjectName(node)}' key {index}");
        for (int index = 1; index < ticks.Length; index++)
            if (ticks[index] < ticks[index - 1])
                throw new InvalidDataException($"Curve '{FbxScene.ObjectName(node)}' has key times that go backwards.");
        int[] flags = FbxScene.Ints(node.Child("KeyAttrFlags"), "KeyAttrFlags") ?? [];
        int[] refCounts = FbxScene.Ints(node.Child("KeyAttrRefCount"), "KeyAttrRefCount") ?? [];
        var interpolations = new KeyframeInterpolation[ticks.Length];
        int key = 0;
        for (int group = 0; group < refCounts.Length && key < ticks.Length; group++)
        {
            int flag = group < flags.Length ? flags[group] : LinearInterpolation;
            for (int shared = 0; shared < refCounts[group] && key < ticks.Length; shared++, key++)
                interpolations[key] = Interpolation(flag, ref cubicKeys);
        }
        if (key < ticks.Length)
            throw new InvalidDataException($"Curve '{FbxScene.ObjectName(node)}' describes the interpolation of {key} of its {ticks.Length} keys.");
        return new Curve(ticks, values, interpolations);
    }

    private static KeyframeInterpolation Interpolation(int flag, ref int cubic)
    {
        if ((flag & ConstantInterpolation) != 0)
            return KeyframeInterpolation.Hold;
        if ((flag & LinearInterpolation) != 0)
            return KeyframeInterpolation.Linear;
        if ((flag & CubicInterpolation) != 0)
        {
            cubic++;
            return KeyframeInterpolation.Linear;
        }
        throw new InvalidDataException($"Key attribute flags 0x{flag:x} name no interpolation.");
    }

    private static double Evaluate(Curve curve, long tick, double fallback)
    {
        if (curve.Ticks.Length == 0)
            return fallback;
        int upper = Array.BinarySearch(curve.Ticks, tick);
        if (upper >= 0)
        {
            while (upper + 1 < curve.Ticks.Length && curve.Ticks[upper + 1] == tick)
                upper++;
            return curve.Values[upper];
        }
        upper = ~upper;
        if (upper == 0)
            return curve.Values[0];
        if (upper == curve.Ticks.Length)
            return curve.Values[^1];
        int lower = upper - 1;
        if (curve.Interpolations[lower] == KeyframeInterpolation.Hold)
            return curve.Values[lower];
        double along = (double)(tick - curve.Ticks[lower]) / (curve.Ticks[upper] - curve.Ticks[lower]);
        return curve.Values[lower] + (curve.Values[upper] - curve.Values[lower]) * along;
    }

    private (long[] Ticks, KeyframeInterpolation[] Interpolations, int Mixed) Union(Curve?[] components)
    {
        long[] ticks = [.. components.Where(curve => curve is not null).SelectMany(curve => curve!.Ticks).Distinct().Order()];
        var interpolations = new KeyframeInterpolation[ticks.Length];
        int mixed = 0;
        for (int index = 0; index < ticks.Length; index++)
        {
            KeyframeInterpolation[] used = [.. components.Where(curve => curve is not null && curve.Ticks.Length > 0).Select(curve => InterpolationAfter(curve!, ticks[index]))];
            interpolations[index] = used.Length == 0 ? KeyframeInterpolation.Linear : used[0];
            if (index + 1 < ticks.Length && used.Distinct().Count() > 1)
                mixed++;
        }
        return (ticks, interpolations, mixed);
    }

    private static KeyframeInterpolation InterpolationAfter(Curve curve, long tick)
    {
        int position = Array.BinarySearch(curve.Ticks, tick);
        if (position < 0)
            position = Math.Max(0, ~position - 1);
        else
            while (position + 1 < curve.Ticks.Length && curve.Ticks[position + 1] == tick)
                position++;
        return curve.Interpolations[position];
    }

    private static double[] StaticValue(FbxModel model, string property) => property switch
    {
        "Lcl Translation" => model.Transform.Translation,
        "Lcl Rotation" => model.Transform.Rotation,
        _ => model.Transform.Scaling,
    };

    private static double[] DefaultsOf(FbxNode curveNode, FbxModel model, string property)
    {
        IReadOnlyDictionary<string, FbxPropertyValue> own = FbxSceneReader.Properties(curveNode);
        double[] fallback = StaticValue(model, property);
        return FbxSceneReader.RequireUsable(
            [.. "XYZ".Select((axis, index) => own.TryGetValue($"d|{axis}", out FbxPropertyValue? value) ? value.Number() : fallback[index])],
            $"The '{property}' default of model '{model.Name}'");
    }

    private static FbxTransformProperties With(FbxTransformProperties transform, double[] translation, double[] rotation, double[] scaling) =>
        transform with { Translation = translation, Rotation = rotation, Scaling = scaling };

    private static FbxEngineTransform EngineLocal(FbxTransformProperties transform, out bool sheared) => FbxTransforms.ToEngine(FbxTransforms.Local(transform), out sheared);

    // Each key is the model's whole local transform at a key time of any of its curves.
    private void AddModel(FbxModel model, Dictionary<string, (FbxNode Node, Curve?[] Components)> properties, double shift)
    {
        Curve?[] all = [.. properties.Values.SelectMany(entry => entry.Components)];
        if (all.All(curve => curve is null || curve.Ticks.Length == 0))
            return;
        (long[] ticks, KeyframeInterpolation[] interpolations, int mixed) = Union(all);
        ledger.Add(FbxSceneFile.MixedInterpolation, mixed);
        double[][] ValuesAt(string property, long tick)
        {
            if (!properties.TryGetValue(property, out var entry))
                return [StaticValue(model, property)];
            double[] defaults = DefaultsOf(entry.Node, model, property);
            return [[.. Enumerable.Range(0, 3).Select(axis => Evaluate(entry.Components[axis] ?? Empty, ticks.Length == 0 ? 0 : tick, defaults[axis]))]];
        }
        FbxTransformProperties[] sampled = [.. ticks.Select(tick => With(model.Transform, ValuesAt("Lcl Translation", tick)[0], ValuesAt("Lcl Rotation", tick)[0], ValuesAt("Lcl Scaling", tick)[0]))];
        FbxEngineTransform[] keys = new FbxEngineTransform[ticks.Length];
        int sheared = 0;
        for (int index = 0; index < keys.Length; index++)
        {
            keys[index] = EngineLocal(sampled[index], out bool keySheared);
            if (keySheared)
                sheared++;
        }
        ledger.Add(FbxSceneFile.ShearedKeys, sheared);
        FloatQ[] rotations = [.. keys.Select(key => key.Rotation)];
        ContinueHemisphere(rotations);
        for (int index = 0; index < keys.Length; index++)
            keys[index] = keys[index] with { Rotation = rotations[index] };
        float[] times = [.. ticks.Select(tick => (float)(tick / KTimeTicksPerSecond + shift))];
        FbxTransformProperties rest = model.Transform;
        bool coupled = new[] { rest.RotationOffset, rest.RotationPivot, rest.ScalingOffset, rest.ScalingPivot }.Any(vector => vector.Any(value => value != 0));
        bool rotationAnimated = properties.ContainsKey("Lcl Rotation"), scaleAnimated = properties.ContainsKey("Lcl Scaling");
        if (properties.ContainsKey("Lcl Translation") || (coupled && (rotationAnimated || scaleAnimated)))
        {
            var track = new CurveTrack<Float3> { Node = model.Name, Property = GltfToAnimation.PositionProperty };
            for (int index = 0; index < keys.Length; index++)
                track.Keyframes.Add(new Keyframe<Float3>(times[index], keys[index].Position));
            Share(track, interpolations);
            Add(track, model, FbxAnimationProperty.Translation);
        }
        if (rotationAnimated)
        {
            var track = new CurveTrack<FloatQ> { Node = model.Name, Property = GltfToAnimation.RotationProperty };
            for (int index = 0; index < keys.Length; index++)
                track.Keyframes.Add(new Keyframe<FloatQ>(times[index], keys[index].Rotation));
            Share(track, interpolations);
            Add(track, model, FbxAnimationProperty.Rotation);
        }
        if (scaleAnimated)
        {
            var track = new CurveTrack<Float3> { Node = model.Name, Property = GltfToAnimation.ScaleProperty };
            for (int index = 0; index < keys.Length; index++)
                track.Keyframes.Add(new Keyframe<Float3>(times[index], keys[index].Scale));
            Share(track, interpolations);
            Add(track, model, FbxAnimationProperty.Scale);
        }
        CountBetweenKeyMotion(model, properties, ticks, interpolations, keys);
    }

    private static readonly Curve Empty = new([], [], []);

    private static void Share<T>(CurveTrack<T> track, KeyframeInterpolation[] interpolations)
    {
        if (interpolations.Length == 0)
            return;
        track.SharedInterpolation = interpolations[0];
        if (interpolations.Any(interpolation => interpolation != interpolations[0]))
            track.Interpolations = [.. interpolations];
    }

    private static void ContinueHemisphere(FloatQ[] rotations)
    {
        for (int index = 1; index < rotations.Length; index++)
        {
            FloatQ before = rotations[index - 1], now = rotations[index];
            if (before.X * now.X + before.Y * now.Y + before.Z * now.Z + before.W * now.W < 0)
                rotations[index] = new FloatQ(-now.X, -now.Y, -now.Z, -now.W);
        }
    }

    // Euler and pivot curves can part from the engine's lerp and nlerp between two keys.
    private void CountBetweenKeyMotion(FbxModel model, Dictionary<string, (FbxNode Node, Curve?[] Components)> properties, long[] ticks, KeyframeInterpolation[] interpolations, FbxEngineTransform[] keys)
    {
        int segments = 0;
        for (int index = 0; index + 1 < keys.Length; index++)
        {
            if (interpolations[index] != KeyframeInterpolation.Linear)
                continue;
            bool differs = false;
            for (int sample = 1; sample < BetweenKeySamples && !differs; sample++)
            {
                double along = (double)sample / BetweenKeySamples;
                long tick = ticks[index] + (long)((ticks[index + 1] - ticks[index]) * along);
                double[] Blend(string property)
                {
                    double[] from = AtKey(property, ticks[index]), to = AtKey(property, ticks[index + 1]);
                    return [.. from.Select((value, axis) => value + (to[axis] - value) * along)];
                }
                double[] AtKey(string property, long at)
                {
                    if (!properties.TryGetValue(property, out var entry))
                        return StaticValue(model, property);
                    double[] defaults = DefaultsOf(entry.Node, model, property);
                    return [.. Enumerable.Range(0, 3).Select(axis => Evaluate(entry.Components[axis] ?? Empty, at, defaults[axis]))];
                }
                FbxEngineTransform truth = EngineLocal(With(model.Transform, Blend("Lcl Translation"), Blend("Lcl Rotation"), Blend("Lcl Scaling")), out _);
                differs = PlaysDifferently(keys[index], keys[index + 1], along, truth);
            }
            if (differs)
                segments++;
        }
        ledger.Add(FbxSceneFile.BetweenKeyMotion, segments);
    }

    private static bool PlaysDifferently(FbxEngineTransform from, FbxEngineTransform to, double along, FbxEngineTransform truth)
    {
        double Lerp(float a, float b) => a + (b - a) * along;
        double[] played = [Lerp(from.Position.X, to.Position.X), Lerp(from.Position.Y, to.Position.Y), Lerp(from.Position.Z, to.Position.Z)];
        double[] expected = [truth.Position.X, truth.Position.Y, truth.Position.Z];
        double[] playedScale = [Lerp(from.Scale.X, to.Scale.X), Lerp(from.Scale.Y, to.Scale.Y), Lerp(from.Scale.Z, to.Scale.Z)];
        double[] expectedScale = [truth.Scale.X, truth.Scale.Y, truth.Scale.Z];
        if (Enumerable.Range(0, 3).Any(axis => Math.Abs(played[axis] - expected[axis]) > ValueNoise * (1 + Math.Abs(expected[axis])) || Math.Abs(playedScale[axis] - expectedScale[axis]) > ValueNoise * (1 + Math.Abs(expectedScale[axis]))))
            return true;
        FloatQ a = from.Rotation, b = to.Rotation;
        double sign = a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W < 0 ? -1 : 1;
        double x = Lerp(a.X, (float)(sign * b.X)), y = Lerp(a.Y, (float)(sign * b.Y)), z = Lerp(a.Z, (float)(sign * b.Z)), w = Lerp(a.W, (float)(sign * b.W));
        double norm = Math.Sqrt(x * x + y * y + z * z + w * w);
        FloatQ q = truth.Rotation;
        double dot = Math.Min(1.0, Math.Abs((x * q.X + y * q.Y + z * q.Z + w * q.W) / norm));
        return 2 * Math.Acos(dot) > GltfToAnimation.NlerpNoiseRadians * 10;
    }

    private void AddBlendShape(FbxNode curveNode, FbxNode channel, Curve?[] components, double shift)
    {
        Curve? curve = components[0];
        if (curve is null || curve.Ticks.Length == 0)
            return;
        FbxNode? deformer = file.Scene.Objects.FirstOrDefault(node => node.Name == "Deformer" && FbxScene.Kind(node) == "BlendShape" && file.Scene.Children(node).Contains(channel));
        FbxNode? geometry = deformer is null ? null : file.Scene.Objects.FirstOrDefault(node => node.Name == "Geometry" && file.Scene.Children(node).Contains(deformer));
        FbxModel model = geometry is null ? throw new InvalidDataException($"Blendshape channel '{FbxScene.ObjectName(channel)}' belongs to no mesh.")
            : file.Models.First(candidate => candidate.Geometry?.Id == FbxScene.AsLong(geometry.Properties[0]));
        int index = file.Scene.Children(deformer!).Where(child => child.Name == "Deformer" && FbxScene.Kind(child) == "BlendShapeChannel").ToList().IndexOf(channel);
        var track = new CurveTrack<float> { Node = model.Name, Property = GltfToAnimation.BlendShapePropertyPrefix + index.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        var interpolations = new KeyframeInterpolation[curve.Ticks.Length];
        for (int key = 0; key < curve.Ticks.Length; key++)
        {
            interpolations[key] = curve.Interpolations[key];
            track.Keyframes.Add(new Keyframe<float>((float)(curve.Ticks[key] / KTimeTicksPerSecond + shift), (float)(curve.Values[key] / 100.0)));
        }
        Share(track, interpolations);
        targets.Add(new FbxAnimationTarget(tracks.Count, model, FbxAnimationProperty.BlendShape, index, FbxScene.ObjectName(channel)));
        tracks.Add(track);
    }

    private void Add(AnimationTrack track, FbxModel model, FbxAnimationProperty property)
    {
        targets.Add(new FbxAnimationTarget(tracks.Count, model, property, null, null));
        tracks.Add(track);
    }
}
