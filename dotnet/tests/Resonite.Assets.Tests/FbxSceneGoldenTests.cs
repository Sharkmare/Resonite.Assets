using System.Text.Json;
using System.Text.Json.Nodes;
using Resonite.Assets.Animations;
using Resonite.Assets.Conversion;
using Resonite.Assets.Fbx;
using Resonite.Assets.Tests.Fixtures;
using Resonite.Assets.Values;

namespace Resonite.Assets.Tests;

// fixtures/fbx/scene_reading.json is what every language's scene read must give; RESONITE_ASSETS_WRITE_FIXTURES=1 rewrites it.
public class FbxSceneGoldenTests
{
    private static readonly string[] Files =
    [
        "scene_transforms", "scene_transform_parts", "scene_animation", "scene_blendshape", "scene_cubic_key", "scene_two_stacks", "scene_negative_time",
        "blender_skinned", "blender_polygons", "blender_shape_keys", "synthetic_mirrored_nodes",
    ];

    private static readonly (string File, string Case, FbxAnimationOptions Options)[] AnimationCases =
    [
        ("scene_animation", "allowed", All()),
        ("scene_animation", "refused", new FbxAnimationOptions()),
        ("scene_blendshape", "allowed", All()),
        ("scene_cubic_key", "allowed", All()),
        ("scene_cubic_key", "refused", new FbxAnimationOptions()),
        ("scene_negative_time", "allowed", All()),
        ("scene_negative_time", "refused", new FbxAnimationOptions()),
        ("scene_two_stacks", "unchosen", new FbxAnimationOptions()),
        ("scene_two_stacks", "second", new FbxAnimationOptions { StackName = "Second" }),
        ("scene_two_stacks", "first by index", new FbxAnimationOptions { StackIndex = 0 }),
        ("blender_skinned", "no stack", All()),
    ];

    private static FbxAnimationOptions All() => new() { AllowedLosses = FbxSceneFile.AnimationLossNames };

    private static JsonArray Numbers(IEnumerable<double> values) => [.. values.Select(value => (JsonNode)JsonValue.Create(value))];

    private static JsonArray Floats(params float[] values) => [.. values.Select(value => (JsonNode)JsonValue.Create(value))];

    private static JsonObject Model(FbxModel model) => new()
    {
        ["name"] = model.Name,
        ["kind"] = model.Kind,
        ["parent"] = model.Parent?.Name,
        ["local"] = Numbers(model.LocalMatrix),
        ["geometric"] = Numbers(model.GeometricMatrix),
        ["position"] = Floats(model.EngineTransform.Position.X, model.EngineTransform.Position.Y, model.EngineTransform.Position.Z),
        ["rotation"] = Floats(model.EngineTransform.Rotation.X, model.EngineTransform.Rotation.Y, model.EngineTransform.Rotation.Z, model.EngineTransform.Rotation.W),
        ["scale"] = Floats(model.EngineTransform.Scale.X, model.EngineTransform.Scale.Y, model.EngineTransform.Scale.Z),
        ["hasShear"] = model.HasShear,
        ["geometry"] = model.Geometry is null ? null : new JsonObject { ["name"] = model.Geometry.Name, ["polygons"] = model.Geometry.PolygonCount },
        ["materials"] = new JsonArray([.. model.Materials.Select(material => (JsonNode)JsonValue.Create(material.Name)!)]),
    };

    private static JsonObject Material(FbxMaterial material) => new()
    {
        ["name"] = material.Name,
        ["shadingModel"] = material.ShadingModel,
        ["propertyNames"] = new JsonArray([.. material.Properties.Keys.Order(StringComparer.Ordinal).Select(name => (JsonNode)JsonValue.Create(name)!)]),
        ["textures"] = new JsonArray([.. material.Textures.Select(link => (JsonNode)new JsonObject { ["slot"] = link.Slot, ["name"] = link.Texture.Name, ["fileName"] = link.Texture.FileName, ["relativeFileName"] = link.Texture.RelativeFileName })]),
    };

    private static JsonObject Skin(FbxSkin skin) => new()
    {
        ["mesh"] = skin.Mesh.Name,
        ["clusters"] = new JsonArray([.. skin.Clusters.Select(cluster => (JsonNode)new JsonObject
        {
            ["joint"] = cluster.Joint.Name,
            ["transform"] = Numbers(cluster.Transform),
            ["transformLink"] = Numbers(cluster.TransformLink),
            ["controlPoints"] = new JsonArray([.. cluster.ControlPoints.Select(index => (JsonNode)JsonValue.Create(index)!)]),
            ["weights"] = Numbers(cluster.Weights),
        })]),
        ["bindPoses"] = new JsonArray([.. skin.BindPoses.Select(pose => (JsonNode)new JsonObject
        {
            ["name"] = pose.Name,
            ["entries"] = new JsonArray([.. pose.Entries.Select(entry => (JsonNode)new JsonObject { ["model"] = entry.Model.Name, ["matrix"] = Numbers(entry.Matrix) })]),
        })]),
    };

    private static JsonObject Scene(string name)
    {
        FbxSceneFile file = FbxSceneFile.Read(FixtureFiles.PathOf($"fbx/{name}.fbx"));
        return new JsonObject
        {
            ["settings"] = new JsonObject
            {
                ["upAxis"] = file.Settings.UpAxis, ["frontAxis"] = file.Settings.FrontAxis, ["coordAxis"] = file.Settings.CoordAxis,
                ["unitScaleFactor"] = file.Settings.UnitScaleFactor, ["timeMode"] = file.Settings.TimeMode,
            },
            ["models"] = new JsonArray([.. file.Models.Select(model => (JsonNode)Model(model))]),
            ["roots"] = new JsonArray([.. file.Roots.Select(model => (JsonNode)JsonValue.Create(model.Name)!)]),
            ["materials"] = new JsonArray([.. file.Materials.Select(material => (JsonNode)Material(material))]),
            ["skins"] = new JsonArray([.. file.Skins.Select(skin => (JsonNode)Skin(skin))]),
            ["stacks"] = new JsonArray([.. file.AnimationStacks.Select(stack => (JsonNode)new JsonObject
            {
                ["name"] = stack.Name, ["layers"] = stack.LayerCount, ["curveNodes"] = stack.CurveNodeCount,
                ["start"] = stack.LocalStartSeconds, ["stop"] = stack.LocalStopSeconds,
            })]),
        };
    }

    private static JsonObject Track(AnimationTrack track, FbxAnimationTarget target)
    {
        var keys = new JsonArray();
        KeyframeInterpolation[] interpolations;
        switch (track)
        {
            case CurveTrack<Float3> vectors:
                interpolations = [.. Enumerable.Range(0, vectors.FrameCount).Select(vectors.InterpolationAt)];
                foreach (Keyframe<Float3> key in vectors.Keyframes)
                    keys.Add(new JsonObject { ["time"] = key.Time, ["value"] = Floats(key.Value.X, key.Value.Y, key.Value.Z) });
                break;
            case CurveTrack<FloatQ> rotations:
                interpolations = [.. Enumerable.Range(0, rotations.FrameCount).Select(rotations.InterpolationAt)];
                foreach (Keyframe<FloatQ> key in rotations.Keyframes)
                    keys.Add(new JsonObject { ["time"] = key.Time, ["value"] = Floats(key.Value.X, key.Value.Y, key.Value.Z, key.Value.W) });
                break;
            case CurveTrack<float> scalars:
                interpolations = [.. Enumerable.Range(0, scalars.FrameCount).Select(scalars.InterpolationAt)];
                foreach (Keyframe<float> key in scalars.Keyframes)
                    keys.Add(new JsonObject { ["time"] = key.Time, ["value"] = Floats(key.Value) });
                break;
            default:
                throw new NotSupportedException(track.GetType().Name);
        }
        return new JsonObject
        {
            ["node"] = track.Node, ["property"] = track.Property, ["target"] = target.Property.ToString(), ["model"] = target.Model.Name,
            ["interpolations"] = new JsonArray([.. interpolations.Select(interpolation => (JsonNode)JsonValue.Create(interpolation.ToString())!)]),
            ["keys"] = keys,
        };
    }

    private static JsonObject AnimationCase(string name, FbxAnimationOptions options)
    {
        FbxSceneFile file = FbxSceneFile.Read(FixtureFiles.PathOf($"fbx/{name}.fbx"));
        try
        {
            FbxAnimationConversion converted = file.ConvertAnimation(options);
            return new JsonObject
            {
                ["name"] = converted.Animation.Name,
                ["duration"] = converted.Animation.GlobalDuration,
                ["tracks"] = new JsonArray([.. converted.Targets.Select(target => (JsonNode)Track(converted.Animation.Tracks[target.TrackIndex], target))]),
                ["losses"] = new JsonArray([.. converted.Losses.Select(loss => (JsonNode)new JsonObject { ["name"] = loss.Name, ["count"] = loss.Count })]),
                ["warningCount"] = converted.Warnings.Count,
            };
        }
        catch (LossRefusedException refused)
        {
            return new JsonObject
            {
                ["refused"] = "loss",
                ["losses"] = new JsonArray([.. refused.Losses.Select(loss => (JsonNode)new JsonObject { ["name"] = loss.Name, ["count"] = loss.Count })]),
            };
        }
        catch (ArgumentException)
        {
            return new JsonObject { ["refused"] = "argument" };
        }
        catch (NotSupportedException)
        {
            return new JsonObject { ["refused"] = "not-supported" };
        }
        catch (InvalidDataException)
        {
            return new JsonObject { ["refused"] = "invalid-data" };
        }
    }

    private static JsonObject Build()
    {
        var scenes = new JsonObject();
        foreach (string name in Files)
            scenes[name] = Scene(name);
        var animations = new JsonArray();
        foreach ((string file, string label, FbxAnimationOptions options) in AnimationCases)
        {
            JsonObject entry = AnimationCase(file, options);
            entry["file"] = file;
            entry["case"] = label;
            animations.Add(entry);
        }
        return new JsonObject { ["scenes"] = scenes, ["animations"] = animations };
    }

    [Fact]
    public void The_scene_reading_matches_the_golden_file_every_language_is_held_to()
    {
        string path = FixtureFiles.PathOf("fbx/scene_reading.json");
        string text = Build().ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        if (Environment.GetEnvironmentVariable(FixtureFiles.WriteVariable) == "1")
            File.WriteAllText(path, text);
        Assert.Equal(JsonNode.Parse(File.ReadAllText(path))!.ToJsonString(), JsonNode.Parse(text)!.ToJsonString());
    }
}
