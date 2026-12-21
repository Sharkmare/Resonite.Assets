#if ENGINE
using Assimp;
using Resonite.Assets.Animations;
using Resonite.Assets.Fbx;
using Resonite.Assets.Values;

namespace Resonite.Assets.EngineTests;

/// <summary>The scene read of an FBX file against the engine's own import: node transforms and animation keys.</summary>
public class FbxSceneEngineTests
{
    private const float Tolerance = 1e-4f;
    private const string PivotChainMarker = "_$AssimpFbx$_";

    private static Scene Import(string name)
    {
        using var context = new AssimpContext { Scale = 1f };
        context.SetConfig(new Assimp.Configs.NormalSmoothingAngleConfig(66f));
        context.SetConfig(new Assimp.Configs.TangentSmoothingAngleConfig(10f));
        Scene scene = context.ImportFile(Fixtures.PathOf($"fbx/{name}"), GltfEngineTests.ImporterFlags);
        GltfEngineTests.PreprocessScene.Invoke(null, [scene]);
        return scene;
    }

    private static IEnumerable<Node> Nodes(Node node) => node.Children.SelectMany(Nodes).Prepend(node);

    // Assimp splits one model into a chain of nodes ending in the node named for it.
    private static double[] ModelMatrix(Node start, string model)
    {
        double[] matrix = Elements(start.Transform);
        Node current = start;
        while (current.Name != model)
        {
            current = current.Children.Single(child => child.Name == model || child.Name.StartsWith(model + PivotChainMarker, StringComparison.Ordinal));
            matrix = FbxTransforms.Multiply(matrix, Elements(current.Transform));
        }
        return matrix;
    }

    private static Node ChainStart(Scene scene, string model) =>
        Nodes(scene.RootNode).First(node => node.Name == model || node.Name.StartsWith(model + PivotChainMarker, StringComparison.Ordinal));

    private static double[] Elements(Matrix4x4 matrix) =>
        [matrix.A1, matrix.A2, matrix.A3, matrix.A4, matrix.B1, matrix.B2, matrix.B3, matrix.B4, matrix.C1, matrix.C2, matrix.C3, matrix.C4, matrix.D1, matrix.D2, matrix.D3, matrix.D4];

    private static void AssertSame(string label, double[] expected, double[] actual)
    {
        for (int index = 0; index < 16; index++)
            Assert.True(Math.Abs(expected[index] - actual[index]) < Tolerance, $"{label} entry {index}: expected {expected[index]}, engine {actual[index]}");
    }

    private static Scene ImportRaw(string name)
    {
        using var context = new AssimpContext { Scale = 1f };
        return context.ImportFile(Fixtures.PathOf($"fbx/{name}"), GltfEngineTests.ImporterFlags);
    }

    // Assimp puts the geometric transform in the same chain, after the node's own.
    [Fact]
    public void Node_transforms_match_assimp_for_every_euler_order_and_pivot()
    {
        Scene scene = ImportRaw("scene_transforms.fbx");
        FbxSceneFile file = FbxSceneFile.Read(Fixtures.PathOf("fbx/scene_transforms.fbx"));

        foreach (FbxModel model in file.Models.Where(model => model.Parent is null))
            AssertSame(model.Name, FbxTransforms.Multiply(model.LocalMatrix, model.GeometricMatrix), ModelMatrix(ChainStart(scene, model.Name), model.Name));
    }

    [Fact]
    public void Each_transform_property_alone_matches_assimp()
    {
        Scene scene = ImportRaw("scene_transform_parts.fbx");
        FbxSceneFile file = FbxSceneFile.Read(Fixtures.PathOf("fbx/scene_transform_parts.fbx"));
        List<string> disagreements = [];

        foreach (FbxModel model in file.Models)
        {
            double[] mine = FbxTransforms.Multiply(model.LocalMatrix, model.GeometricMatrix);
            double[] theirs = ModelMatrix(ChainStart(scene, model.Name), model.Name);
            if (Enumerable.Range(0, 16).Any(index => Math.Abs(mine[index] - theirs[index]) >= Tolerance))
                disagreements.Add(model.Name);
        }

        Console.WriteLine("DIS " + string.Join(" | ", disagreements));
        Assert.Empty(disagreements);
    }

    [Fact]
    public void The_engine_import_mirrors_every_node_on_x_and_the_scene_read_gives_the_same_slot()
    {
        Scene scene = Import("scene_transforms.fbx");
        FbxSceneFile file = FbxSceneFile.Read(Fixtures.PathOf("fbx/scene_transforms.fbx"));

        foreach (FbxModel model in file.Models.Where(model => model.Parent is null))
            AssertSame(model.Name, FbxTransforms.Mirror(FbxTransforms.Multiply(model.LocalMatrix, model.GeometricMatrix)), ModelMatrix(ChainStart(scene, model.Name), model.Name));
    }

    // RESONITE_ASSETS_FBX_FILES names real files, never committed, and is compared with Assimp.
    [Fact]
    public void Operator_supplied_files_have_node_transforms_that_match_assimp()
    {
        foreach (string path in (Environment.GetEnvironmentVariable("RESONITE_ASSETS_FBX_FILES") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            using var context = new AssimpContext { Scale = 1f };
            Scene scene = context.ImportFile(path, GltfEngineTests.ImporterFlags);
            FbxSceneFile file = FbxSceneFile.Read(path);
            int compared = 0;
            foreach (FbxModel model in file.Models)
            {
                Node? start = Nodes(scene.RootNode).FirstOrDefault(node => node.Name == model.Name || node.Name.StartsWith(model.Name + PivotChainMarker, StringComparison.Ordinal));
                if (start is null || file.Models.Count(other => other.Name == model.Name) > 1)
                    continue;
                AssertSame($"{path} {model.Name}", FbxTransforms.Multiply(model.LocalMatrix, model.GeometricMatrix), ModelMatrix(start, model.Name));
                compared++;
            }
            Assert.True(compared > 0, path);
            Console.WriteLine($"FBXSAMPLE {Path.GetFileName(path)} compared {compared} of {file.Models.Count} models");
        }
    }

    private static double[] Translated(Vector3D value) => FbxTransforms.Translation([value.X, value.Y, value.Z]);

    private static double[] Turned(Assimp.Quaternion value)
    {
        Matrix3x3 matrix = value.GetMatrix();
        return [matrix.A1, matrix.A2, matrix.A3, 0, matrix.B1, matrix.B2, matrix.B3, 0, matrix.C1, matrix.C2, matrix.C3, 0, 0, 0, 0, 1];
    }

    // Plays one channel: lerp for vectors, slerp for rotations, holding the ends.
    private static T Sample<T>(List<(double Time, T Value)> keys, double time, Func<T, T, double, T> blend)
    {
        if (time <= keys[0].Time)
            return keys[0].Value;
        for (int index = 1; index < keys.Count; index++)
            if (time <= keys[index].Time)
                return blend(keys[index - 1].Value, keys[index].Value, (time - keys[index - 1].Time) / (keys[index].Time - keys[index - 1].Time));
        return keys[^1].Value;
    }

    private static Vector3D Lerp(Vector3D a, Vector3D b, double along) => new((float)(a.X + (b.X - a.X) * along), (float)(a.Y + (b.Y - a.Y) * along), (float)(a.Z + (b.Z - a.Z) * along));

    private static Assimp.Quaternion Slerp(Assimp.Quaternion a, Assimp.Quaternion b, double along) => Assimp.Quaternion.Slerp(a, b, (float)along);

    // A model with no pivot chain is animated by one channel holding its whole local transform.
    private static double[] LocalAt(Assimp.Animation animation, string model, double seconds)
    {
        NodeAnimationChannel channel = animation.NodeAnimationChannels.Single(candidate => candidate.NodeName == model);
        double[] position = Translated(Sample([.. channel.PositionKeys.Select(key => (key.Time / animation.TicksPerSecond, key.Value))], seconds, Lerp));
        double[] rotation = Turned(Sample([.. channel.RotationKeys.Select(key => (key.Time / animation.TicksPerSecond, key.Value))], seconds, Slerp));
        Vector3D scale = Sample([.. channel.ScalingKeys.Select(key => (key.Time / animation.TicksPerSecond, key.Value))], seconds, Lerp);
        return FbxTransforms.Multiply(FbxTransforms.Multiply(position, rotation), FbxTransforms.Scaling([scale.X, scale.Y, scale.Z]));
    }

    // A pivot-chain model's channel keys replace the chain parts of the same names.
    private static double[] ChainLocalAt(Scene scene, Assimp.Animation animation, string model, double seconds)
    {
        NodeAnimationChannel channel = animation.NodeAnimationChannels.Single(candidate => candidate.NodeName == model);
        double[] matrix = FbxTransforms.Identity();
        for (Node current = ChainStart(scene, model); ; current = current.Children.Single(child => child.Name == model || child.Name.StartsWith(model + PivotChainMarker, StringComparison.Ordinal)))
        {
            if (current.Name == model || current.Name.Contains("Geometric", StringComparison.Ordinal))
                return matrix;
            double[] part = Elements(current.Transform);
            if (current.Name.EndsWith(PivotChainMarker + "Translation", StringComparison.Ordinal))
                part = Translated(Sample([.. channel.PositionKeys.Select(key => (key.Time / animation.TicksPerSecond, key.Value))], seconds, Lerp));
            else if (current.Name.EndsWith(PivotChainMarker + "Rotation", StringComparison.Ordinal))
                part = Turned(Sample([.. channel.RotationKeys.Select(key => (key.Time / animation.TicksPerSecond, key.Value))], seconds, Slerp));
            else if (current.Name.EndsWith(PivotChainMarker + "Scaling", StringComparison.Ordinal))
            {
                Vector3D scale = Sample([.. channel.ScalingKeys.Select(key => (key.Time / animation.TicksPerSecond, key.Value))], seconds, Lerp);
                part = FbxTransforms.Scaling([scale.X, scale.Y, scale.Z]);
            }
            matrix = FbxTransforms.Multiply(matrix, part);
        }
    }

    [Fact]
    public void A_model_with_a_pivot_chain_keeps_the_pose_of_assimps_chain_with_its_animated_parts_replaced()
    {
        const string Name = "scene_animation.fbx";
        Scene scene = ImportRaw(Name);
        Assimp.Animation animation = scene.Animations.Single();
        FbxAnimationConversion converted = FbxSceneFile.Read(Fixtures.PathOf($"fbx/{Name}")).ConvertAnimation(new FbxAnimationOptions { AllowedLosses = FbxSceneFile.AnimationLossNames });
        int compared = 0;

        foreach (FbxAnimationTarget target in converted.Targets.Where(target => target.Model.Name == "Arm"))
        {
            AnimationTrack track = converted.Animation.Tracks[target.TrackIndex];
            for (int index = 0; index < track.FrameCount; index++)
            {
                float time = TimeOf(track, index);
                FbxEngineTransform expected = FbxTransforms.Decompose(FbxTransforms.Mirror(ChainLocalAt(scene, animation, "Arm", time)), out _);
                string label = $"Arm {target.Property} at {time}";
                switch (track)
                {
                    case CurveTrack<Float3> vectors when target.Property == FbxAnimationProperty.Translation:
                        AssertVector(label, expected.Position, vectors.Keyframes[index].Value);
                        break;
                    case CurveTrack<FloatQ> rotations:
                        FloatQ mine = rotations.Keyframes[index].Value, theirs = expected.Rotation;
                        Assert.True(Math.Abs(mine.X * theirs.X + mine.Y * theirs.Y + mine.Z * theirs.Z + mine.W * theirs.W) > 1 - 1e-5, $"{label}: {mine} vs {theirs}");
                        break;
                }
                compared++;
            }
        }

        Assert.True(compared >= 8, $"compared only {compared} keys");
    }

    // Assimp plays a pivoted model's keys on its end node, under chain parts that keep file values.
    [Fact]
    public void Assimps_playback_of_a_pivoted_model_stacks_its_keys_on_the_static_chain_and_parts_from_the_scene_read()
    {
        Scene scene = ImportRaw("scene_animation.fbx");
        Assimp.Animation animation = scene.Animations.Single();
        double[] stacked = FbxTransforms.Multiply(ModelMatrixBeforeEnd(scene, "Arm"), LocalAt(animation, "Arm", 0));
        FbxEngineTransform played = FbxTransforms.Decompose(stacked, out _);
        FbxAnimationConversion converted = FbxSceneFile.Read(Fixtures.PathOf("fbx/scene_animation.fbx")).ConvertAnimation(new FbxAnimationOptions { AllowedLosses = FbxSceneFile.AnimationLossNames });
        CurveTrack<Float3> position = (CurveTrack<Float3>)converted.Animation.Tracks[converted.Targets.Single(target => target.Model.Name == "Arm" && target.Property == FbxAnimationProperty.Translation).TrackIndex];

        Assert.True(Math.Abs(played.Position.X - (-position.Keyframes[0].Value.X)) > 0.5, $"playback {played.Position} against the scene read {position.Keyframes[0].Value}");
    }

    private static double[] ModelMatrixBeforeEnd(Scene scene, string model)
    {
        double[] matrix = FbxTransforms.Identity();
        for (Node current = ChainStart(scene, model); current.Name != model; current = current.Children.Single(child => child.Name == model || child.Name.StartsWith(model + PivotChainMarker, StringComparison.Ordinal)))
            matrix = FbxTransforms.Multiply(matrix, Elements(current.Transform));
        return matrix;
    }

    private static float TimeOf(AnimationTrack track, int index) => track switch
    {
        CurveTrack<Float3> vectors => vectors.Keyframes[index].Time,
        CurveTrack<FloatQ> rotations => rotations.Keyframes[index].Time,
        _ => throw new NotSupportedException(),
    };

    [Fact]
    public void Animation_keys_match_assimp_playing_the_same_chain()
    {
        const string Name = "scene_animation.fbx";
        Scene scene = ImportRaw(Name);
        Assimp.Animation animation = scene.Animations.Single();
        FbxAnimationConversion converted = FbxSceneFile.Read(Fixtures.PathOf($"fbx/{Name}")).ConvertAnimation(new FbxAnimationOptions { AllowedLosses = FbxSceneFile.AnimationLossNames });
        int compared = 0;

        foreach (FbxAnimationTarget target in converted.Targets.Where(target => target.Model.Name is "Bone" or "Hand"))
        {
            AnimationTrack track = converted.Animation.Tracks[target.TrackIndex];
            for (int index = 0; index < track.FrameCount; index++)
            {
                float time = TimeOf(track, index);
                FbxEngineTransform expected = FbxTransforms.Decompose(FbxTransforms.Mirror(LocalAt(animation, target.Model.Name, time)), out _);
                string label = $"{target.Model.Name} {target.Property} at {time}";
                switch (track)
                {
                    case CurveTrack<Float3> vectors when target.Property == FbxAnimationProperty.Translation:
                        AssertVector(label, expected.Position, vectors.Keyframes[index].Value);
                        break;
                    case CurveTrack<Float3> vectors:
                        AssertVector(label, expected.Scale, vectors.Keyframes[index].Value);
                        break;
                    case CurveTrack<FloatQ> rotations:
                        FloatQ mine = rotations.Keyframes[index].Value, theirs = expected.Rotation;
                        Assert.True(Math.Abs(mine.X * theirs.X + mine.Y * theirs.Y + mine.Z * theirs.Z + mine.W * theirs.W) > 1 - 1e-6, $"{label}: {mine} vs {theirs}");
                        break;
                }
                compared++;
            }
        }

        Assert.True(compared >= 8, $"compared only {compared} keys");
    }

    private static void AssertVector(string label, Float3 expected, Float3 actual) =>
        Assert.True(Math.Abs(expected.X - actual.X) < Tolerance && Math.Abs(expected.Y - actual.Y) < Tolerance && Math.Abs(expected.Z - actual.Z) < Tolerance, $"{label}: expected {expected}, got {actual}");
}
#endif
