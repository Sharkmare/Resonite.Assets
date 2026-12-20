using Resonite.Assets.Animations;
using Resonite.Assets.Compression;
using Resonite.Assets.Conversion;
using Resonite.Assets.Gltf;
using Resonite.Assets.Tests.Fixtures;
using Resonite.Assets.Values;

namespace Resonite.Assets.Tests;

public class GltfAnimationTests
{
    private static GltfAnimationConversion Converted(string name, string[]? allow = null, int? animation = null)
    {
        GltfAnimationCase animationCase = GltfAnimationFixtureCatalog.Cases.Single(candidate => candidate.Name == name);
        using GltfFile file = GltfFile.Read(new MemoryStream(animationCase.Build().Glb()), baseDirectory: null);
        return GltfToAnimation.Convert(file, new GltfAnimationOptions { AllowedLosses = allow ?? animationCase.AllowedLosses, AnimationIndex = animation });
    }

    private static CurveTrack<T> Curve<T>(GltfAnimationConversion conversion, int track) => (CurveTrack<T>)conversion.Animation.Tracks[track];

    private static void AssertKeys<T>(CurveTrack<T> track, string node, string property, KeyframeInterpolation interpolation, (float Time, T Value)[] expected)
    {
        Assert.Equal(node, track.Node);
        Assert.Equal(property, track.Property);
        Assert.Equal(interpolation, track.SharedInterpolation);
        Assert.Null(track.Interpolations);
        Assert.Equal(expected.Select(key => new Keyframe<T>(key.Time, key.Value)), track.Keyframes);
    }

    // Translation x is negated and rotation y and z are, as GltfToMesh mirrors a vertex.
    [Fact]
    public void Linear_translation_and_scale_keep_every_key_and_the_mirror_negates_only_x()
    {
        GltfAnimationConversion conversion = Converted("transforms_linear");

        Assert.Equal("Wave", conversion.Animation.Name);
        Assert.Equal(2f, conversion.Animation.GlobalDuration);
        Assert.Equal(3, conversion.Animation.Tracks.Count);
        AssertKeys(Curve<Float3>(conversion, 0), "Arm", "Position", KeyframeInterpolation.Linear,
            [(0f, new Float3(-1, 2, 3)), (0.5f, new Float3(-2, 4, 6)), (1f, new Float3(-3, 0, -3))]);
        AssertKeys(Curve<Float3>(conversion, 1), "Arm", "Scale", KeyframeInterpolation.Linear,
            [(0f, new Float3(1, 1, 1)), (0.5f, new Float3(2, 2, 2)), (1f, new Float3(1, 1, 1))]);
        Assert.Empty(conversion.Losses);
        Assert.Empty(conversion.Warnings);
    }

    [Fact]
    public void A_step_channel_holds_each_key_and_an_unnamed_node_is_named_by_its_place()
    {
        GltfAnimationConversion conversion = Converted("transforms_linear");

        AssertKeys(Curve<FloatQ>(conversion, 2), "nodes[1]", "Rotation", KeyframeInterpolation.Hold,
            [(0f, new FloatQ(0, 0, 0, 1)), (2f, new FloatQ(1, 0, 0, 0))]);
        Assert.Equal(
            [new GltfAnimationTarget(0, 0, "Arm", GltfAnimationPath.Translation, null, null),
             new GltfAnimationTarget(1, 0, "Arm", GltfAnimationPath.Scale, null, null),
             new GltfAnimationTarget(2, 1, "nodes[1]", GltfAnimationPath.Rotation, null, null)],
            conversion.Targets);
    }

    // Step 3, so a third is 1 and the control points are v + b and v - a in glTF space, then mirrored.
    [Fact]
    public void A_cubic_spline_becomes_bezier_control_points_with_the_tangents_mirrored()
    {
        GltfAnimationConversion conversion = Converted("step_and_cubic");

        CurveTrack<Float3> spline = Curve<Float3>(conversion, 0);
        AssertKeys(spline, "Spline", "Position", KeyframeInterpolation.CubicBezier,
            [(0f, new Float3(0, 0, 0)), (3f, new Float3(-3, 6, 9)), (6f, new Float3(-6, 0, 0))]);
        Assert.Equal(
            [new Tangents<Float3>(new Float3(0, 0, 0), new Float3(-1, 2, 3)),
             new Tangents<Float3>(new Float3(-1, 4, 7), new Float3(-3, 6, 6)),
             new Tangents<Float3>(new Float3(-5, 0, 0), new Float3(-6, 0, 0))],
            spline.Tangents!);
    }

    [Fact]
    public void A_cubic_rotation_mirrors_y_and_z_in_its_values_and_control_points()
    {
        GltfAnimationConversion conversion = Converted("step_and_cubic");

        CurveTrack<FloatQ> turn = Curve<FloatQ>(conversion, 1);
        AssertKeys(turn, "Spline", "Rotation", KeyframeInterpolation.CubicBezier,
            [(0f, new FloatQ(0, 0, 0, 1)), (3f, new FloatQ(1, 0, 0, 0))]);
        Assert.Equal(
            [new Tangents<FloatQ>(new FloatQ(0, 0, 0, 1), new FloatQ(3, 0, 0, 1)),
             new Tangents<FloatQ>(new FloatQ(1, 3, 0, 0), new FloatQ(1, 0, 0, 0))],
            turn.Tangents!);
        AssertKeys(Curve<Float3>(conversion, 2), "Stepper", "Position", KeyframeInterpolation.Hold,
            [(0f, new Float3(0, 0, 0)), (1f, new Float3(-1, 0, 0)), (2f, new Float3(-1, 1, 0))]);
        Assert.Equal(6f, conversion.Animation.GlobalDuration);
    }

    [Fact]
    public void Each_morph_target_is_a_float_track_named_by_index_and_bound_by_name()
    {
        GltfAnimationConversion conversion = Converted("morph_weights");

        Assert.Equal(4, conversion.Animation.Tracks.Count);
        AssertKeys(Curve<float>(conversion, 0), "Face", "BlendShape/0", KeyframeInterpolation.Linear, [(0f, 0f), (2f, 1f)]);
        AssertKeys(Curve<float>(conversion, 1), "Face", "BlendShape/1", KeyframeInterpolation.Linear, [(0f, 1f), (2f, 0.5f)]);
        Assert.Equal(
            [new GltfAnimationTarget(0, 0, "Face", GltfAnimationPath.Weights, 0, "Smile"),
             new GltfAnimationTarget(1, 0, "Face", GltfAnimationPath.Weights, 1, "Blink"),
             new GltfAnimationTarget(2, 1, "Face Cubic", GltfAnimationPath.Weights, 0, "Smile"),
             new GltfAnimationTarget(3, 1, "Face Cubic", GltfAnimationPath.Weights, 1, "Blink")],
            conversion.Targets);
    }

    [Fact]
    public void Cubic_weights_read_the_in_tangents_values_and_out_tangents_as_blocks_per_key()
    {
        GltfAnimationConversion conversion = Converted("morph_weights");

        CurveTrack<float> smile = Curve<float>(conversion, 2);
        AssertKeys(smile, "Face Cubic", "BlendShape/0", KeyframeInterpolation.CubicBezier, [(0f, 0f), (3f, 1f)]);
        Assert.Equal([new Tangents<float>(0f, 3f), new Tangents<float>(-2f, 1f)], smile.Tangents!);
        CurveTrack<float> blink = Curve<float>(conversion, 3);
        Assert.Equal([new Tangents<float>(0f, 6f), new Tangents<float>(0.5f, 0.5f)], blink.Tangents!);
    }

    // The engine's Bezier and glTF's Hermite curve agree at every sampled time.
    [Fact]
    public void The_bezier_the_engine_evaluates_is_the_hermite_curve_glTF_defines()
    {
        GltfAnimationConversion conversion = Converted("step_and_cubic");
        CurveTrack<Float3> spline = Curve<Float3>(conversion, 0);
        // The fixture's glTF values and tangents, mirrored in x further down.
        float[] times = [0, 3, 6];
        float[][] values = [[0, 0, 0], [3, 6, 9], [6, 0, 0]];
        float[][] incoming = [[9, 9, 9], [2, 2, 2], [1, 0, 0]];
        float[][] outgoing = [[1, 2, 3], [0, 0, -3], [9, 9, 9]];
        for (int segment = 0; segment < 2; segment++)
        {
            float span = times[segment + 1] - times[segment];
            for (int sample = 0; sample <= 8; sample++)
            {
                float fraction = sample / 8f;
                float[] hermite = new float[3];
                for (int axis = 0; axis < 3; axis++)
                {
                    float t2 = fraction * fraction, t3 = t2 * fraction;
                    hermite[axis] = (2 * t3 - 3 * t2 + 1) * values[segment][axis] + (t3 - 2 * t2 + fraction) * span * outgoing[segment][axis]
                        + (-2 * t3 + 3 * t2) * values[segment + 1][axis] + (t3 - t2) * span * incoming[segment + 1][axis];
                }
                Float3 from = spline.Keyframes[segment].Value, to = spline.Keyframes[segment + 1].Value;
                Float3 p1 = spline.Tangents![segment].Right, p2 = spline.Tangents![segment + 1].Left;
                float u = 1 - fraction;
                float x = u * u * u * from.X + 3 * u * u * fraction * p1.X + 3 * u * fraction * fraction * p2.X + fraction * fraction * fraction * to.X;
                float y = u * u * u * from.Y + 3 * u * u * fraction * p1.Y + 3 * u * fraction * fraction * p2.Y + fraction * fraction * fraction * to.Y;
                float z = u * u * u * from.Z + 3 * u * u * fraction * p1.Z + 3 * u * fraction * fraction * p2.Z + fraction * fraction * fraction * to.Z;
                Assert.Equal(-hermite[0], x, 4);
                Assert.Equal(hermite[1], y, 4);
                Assert.Equal(hermite[2], z, 4);
            }
        }
    }

    [Fact]
    public void Losses_are_counted_and_refused_unless_allowed()
    {
        var refused = Assert.Throws<LossRefusedException>(() => Converted("lossy", allow: []));

        Assert.Equal(
            [new ConversionLoss(GltfToAnimation.AnimationPointerChannels, 1), new ConversionLoss(GltfToAnimation.ChannelsWithoutNode, 1), new ConversionLoss(GltfToAnimation.RotationLinearNlerp, 1)],
            refused.Losses);
    }

    [Fact]
    public void A_linear_rotation_keeps_the_short_way_and_reports_the_nlerp_difference()
    {
        GltfAnimationConversion conversion = Converted("lossy");

        AssertKeys(Curve<FloatQ>(conversion, 0), "Dial", "Rotation", KeyframeInterpolation.Linear,
            [(0f, new FloatQ(0, 0, 0, 1)), (1f, new FloatQ(0.5f, -0.5f, -0.5f, 0.5f)), (2f, new FloatQ(0.5f, -0.5f, -0.5f, 0.5f))]);
        Assert.Single(conversion.Animation.Tracks);
        Assert.Equal(2, conversion.Warnings.Count);
        Assert.Contains("1 rotation key has its sign flipped", conversion.Warnings[0]);
        Assert.Contains("nlerp", conversion.Warnings[1]);
    }

    // Subdivided, the engine's nlerp between every pair of keys follows glTF's slerp.
    [Fact]
    public void Subdivided_linear_rotations_keep_the_files_keys_and_follow_slerp_between_them()
    {
        using GltfFile file = GltfFile.Read(new MemoryStream(GltfAnimationFixtureCatalog.Lossy().Glb()), baseDirectory: null);
        GltfAnimationConversion conversion = GltfToAnimation.Convert(file, new GltfAnimationOptions
        {
            AllowedLosses = [GltfToAnimation.AnimationPointerChannels, GltfToAnimation.ChannelsWithoutNode],
            SubdivideLinearRotations = true,
        });

        Assert.DoesNotContain(conversion.Losses, loss => loss.Name == GltfToAnimation.RotationLinearNlerp);
        List<Keyframe<FloatQ>> keys = Curve<FloatQ>(conversion, 0).Keyframes;
        var start = new FloatQ(0, 0, 0, 1);
        var turned = new FloatQ(0.5f, -0.5f, -0.5f, 0.5f);
        Assert.Equal(new Keyframe<FloatQ>(0f, start), keys[0]);
        Assert.Equal(new Keyframe<FloatQ>(1f, turned), keys[^2]);
        Assert.Equal(new Keyframe<FloatQ>(2f, turned), keys[^1]);

        int added = keys.Count - 3;
        double arc = Math.Acos(0.5);
        Assert.Equal(added + 1, GltfToAnimation.PartsWithin(arc, GltfToAnimation.NlerpNoiseRadians / 2));
        Assert.True(GltfToAnimation.NlerpDeviationRadians(start, Reference(start, turned, 1f / added)) > GltfToAnimation.NlerpNoiseRadians / 2);
        for (int index = 1; index <= added; index++)
        {
            Assert.InRange(keys[index].Time, keys[index - 1].Time + 1e-6f, 1f - 1e-6f);
            FloatQ expected = Reference(start, turned, keys[index].Time);
            FloatQ actual = keys[index].Value;
            double largestGap = new[] { actual.X - expected.X, actual.Y - expected.Y, actual.Z - expected.Z, actual.W - expected.W }.Max(Math.Abs);
            Assert.True(largestGap < 1e-5, $"key {index} at {keys[index].Time} is {actual}, slerp gives {expected}");
        }
        for (int index = 0; index + 1 < keys.Count; index++)
            Assert.True(GltfToAnimation.NlerpDeviationRadians(keys[index].Value, keys[index + 1].Value) <= GltfToAnimation.NlerpNoiseRadians);
        Assert.Equal(added, conversion.AddedRotationKeys);
        Assert.Contains($"{added} slerp keys were added", string.Join("\n", conversion.Warnings));
        Assert.DoesNotContain(conversion.Warnings, warning => warning.Contains("paths part by", StringComparison.Ordinal));

        static FloatQ Reference(FloatQ from, FloatQ to, float along)
        {
            System.Numerics.Quaternion slerp = System.Numerics.Quaternion.Slerp(new(from.X, from.Y, from.Z, from.W), new(to.X, to.Y, to.Z, to.W), along);
            return new FloatQ(slerp.X, slerp.Y, slerp.Z, slerp.W);
        }
    }

    [Fact]
    public void Without_subdivision_the_nlerp_loss_still_refuses()
    {
        using GltfFile file = GltfFile.Read(new MemoryStream(GltfAnimationFixtureCatalog.Lossy().Glb()), baseDirectory: null);
        var refused = Assert.Throws<LossRefusedException>(() => GltfToAnimation.Convert(file, new GltfAnimationOptions
        {
            AllowedLosses = [GltfToAnimation.AnimationPointerChannels, GltfToAnimation.ChannelsWithoutNode],
        }));
        Assert.Contains(refused.Losses, loss => loss.Name == GltfToAnimation.RotationLinearNlerp);
    }

    [Fact]
    public void The_nlerp_deviation_is_zero_for_equal_rotations_and_grows_with_the_angle()
    {
        var identity = new FloatQ(0, 0, 0, 1);
        FloatQ Turned(double degrees) => new(0, (float)Math.Sin(degrees * Math.PI / 360), 0, (float)Math.Cos(degrees * Math.PI / 360));

        Assert.Equal(0, GltfToAnimation.NlerpDeviationRadians(identity, identity), 12);
        double small = GltfToAnimation.NlerpDeviationRadians(identity, Turned(10));
        double wide = GltfToAnimation.NlerpDeviationRadians(identity, Turned(120));
        Assert.True(small < 1e-3);
        Assert.True(wide > 20 * small);
    }

    [Fact]
    public void The_converted_animation_is_an_animx_that_reads_back_the_same()
    {
        GltfAnimationConversion conversion = Converted("step_and_cubic");

        byte[] written = AnimXFormat.ToArray(conversion.Animation, AssetEncoding.Plain);
        Animation read = AnimXFormat.Read(new MemoryStream(written));

        Assert.Equal(conversion.Animation.Tracks.Count, read.Tracks.Count);
        Assert.Equal(written, AnimXFormat.ToArray(read, AssetEncoding.Plain));
    }

    [Fact]
    public void A_file_with_several_animations_needs_a_choice()
    {
        TestGltf gltf = GltfAnimationFixtureCatalog.TransformsLinear();
        gltf.Add("animations", new System.Text.Json.Nodes.JsonObject { ["name"] = "Second", ["channels"] = gltf.Array("animations")[0]!["channels"]!.DeepClone(), ["samplers"] = gltf.Array("animations")[0]!["samplers"]!.DeepClone() });
        using GltfFile file = GltfFile.Read(new MemoryStream(gltf.Glb()), baseDirectory: null);

        Assert.Throws<ArgumentException>(() => GltfToAnimation.Convert(file));
        Assert.Equal("Second", GltfToAnimation.Convert(file, new GltfAnimationOptions { AnimationName = "Second" }).Animation.Name);
        Assert.Equal("Wave", GltfToAnimation.Convert(file, new GltfAnimationOptions { AnimationIndex = 0 }).Animation.Name);
        Assert.Contains("converted alone", GltfToAnimation.Convert(file, new GltfAnimationOptions { AnimationIndex = 0 }).Warnings.Single());
    }

    public static TheoryData<string> BrokenAnimations() => ["negative_time", "decreasing_time", "short_output", "unknown_interpolation", "unknown_path", "weights_without_mesh", "weights_count", "cubic_one_key", "missing_sampler", "no_animation"];

    [Theory]
    [MemberData(nameof(BrokenAnimations))]
    public void A_broken_animation_is_refused_as_invalid_data_or_a_bad_argument(string name)
    {
        byte[] glb = Broken(name).Glb();
        using GltfFile file = GltfFile.Read(new MemoryStream(glb), baseDirectory: null);

        Assert.Throws<InvalidDataException>(() => GltfToAnimation.Convert(file));
    }

    private static TestGltf Broken(string name)
    {
        TestGltf gltf = GltfAnimationFixtureCatalog.TransformsLinear();
        var animation = (System.Text.Json.Nodes.JsonObject)gltf.Array("animations")[0]!;
        switch (name)
        {
            case "negative_time": ReplaceSamplerInput(animation, 0, gltf.Floats([-1, 0.5f, 1], "SCALAR")); break;
            case "decreasing_time": ReplaceSamplerInput(animation, 0, gltf.Floats([0, 1, 0.5f], "SCALAR")); break;
            case "short_output": ReplaceSamplerOutput(animation, 0, gltf.Floats([1, 2, 3, 2, 4, 6], "VEC3")); break;
            case "unknown_interpolation": animation["samplers"]![0]!["interpolation"] = "BEZIER"; break;
            case "unknown_path": animation["channels"]![0]!["target"]!["path"] = "color"; break;
            case "weights_without_mesh": animation["channels"]![0]!["target"]!["path"] = "weights"; break;
            case "weights_count": return WithMorphWeights();
            case "cubic_one_key": ReplaceSamplerInput(animation, 0, gltf.Floats([0], "SCALAR")); animation["samplers"]![0]!["interpolation"] = "CUBICSPLINE"; ReplaceSamplerOutput(animation, 0, gltf.Floats([0, 0, 0, 1, 1, 1, 2, 2, 2], "VEC3")); break;
            case "missing_sampler": animation["channels"]![0]!["sampler"] = 9; break;
            case "no_animation": gltf.Root.Remove("animations"); break;
        }
        return gltf;
    }

    private static void ReplaceSamplerInput(System.Text.Json.Nodes.JsonObject animation, int sampler, int accessor) => animation["samplers"]![sampler]!["input"] = accessor;

    private static void ReplaceSamplerOutput(System.Text.Json.Nodes.JsonObject animation, int sampler, int accessor) => animation["samplers"]![sampler]!["output"] = accessor;

    private static TestGltf WithMorphWeights()
    {
        TestGltf gltf = GltfAnimationFixtureCatalog.MorphWeights();
        var animation = (System.Text.Json.Nodes.JsonObject)gltf.Array("animations")[0]!;
        animation["samplers"]![0]!["output"] = gltf.Floats([0, 1, 1], "SCALAR");
        return gltf;
    }
}
