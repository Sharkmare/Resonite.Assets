using System.Text.Json.Nodes;

namespace Resonite.Assets.Tests.Fixtures;

// A file that breaks one import rule each, with the findings the import check must report for it with vertex colours off,
// under the case's options, and the names it must give.
public sealed record ImportCheckCase(string Name, Func<TestGltf> Build, IReadOnlyDictionary<string, int> Findings)
{
    public ImportCheckCaseOptions Options { get; init; } = new();
    public IReadOnlyDictionary<string, string[]> Names { get; init; } = new Dictionary<string, string[]>();
}

// The caller's side of a case: what the check is told to require or accept, and which findings fail the command.
public sealed record ImportCheckCaseOptions
{
    public string[] AcceptedStrips { get; init; } = [];
    public float AcceptStripsBelow { get; init; }
    public IReadOnlyDictionary<string, string[]>? ExpectedMaterials { get; init; }
    public string[] FailOn { get; init; } = [];
}

public static class ImportCheckFixtureCatalog
{
    // A 1x1 opaque white PNG, so a material has a real embedded image to point at.
    private static readonly byte[] WhitePixelPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    public static IReadOnlyList<ImportCheckCase> Cases { get; } =
    [
        new("clean_triangle", CleanTriangle, new Dictionary<string, int>()),
        new("negative_texcoord", NegativeTexcoord, new Dictionary<string, int> { ["negative-texcoord"] = 1 }),
        new("skin_without_inverse_bind_matrices", () => GltfFixtureCatalog.SixInfluences(withMatrices: false),
            new Dictionary<string, int> { ["skin-without-inverse-bind-matrices"] = 1, ["bone-influences-over-4"] = 1 }),
        new("influences_over_four", () => GltfFixtureCatalog.SixInfluences(withMatrices: true), new Dictionary<string, int> { ["bone-influences-over-4"] = 1 }),
        new("faint_blendshape", FaintBlendshape, new Dictionary<string, int> { ["empty-blendshape-stripped"] = 1 }) { Names = FaintNames },
        new("faint_blendshape_accepted_by_name", FaintBlendshape, new Dictionary<string, int>()) { Options = new() { AcceptedStrips = ["Faint"] } },
        new("faint_blendshape_accepted_in_mesh", FaintBlendshape, new Dictionary<string, int>()) { Options = new() { AcceptedStrips = ["Face/Faint"] } },
        new("faint_blendshape_accepted_below", FaintBlendshape, new Dictionary<string, int>()) { Options = new() { AcceptStripsBelow = 0.00095f } },
        new("faint_blendshape_fail_on", FaintBlendshape, new Dictionary<string, int> { ["empty-blendshape-stripped"] = 1 })
        {
            Options = new() { FailOn = ["empty-blendshape-stripped"] },
            Names = FaintNames,
        },
        new("unnamed_blendshape", () => MorphTriangle([[0, 0.25f, 0, 0, 0, 0, 0, 0, 0], [0, 0, 0, 0.25f, 0, 0, 0, 0, 0]], ["Open"]),
            new Dictionary<string, int> { ["unnamed-blendshape"] = 1 }),
        new("duplicate_blendshape_names", DuplicateBlendshapeNames, new Dictionary<string, int> { ["duplicate-blendshape-name"] = 1 }),
        new("morph_target_weights", MorphTargetWeights, new Dictionary<string, int> { ["morph-target-weights-ignored"] = 1 }),
        new("morph_normals_without_buffer_view", MorphNormalsWithoutBufferView, new Dictionary<string, int> { ["accessor-without-buffer-view"] = 1 }),
        new("joint_without_weights", JointWithoutWeights, new Dictionary<string, int>()),
        new("neutral_bone_vertices", NeutralBoneVertices, new Dictionary<string, int> { ["neutral-bone-vertices"] = 2 }),
        new("neutral_bone_on_unskinned_mesh", NeutralBoneOnUnskinnedMesh, new Dictionary<string, int>()),
        new("vertex_colours", GltfFixtureCatalog.QuadAttributes, new Dictionary<string, int>()),
        new("engine_default_material", EngineDefaultMaterial, new Dictionary<string, int>()),
        new("default_pbr_factors", () => MaterialTriangle(_ => new JsonObject { ["name"] = "Default" }),
            new Dictionary<string, int> { ["metallic-roughness-factors-ignored"] = 1 }),
        new("metallic_roughness_texture", () => MaterialTriangle(gltf => Neutral(pbr: new JsonObject { ["metallicRoughnessTexture"] = TextureInfo(gltf) })),
            new Dictionary<string, int> { ["metallic-roughness-texture-misread"] = 1 }),
        new("occlusion_texture", () => MaterialTriangle(gltf => Neutral(new JsonObject { ["occlusionTexture"] = TextureInfo(gltf) })),
            new Dictionary<string, int> { ["occlusion-texture-ignored"] = 1 }),
        new("alpha_modes", AlphaModes, new Dictionary<string, int> { ["alpha-mode-ignored"] = 2 }),
        new("double_sided", () => MaterialTriangle(_ => Neutral(new JsonObject { ["doubleSided"] = true })),
            new Dictionary<string, int> { ["double-sided-ignored"] = 1 }),
        new("unlit", () => MaterialTriangle(_ => new JsonObject { ["name"] = "Unlit", ["extensions"] = new JsonObject { ["KHR_materials_unlit"] = new JsonObject() } }),
            new Dictionary<string, int> { ["unlit-ignored"] = 1 }),
        new("normal_scale", () => MaterialTriangle(gltf => Neutral(new JsonObject { ["normalTexture"] = TextureInfo(gltf, new JsonObject { ["scale"] = 0.5 }) })),
            new Dictionary<string, int> { ["normal-scale-ignored"] = 1 }),
        new("texture_transform", () => MaterialTriangle(gltf => Neutral(pbr: new JsonObject { ["baseColorTexture"] = TextureInfo(gltf, new JsonObject { ["extensions"] = new JsonObject
            {
                ["KHR_texture_transform"] = new JsonObject { ["offset"] = new JsonArray(0.5, 0.25), ["scale"] = new JsonArray(2.0, 3.0) },
            } }) })),
            new Dictionary<string, int> { ["texture-transform-ignored"] = 1 }),
        new("second_uv_set", () => MaterialTriangle(gltf => Neutral(pbr: new JsonObject { ["baseColorTexture"] = TextureInfo(gltf, new JsonObject { ["texCoord"] = 1 }) }), secondUvSet: true),
            new Dictionary<string, int> { ["texture-uv-set-ignored"] = 1 }),
        new("emissive_strength", () => MaterialTriangle(_ => Neutral(new JsonObject { ["emissiveFactor"] = new JsonArray(1.0, 1.0, 1.0),
            ["extensions"] = new JsonObject { ["KHR_materials_emissive_strength"] = new JsonObject { ["emissiveStrength"] = 5.0 } } })),
            new Dictionary<string, int> { ["emissive-strength-ignored"] = 1 }),
        new("material_extension", () => MaterialTriangle(_ => Neutral(new JsonObject { ["extensions"] = new JsonObject
            {
                ["KHR_materials_clearcoat"] = new JsonObject { ["clearcoatFactor"] = 1.0 },
            } })),
            new Dictionary<string, int> { ["material-extension-ignored"] = 1 }),
        new("sampler_wrap_mode", () => MaterialTriangle(gltf => Neutral(pbr: new JsonObject
            {
                ["baseColorTexture"] = TextureInfo(gltf, sampler: new JsonObject { ["wrapS"] = 33071, ["wrapT"] = 33648 }),
            })),
            new Dictionary<string, int> { ["sampler-wrap-mode-lost"] = 1 }),
        new("sampler_filter", () => MaterialTriangle(gltf => Neutral(pbr: new JsonObject
            {
                ["baseColorTexture"] = TextureInfo(gltf, sampler: new JsonObject { ["magFilter"] = 9728, ["minFilter"] = 9728 }),
            })),
            new Dictionary<string, int> { ["sampler-filter-ignored"] = 1 }),
        new("texture_without_image", () => MaterialTriangle(gltf => Neutral(pbr: new JsonObject
            {
                ["baseColorTexture"] = new JsonObject { ["index"] = gltf.Add("textures", new JsonObject()) },
            })),
            new Dictionary<string, int> { ["texture-without-image"] = 1 })
        {
            Names = new Dictionary<string, string[]> { ["texture-without-image"] = ["Material/baseColor"] },
        },
        new("negative_scale_node", NegativeScaleNode, new Dictionary<string, int> { ["negative-scale-node"] = 2 })
        {
            Names = new Dictionary<string, string[]> { ["negative-scale-node"] = ["Matrix Mirror", "Triangle"] },
        },
        new("expected_materials", () => MaterialTriangle(gltf => Neutral(pbr: new JsonObject { ["baseColorTexture"] = TextureInfo(gltf) })),
            new Dictionary<string, int> { ["expected-material-missing"] = 1, ["expected-texture-missing"] = 1 })
        {
            Options = new() { ExpectedMaterials = new Dictionary<string, string[]> { ["Material"] = ["baseColor", "normal"], ["Body"] = [] } },
            Names = new Dictionary<string, string[]> { ["expected-material-missing"] = ["Body"], ["expected-texture-missing"] = ["Material/normal"] },
        },
    ];

    // A property, not a field: Cases above is initialised first and would read a field still null.
    private static IReadOnlyDictionary<string, string[]> FaintNames =>
        new Dictionary<string, string[]> { ["empty-blendshape-stripped"] = ["Face/Faint"] };

    private static readonly float[] TrianglePositions = [0, 0, 0, 1, 0, 0, 0, 1, 0];
    private static readonly float[] TriangleNormals = [0, 0, 1, 0, 0, 1, 0, 0, 1];

    private static TestGltf CleanTriangle()
    {
        var gltf = new TestGltf();
        int position = gltf.Floats(TrianglePositions, "VEC3", withBounds: true);
        int normal = gltf.Floats(TriangleNormals, "VEC3");
        int texcoord = gltf.Floats([0, 0, 1, 0, 0, 1], "VEC2");
        GltfFixtureCatalog.AddMesh(gltf, "Triangle", new JsonObject
        {
            ["attributes"] = new JsonObject { ["POSITION"] = position, ["NORMAL"] = normal, ["TEXCOORD_0"] = texcoord },
        });
        return gltf;
    }

    // Blender writes texCoord -1 when a textured material sits on a mesh with no UV map.
    private static TestGltf NegativeTexcoord()
    {
        var gltf = new TestGltf();
        int position = gltf.Floats(TrianglePositions, "VEC3", withBounds: true);
        int normal = gltf.Floats(TriangleNormals, "VEC3");
        int image = gltf.Image(WhitePixelPng, "image/png");
        int texture = gltf.Add("textures", new JsonObject { ["source"] = image });
        int material = gltf.Add("materials", new JsonObject
        {
            ["name"] = "Textured",
            ["pbrMetallicRoughness"] = new JsonObject
            {
                ["baseColorTexture"] = new JsonObject { ["index"] = texture, ["texCoord"] = -1 },
                ["metallicFactor"] = 0.0,
                ["roughnessFactor"] = 0.75,
            },
        });
        GltfFixtureCatalog.AddMesh(gltf, "Triangle", new JsonObject
        {
            ["attributes"] = new JsonObject { ["POSITION"] = position, ["NORMAL"] = normal },
            ["material"] = material,
        });
        return gltf;
    }

    // Mirrored by its scale and by its matrix; Turned flips two axes, a rotation; Unplaced is in no scene, so never imported.
    private static TestGltf NegativeScaleNode()
    {
        var gltf = new TestGltf();
        int position = gltf.Floats(TrianglePositions, "VEC3", withBounds: true);
        int normal = gltf.Floats(TriangleNormals, "VEC3");
        int matrixMirror = gltf.Add("nodes", new JsonObject
        {
            ["name"] = "Matrix Mirror",
            ["matrix"] = new JsonArray(1.0, 0.0, 0.0, 0.0, 0.0, -2.0, 0.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.5, 0.0, 0.0, 1.0),
        });
        int turned = gltf.Add("nodes", new JsonObject { ["name"] = "Turned", ["scale"] = new JsonArray(-1.0, -1.0, 1.0) });
        gltf.Add("nodes", new JsonObject { ["name"] = "Unplaced", ["scale"] = new JsonArray(1.0, 1.0, -1.0) });
        GltfFixtureCatalog.AddMesh(gltf, "Triangle", [new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = position, ["NORMAL"] = normal } }],
            skin: null, extraRoots: [matrixMirror, turned]);
        foreach (JsonNode? node in gltf.Array("nodes"))
            if (node is JsonObject placed && placed.ContainsKey("mesh"))
                placed["scale"] = new JsonArray(-1.0, 1.0, 1.0);
        return gltf;
    }

    private static TestGltf MorphTriangle(float[][] targetPositions, string[] names, float[]? weights = null)
    {
        var gltf = new TestGltf();
        int position = gltf.Floats(TrianglePositions, "VEC3", withBounds: true);
        int normal = gltf.Floats(TriangleNormals, "VEC3");
        var targets = new JsonArray([.. targetPositions.Select(deltas => (JsonNode)new JsonObject { ["POSITION"] = gltf.Floats(deltas, "VEC3", withBounds: true) })]);
        int mesh = GltfFixtureCatalog.AddMesh(gltf, "Face", new JsonObject
        {
            ["attributes"] = new JsonObject { ["POSITION"] = position, ["NORMAL"] = normal },
            ["targets"] = targets,
        });
        var meshObject = (JsonObject)gltf.Array("meshes")[mesh]!;
        meshObject["extras"] = new JsonObject { ["targetNames"] = new JsonArray([.. names.Select(name => (JsonNode)name)]) };
        if (weights is not null)
            meshObject["weights"] = new JsonArray([.. weights.Select(weight => (JsonNode)weight)]);
        return gltf;
    }

    // MeshX.IsValidBlendshapeValue keeps a shape only if some delta component reaches 0.001: Faint stays under it, Edge sits on it.
    private static TestGltf FaintBlendshape() => MorphTriangle(
        [[0, 0.0009f, 0, 0, 0, 0, 0, 0, 0], [0, 0, 0, 0, 0.001f, 0, 0, 0, 0]],
        ["Faint", "Edge"]);

    private static TestGltf DuplicateBlendshapeNames() => MorphTriangle(
        [[0, 0.25f, 0, 0, 0, 0, 0, 0, 0], [0, 0, 0, 0.25f, 0, 0, 0, 0, 0]],
        ["Smile", "Smile"]);

    private static TestGltf MorphTargetWeights() => MorphTriangle(
        [[0, 0.25f, 0, 0, 0, 0, 0, 0, 0], [0, 0, 0, 0.25f, 0, 0, 0, 0, 0]],
        ["Open", "Closed"], weights: [0.5f, 0f]);

    // Blender writes the NORMAL of a shape key that leaves every normal unchanged as an accessor holding no data.
    private static TestGltf MorphNormalsWithoutBufferView()
    {
        var gltf = new TestGltf();
        int position = gltf.Floats(TrianglePositions, "VEC3", withBounds: true);
        int normal = gltf.Floats(TriangleNormals, "VEC3");
        var target = new JsonObject { ["POSITION"] = gltf.Floats([0, 0, 0, 0, 0.25f, 0, 0, 0, 0], "VEC3", withBounds: true), ["NORMAL"] = gltf.Zeros(3, "VEC3") };
        int mesh = GltfFixtureCatalog.AddMesh(gltf, "Face", new JsonObject
        {
            ["attributes"] = new JsonObject { ["POSITION"] = position, ["NORMAL"] = normal },
            ["targets"] = new JsonArray(target),
        });
        ((JsonObject)gltf.Array("meshes")[mesh]!)["extras"] = new JsonObject { ["targetNames"] = new JsonArray("Raise") };
        return gltf;
    }

    private static TestGltf SkinnedTriangle(string[] jointNames, long[] joints, float[] weights)
    {
        var gltf = new TestGltf();
        int position = gltf.Floats(TrianglePositions, "VEC3", withBounds: true);
        int normal = gltf.Floats(TriangleNormals, "VEC3");
        int jointsAccessor = gltf.Integers(TestGltf.UnsignedByte, joints, "VEC4");
        int weightsAccessor = gltf.Floats(weights, "VEC4");
        int[] nodes = [.. jointNames.Select(name => gltf.Add("nodes", new JsonObject { ["name"] = name }))];
        int matrices = gltf.Floats([.. jointNames.SelectMany(_ => new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 })], "MAT4");
        int skin = gltf.Add("skins", new JsonObject { ["joints"] = new JsonArray([.. nodes.Select(node => (JsonNode)node)]), ["inverseBindMatrices"] = matrices });
        GltfFixtureCatalog.AddMesh(gltf, "Body", new JsonObject
        {
            ["attributes"] = new JsonObject { ["POSITION"] = position, ["NORMAL"] = normal, ["JOINTS_0"] = jointsAccessor, ["WEIGHTS_0"] = weightsAccessor },
        }, skin, extraRoots: nodes);
        return gltf;
    }

    // A material the engine's PBS mapper imports exactly as glTF means it: metallic 0 and roughness 0.75, which are
    // PBS_Metallic's own defaults, opaque, one-sided, with no other setting.
    private static JsonObject Neutral(JsonObject? extra = null) => Neutral(pbr: null, extra);

    private static JsonObject Neutral(JsonObject? pbr, JsonObject? extra = null)
    {
        pbr ??= new JsonObject();
        pbr["metallicFactor"] = 0.0;
        pbr["roughnessFactor"] = 0.75;
        var material = new JsonObject { ["name"] = "Material", ["pbrMetallicRoughness"] = pbr };
        foreach ((string name, JsonNode? value) in extra ?? [])
            material[name] = value?.DeepClone();
        return material;
    }

    private static JsonObject TextureInfo(TestGltf gltf, JsonObject? extra = null) => TextureInfo(gltf, sampler: null, extra);

    private static JsonObject TextureInfo(TestGltf gltf, JsonObject? sampler, JsonObject? extra = null)
    {
        var texture = new JsonObject { ["source"] = gltf.Image(WhitePixelPng, "image/png") };
        if (sampler is not null)
            texture["sampler"] = gltf.Add("samplers", sampler);
        var info = new JsonObject { ["index"] = gltf.Add("textures", texture) };
        foreach ((string name, JsonNode? value) in extra ?? [])
            info[name] = value?.DeepClone();
        return info;
    }

    private static TestGltf MaterialTriangle(Func<TestGltf, JsonObject> material, bool secondUvSet = false) =>
        MaterialTriangles(gltf => [material(gltf)], secondUvSet);

    // One triangle primitive per material, each using its own.
    private static TestGltf MaterialTriangles(Func<TestGltf, JsonObject[]> materials, bool secondUvSet = false)
    {
        var gltf = new TestGltf();
        int position = gltf.Floats(TrianglePositions, "VEC3", withBounds: true);
        int normal = gltf.Floats(TriangleNormals, "VEC3");
        int texcoord = gltf.Floats([0, 0, 1, 0, 0, 1], "VEC2");
        int secondTexcoord = gltf.Floats([0.5f, 0.5f, 1, 0.5f, 0.5f, 1], "VEC2");
        var primitives = new List<JsonObject>();
        foreach (JsonObject material in materials(gltf))
        {
            var attributes = new JsonObject { ["POSITION"] = position, ["NORMAL"] = normal, ["TEXCOORD_0"] = texcoord };
            if (secondUvSet)
                attributes["TEXCOORD_1"] = secondTexcoord;
            primitives.Add(new JsonObject { ["attributes"] = attributes, ["material"] = gltf.Add("materials", material) });
        }
        GltfFixtureCatalog.AddMesh(gltf, "Triangle", [.. primitives]);
        DeclareExtensions(gltf);
        return gltf;
    }

    // glTF requires every extension a file uses to be listed in extensionsUsed, and Assimp reads none that is not.
    private static void DeclareExtensions(TestGltf gltf)
    {
        string[] used = [.. ExtensionNames(gltf.Root["materials"]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        if (used.Length > 0)
            gltf.Root["extensionsUsed"] = new JsonArray([.. used.Select(name => (JsonNode)name)]);
    }

    private static IEnumerable<string> ExtensionNames(JsonNode? node) => node switch
    {
        JsonObject element => element.SelectMany(property => property.Key == "extensions" && property.Value is JsonObject extensions
            ? extensions.Select(extension => extension.Key).Concat(extensions.SelectMany(extension => ExtensionNames(extension.Value)))
            : ExtensionNames(property.Value)),
        JsonArray items => items.SelectMany(ExtensionNames),
        _ => [],
    };

    // A used material the engine imports as the file means it, beside an unused one that would break every material rule:
    // the engine imports only the materials a mesh uses.
    private static TestGltf EngineDefaultMaterial()
    {
        TestGltf gltf = MaterialTriangle(gltf => Neutral(pbr: new JsonObject { ["baseColorTexture"] = TextureInfo(gltf, sampler: new JsonObject { ["wrapS"] = 10497 }) },
            new JsonObject { ["normalTexture"] = TextureInfo(gltf, new JsonObject { ["scale"] = 1.0 }), ["alphaMode"] = "OPAQUE", ["doubleSided"] = false }));
        gltf.Add("materials", new JsonObject
        {
            ["name"] = "Unused",
            ["doubleSided"] = true,
            ["alphaMode"] = "BLEND",
            ["occlusionTexture"] = TextureInfo(gltf),
            ["extensions"] = new JsonObject { ["KHR_materials_unlit"] = new JsonObject() },
        });
        return gltf;
    }

    private static TestGltf AlphaModes() => MaterialTriangles(_ =>
        [Neutral(new JsonObject { ["alphaMode"] = "BLEND" }), Neutral(new JsonObject { ["alphaMode"] = "MASK", ["alphaCutoff"] = 0.25 }),
            Neutral(new JsonObject { ["alphaMode"] = "OPAQUE" })]);

    // Spine carries no weight on any vertex. The engine's Assimp still makes a bone for it, so nothing is reported.
    private static TestGltf JointWithoutWeights() => SkinnedTriangle(
        ["Hips", "Spine", "Head"],
        [0, 0, 0, 0, 0, 2, 0, 0, 2, 0, 0, 0],
        [1, 0, 0, 0, 0.5f, 0.5f, 0, 0, 1, 0, 0, 0]);

    // Blender's exporter skins vertices that had no usable weight to a joint it adds at the armature root.
    private static TestGltf NeutralBoneVertices() => SkinnedTriangle(
        ["Hips", "neutral_bone"],
        [0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0],
        [1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0]);

    // Blender writes JOINTS_0 and WEIGHTS_0 on a prop that hangs in the armature without being skinned to it: its node
    // has no skin, so the import makes it rigid and nothing names neutral_bone.
    private static TestGltf NeutralBoneOnUnskinnedMesh()
    {
        TestGltf gltf = NeutralBoneVertices();
        foreach (JsonNode? node in gltf.Array("nodes"))
            if (node is JsonObject placed && placed.ContainsKey("mesh"))
                placed.Remove("skin");
        return gltf;
    }
}
