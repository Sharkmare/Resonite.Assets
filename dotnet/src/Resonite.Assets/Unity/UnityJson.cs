using System.Text.Json.Nodes;

namespace Resonite.Assets.Unity;

/// <summary>The JSON the command line prints and conformance compares: scalars as strings, keys in file order.</summary>
public static class UnityJson
{
    public static JsonNode Node(UnityYamlNode node) => node switch
    {
        UnityYamlScalar scalar => JsonValue.Create(scalar.Value),
        UnityYamlSequence sequence => new JsonArray([.. sequence.Items.Select(Node)]),
        UnityYamlMapping mapping => Mapping(mapping),
        _ => throw new ArgumentOutOfRangeException(nameof(node)),
    };

    /// <summary>A JSON object cannot repeat a key, so such a mapping is written as {"$entries": [[key, value]]}.</summary>
    public const string RepeatedKeysForm = "$entries";

    private static JsonObject Mapping(UnityYamlMapping mapping)
    {
        if (mapping.HasRepeatedKeys)
            return new JsonObject { [RepeatedKeysForm] = new JsonArray([.. mapping.Entries.Select(entry => (JsonNode)new JsonArray(JsonValue.Create(entry.Key), Node(entry.Value)))]) };
        JsonObject json = [];
        foreach (KeyValuePair<string, UnityYamlNode> entry in mapping.Entries)
            json[entry.Key] = Node(entry.Value);
        return json;
    }

    public static JsonArray Documents(UnityFile file) =>
        [.. file.Documents.Select(document => (JsonNode)new JsonObject
        {
            ["class_id"] = document.ClassId,
            ["file_id"] = document.FileId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["stripped"] = document.Stripped,
            ["type"] = document.TypeName,
            ["fields"] = Node(document.Fields),
        })];

    public static JsonObject Reference(UnityReference? reference) => reference is null ? null! : new()
    {
        ["file_id"] = reference.FileId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["guid"] = reference.Guid,
        ["type"] = reference.Type,
    };

    private static JsonObject Vector(UnityMaterialVector vector) => new() { ["x"] = vector.X, ["y"] = vector.Y };

    private static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(value => (JsonNode)JsonValue.Create(value))]);

    public static JsonObject Material(UnityMaterial material) => new()
    {
        ["name"] = material.Name,
        ["shader"] = Reference(material.Shader),
        ["parent"] = Reference(material.Parent),
        ["keywords"] = Strings(material.Keywords),
        ["invalid_keywords"] = Strings(material.InvalidKeywords),
        ["custom_render_queue"] = material.CustomRenderQueue,
        ["lightmap_flags"] = material.LightmapFlags,
        ["double_sided_gi"] = material.DoubleSidedGi,
        ["enable_instancing_variants"] = material.EnableInstancingVariants,
        ["disabled_shader_passes"] = Strings(material.DisabledShaderPasses),
        ["string_tags"] = new JsonArray([.. material.StringTags.Select(tag => (JsonNode)new JsonArray(JsonValue.Create(tag.Key), JsonValue.Create(tag.Value)))]),
        ["textures"] = new JsonArray([.. material.Textures.Select(texture => (JsonNode)new JsonObject
        {
            ["name"] = texture.Name,
            ["texture"] = Reference(texture.Texture),
            ["scale"] = Vector(texture.Scale),
            ["offset"] = Vector(texture.Offset),
        })]),
        ["floats"] = Numbers(material.Floats),
        ["ints"] = Numbers(material.Ints),
        ["colors"] = new JsonArray([.. material.Colors.Select(color => (JsonNode)new JsonObject
        {
            ["name"] = color.Name,
            ["r"] = color.R,
            ["g"] = color.G,
            ["b"] = color.B,
            ["a"] = color.A,
        })]),
    };

    private static JsonArray Numbers(IEnumerable<UnityMaterialNumber> numbers) =>
        new([.. numbers.Select(number => (JsonNode)new JsonObject { ["name"] = number.Name, ["value"] = number.Value })]);

    private static JsonObject Fields(IEnumerable<KeyValuePair<string, string?>> fields)
    {
        JsonObject json = [];
        foreach (KeyValuePair<string, string?> field in fields)
            json[field.Key] = field.Value;
        return json;
    }

    private static JsonObject MeshVector(UnityMeshVector vector) => new() { ["x"] = vector.X, ["y"] = vector.Y, ["z"] = vector.Z };

    private static JsonObject MeshBox(UnityMeshBox box) => new() { ["center"] = MeshVector(box.Center), ["extent"] = MeshVector(box.Extent) };

    public static JsonObject Mesh(UnityMesh mesh) => new()
    {
        ["name"] = mesh.Name,
        ["serialized_version"] = mesh.SerializedVersion,
        ["compression"] = mesh.Compression,
        ["index_format"] = mesh.IndexFormat,
        ["vertex_count"] = mesh.VertexCount,
        ["bounds"] = MeshBox(mesh.Bounds),
        ["sub_meshes"] = new JsonArray([.. mesh.SubMeshes.Select(sub => (JsonNode)new JsonObject
        {
            ["first_byte"] = sub.FirstByte, ["index_count"] = sub.IndexCount, ["topology"] = sub.Topology, ["base_vertex"] = sub.BaseVertex,
            ["first_vertex"] = sub.FirstVertex, ["vertex_count"] = sub.VertexCount, ["bounds"] = MeshBox(sub.Bounds),
        })]),
        ["indices"] = new JsonArray([.. mesh.Indices.Select(index => (JsonNode)JsonValue.Create(index))]),
        ["layout"] = new JsonArray([.. mesh.Layout.Select(slot => (JsonNode)new JsonObject
        {
            ["stream"] = slot.Stream, ["offset"] = slot.Offset, ["format"] = slot.Format, ["dimension"] = slot.Dimension,
        })]),
        ["channels"] = new JsonArray([.. mesh.Channels.Select(channel => (JsonNode)new JsonObject
        {
            ["name"] = channel.Name,
            ["format"] = channel.Format,
            ["dimension"] = channel.Dimension,
            ["values"] = new JsonArray([.. channel.Values.Select(value => channel.Format >= UnityMesh.FirstIntegerFormat
                ? (JsonNode)JsonValue.Create((long)value) : JsonValue.Create(value))]),
        })]),
        ["shape_vertices"] = new JsonArray([.. mesh.ShapeVertices.Select(shape => (JsonNode)new JsonObject
        {
            ["vertex"] = MeshVector(shape.Vertex), ["normal"] = MeshVector(shape.Normal), ["tangent"] = MeshVector(shape.Tangent), ["index"] = shape.Index,
        })]),
        ["shapes"] = new JsonArray([.. mesh.Shapes.Select(shape => (JsonNode)new JsonObject
        {
            ["first_vertex"] = shape.FirstVertex, ["vertex_count"] = shape.VertexCount, ["has_normals"] = shape.HasNormals, ["has_tangents"] = shape.HasTangents,
        })]),
        ["shape_channels"] = new JsonArray([.. mesh.ShapeChannels.Select(channel => (JsonNode)new JsonObject
        {
            ["name"] = channel.Name, ["name_hash"] = channel.NameHash, ["frame_index"] = channel.FrameIndex, ["frame_count"] = channel.FrameCount,
        })]),
        ["full_weights"] = new JsonArray([.. mesh.FullWeights.Select(weight => (JsonNode)JsonValue.Create(weight))]),
        ["bind_poses"] = new JsonArray([.. mesh.BindPoses.Select(pose => (JsonNode)new JsonArray([.. pose.Select(entry => (JsonNode)JsonValue.Create(entry))]))]),
        ["bones_bounds"] = new JsonArray([.. mesh.BonesBounds.Select(range => (JsonNode)new JsonObject
        {
            ["min"] = MeshVector(range.Min), ["max"] = MeshVector(range.Max),
        })]),
        ["bone_name_hashes"] = mesh.BoneNameHashes,
        ["root_bone_name_hash"] = mesh.RootBoneNameHash,
    };

    private static JsonObject HumanVector(UnityHumanVector vector)
    {
        JsonObject json = new() { ["x"] = vector.X, ["y"] = vector.Y, ["z"] = vector.Z };
        if (vector.W is not null)
            json["w"] = vector.W;
        return json;
    }

    public static JsonObject HumanDescription(UnityHumanDescription description) => new()
    {
        ["guid"] = description.Guid,
        ["serialized_version"] = description.SerializedVersion,
        ["importer"] = Fields(description.Importer),
        ["settings"] = Fields(description.Settings),
        ["root_motion_bone_rotation"] = description.RootMotionBoneRotation is { } rotation ? HumanVector(rotation) : null,
        ["human"] = new JsonArray([.. description.Human.Select(bone => (JsonNode)new JsonObject
        {
            ["bone_name"] = bone.BoneName,
            ["human_name"] = bone.HumanName,
            ["limit"] = new JsonObject
            {
                ["min"] = HumanVector(bone.Limit.Min),
                ["max"] = HumanVector(bone.Limit.Max),
                ["value"] = HumanVector(bone.Limit.Value),
                ["length"] = bone.Limit.Length,
                ["modified"] = bone.Limit.Modified,
            },
        })]),
        ["skeleton"] = new JsonArray([.. description.Skeleton.Select(bone => (JsonNode)new JsonObject
        {
            ["name"] = bone.Name,
            ["parent_name"] = bone.ParentName,
            ["position"] = HumanVector(bone.Position),
            ["rotation"] = HumanVector(bone.Rotation),
            ["scale"] = HumanVector(bone.Scale),
            ["transform_modified"] = bone.TransformModified,
        })]),
    };

    public static JsonObject TextureImporter(UnityTextureImporter importer) => new()
    {
        ["guid"] = importer.Guid,
        ["serialized_version"] = importer.SerializedVersion,
        ["settings"] = Fields(importer.Settings),
        ["mipmaps"] = Fields(importer.Mipmaps),
        ["sampler"] = Fields(importer.Sampler),
        ["normal_map"] = Fields(importer.NormalMap),
        ["sprite"] = Fields(importer.Sprite),
        ["platforms"] = new JsonArray([.. importer.Platforms.Select(platform => (JsonNode)Fields(platform))]),
    };

    public static JsonObject Package(UnityPackage package) => new()
    {
        ["icon"] = package.Icon is null ? null : new JsonObject
        {
            ["length"] = package.Icon.Length,
            ["sha256"] = package.Icon.Sha256,
        },
        ["entries"] = new JsonArray([.. package.Entries.Select(entry => (JsonNode)new JsonObject
        {
            ["guid"] = entry.Guid,
            ["path"] = entry.Path,
            ["pathname_extra_lines"] = new JsonArray([.. entry.PathnameExtraLines.Select(line => (JsonNode)JsonValue.Create(line))]),
            ["meta_sha256"] = entry.Meta is null ? null : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(entry.Meta)),
            ["asset_length"] = entry.HasAsset ? entry.AssetLength : null,
            ["asset_sha256"] = entry.AssetSha256,
            ["preview"] = entry.HasPreview,
            ["apple_double"] = new JsonArray([.. entry.AppleDouble.Select(item => (JsonNode)new JsonObject
            {
                ["member"] = item.Member,
                ["length"] = item.Length,
                ["sha256"] = item.Sha256,
            })]),
        })]),
    };
}
