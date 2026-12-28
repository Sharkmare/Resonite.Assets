using System.Text.Json.Nodes;
using Resonite.Assets.Compression;
using Resonite.Assets.Conversion;
using Resonite.Assets.Gltf;
using Resonite.Assets.Meshes;
using Resonite.Assets.Tests.Fixtures;
using Resonite.Assets.Values;

namespace Resonite.Assets.Tests;

public class GltfTests
{
    private static System.Text.Json.Nodes.JsonNode Manifest() =>
        System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(FixtureFiles.Root, "gltf", GltfFixtures.ManifestName)))!;

    public static TheoryData<string> MalformedInputs() =>
        [.. Manifest()["malformed"]!.AsArray().Select(entry => entry!["input"]!.GetValue<string>())];

    [Fact]
    public void Reading_every_accessor_of_a_large_file_is_linear_and_finds_each_one()
    {
        const int accessors = 200_000;
        var json = new System.Text.StringBuilder("{\"asset\":{\"version\":\"2.0\"},\"accessors\":[");
        for (int index = 0; index < accessors; index++)
            json.Append(index == 0 ? "" : ",").Append("{\"componentType\":5126,\"count\":").Append(index % 3 + 1).Append(",\"type\":\"SCALAR\"}");
        json.Append("]}");
        using GltfFile file = GltfFile.Read(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json.ToString())), null);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (int index = 0; index < accessors; index++)
            Assert.Equal(index % 3 + 1, file.ReadFloats(index).Length);
        clock.Stop();

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"reading {accessors} accessors took {clock.Elapsed}");
        Assert.Throws<InvalidDataException>(() => file.Item("accessors", accessors));
        Assert.Throws<InvalidDataException>(() => file.Item("meshes", 0));
    }

    [Fact]
    public void Choosing_every_mesh_of_a_large_file_by_name_is_linear_and_counts_repeated_names()
    {
        const int meshes = 100_000;
        var json = new System.Text.StringBuilder("{\"asset\":{\"version\":\"2.0\"},\"meshes\":[");
        for (int index = 0; index < meshes; index++)
            json.Append(index == 0 ? "" : ",").Append("{\"name\":\"m").Append(index == meshes - 1 ? 0 : index).Append("\"}");
        json.Append("]}");
        using GltfFile file = GltfFile.Read(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json.ToString())), null);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (int index = 1; index < meshes - 1; index++)
            Assert.Equal([index], file.IndicesNamed("meshes", "m" + index));
        clock.Stop();

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"choosing {meshes} meshes by name took {clock.Elapsed}");
        Assert.Equal([0, meshes - 1], file.IndicesNamed("meshes", "m0"));
        Assert.Empty(file.IndicesNamed("meshes", "absent"));
        Assert.Empty(file.IndicesNamed("animations", "m0"));
    }

    // Non-bare nodes, first bone and whether skins differ, per mesh of gltf_placements/placements.gltf.
    private static readonly (int Nodes, string? Bone, bool Differ)[] Placements =
        [(8, null, false), (7, "first", true), (8, null, false), (7, "second", true), (9, null, false)];

    [Fact]
    public void Threads_converting_from_one_file_get_each_meshs_placement()
    {
        for (int round = 0; round < 50; round++)
        {
            using GltfFile file = GltfFile.Read(FixtureFiles.PathOf("gltf_placements/placements.gltf"));
            Parallel.For(0, 8 * Placements.Length, at =>
            {
                int mesh = at % Placements.Length;
                (int nodes, string? bone, bool differ) = Placements[mesh];
                GltfMeshConversion result = GltfToMesh.Convert(file, new GltfMeshOptions { MeshIndex = mesh, AllowedLosses = GltfToMesh.LossNames });
                Assert.Equal(bone, result.Mesh.Bones.FirstOrDefault()?.Name);
                Assert.Equal(differ ? 2 : 1, result.Warnings.Count);
                Assert.Contains($"4 other meshes, {nodes} nodes with their transforms are", result.Warnings[0]);
            });
        }
    }

    // Cut by hand: header, JSON chunk header and JSON, then BIN's own 8-byte header.
    [Fact]
    public void A_buffer_is_the_glb_binary_chunk()
    {
        byte[] glb = File.ReadAllBytes(Path.Combine(FixtureFiles.Root, "gltf", "colours_normalized.glb"));
        int jsonLength = BitConverter.ToInt32(glb, 12);
        int binaryLength = BitConverter.ToInt32(glb, 20 + jsonLength);
        using GltfFile file = GltfFile.Read(new MemoryStream(glb), baseDirectory: null);
        Assert.Equal(glb.AsSpan(28 + jsonLength, binaryLength).ToArray(), file.Buffer(0).ToArray());
        Assert.Throws<InvalidDataException>(() => file.Buffer(1));
    }

    [Theory]
    [MemberData(nameof(MalformedInputs))]
    public void A_malformed_file_is_refused_as_invalid_data(string input)
    {
        foreach (bool leaveOut in new[] { false, true })
            Assert.Throws<InvalidDataException>(() => GltfToMesh.Convert(Path.Combine(FixtureFiles.Root, "gltf", input),
                new GltfMeshOptions { AllowedLosses = GltfToMesh.LossNames, LeaveOutUnusedVertices = leaveOut }));
    }

    [Fact]
    public void Attribute_numbers_are_plain_ascii_digits()
    {
        GltfMeshConversion conversion = GltfToMesh.Convert(Path.Combine(FixtureFiles.Root, "gltf", "odd", "attribute_names.glb"),
            new GltfMeshOptions { AllowedLosses = [GltfToMesh.CustomAttributes] });
        Assert.Equal([new ConversionLoss(GltfToMesh.CustomAttributes, GltfFixtureCatalog.OddAttributeNames.Count)], conversion.Losses);
    }

    private static GltfMeshConversion Converted(string name, BoneInfluenceTrim trim = BoneInfluenceTrim.Renormalize, string[]? allow = null,
        ColorProfile colourProfile = ColorProfile.Linear)
    {
        GltfCase gltfCase = GltfFixtureCatalog.Cases.Single(candidate => candidate.Name == name);
        using GltfFile file = GltfFile.Read(new MemoryStream(gltfCase.Build().Glb()), baseDirectory: null);
        return GltfToMesh.Convert(file, new GltfMeshOptions
        {
            MeshName = gltfCase.MeshName, AllowedLosses = allow ?? gltfCase.AllowedLosses, InfluenceTrim = trim, VertexColourProfile = colourProfile,
        });
    }

    [Fact]
    public void Vertices_are_mirrored_on_x_and_triangles_reversed()
    {
        Mesh mesh = Converted("quad_attributes").Mesh;

        Assert.Equal([new(-0f, 0, 0), new(-1, 0, 0), new(-1, 1, 0.25f), new(-0f, 1, -0.5f)], mesh.Positions);
        Assert.Equal(new Float3(-0f, 0.6f, 0.8f), mesh.Normals![1]);
        Assert.Equal([2, 1, 0, 3, 2, 0], mesh.Submeshes[0]!.Indices);
    }

    [Fact]
    public void Tangent_handedness_survives_the_mirror()
    {
        Mesh mesh = Converted("quad_attributes").Mesh;

        Assert.Equal(new Float4(-1, 0, 0, 1), mesh.Tangents![0]);
        Assert.Equal(new Float4(-0f, 0.8f, -0.6f, -1), mesh.Tangents![1]);
    }

    [Fact]
    public void V_is_flipped_and_normalized_texcoords_are_scaled()
    {
        Mesh quad = Converted("quad_attributes").Mesh;
        Mesh quantized = Converted("normalized_texcoords").Mesh;

        Assert.Equal([0f, 1f, 1f, 1f, 1f, 0f, 1e-7f, 1f - 0.3f], quad.UvChannels[0].Values);
        Assert.Equal([0f, 0f, 32768 / 65535f, 1f], quantized.UvChannels[0].Values[..4]);
        Assert.Equal(1f - 2f / 65535f, quantized.UvChannels[0].Values[7]);
        Assert.Equal([0f, 0f, 128 / 255f, 1f], quantized.UvChannels[1].Values[..4]);
    }

    [Fact]
    public void Uv_flip_rounding_is_refused_unless_allowed()
    {
        var refused = Assert.Throws<LossRefusedException>(() => Converted("normalized_texcoords", allow: []));

        ConversionLoss loss = Assert.Single(refused.Losses);
        Assert.Equal(GltfToMesh.UvFlipRounding, loss.Name);
        Assert.Equal(2, loss.Count);
    }

    [Fact]
    public void Colours_keep_their_values_under_the_linear_profile()
    {
        Mesh quad = Converted("quad_attributes").Mesh;
        Mesh normalized = Converted("colours_normalized").Mesh;

        Assert.Equal(ColorProfile.Linear, quad.ColorProfile);
        Assert.Equal(new Color(0, 0.04f, 0.0031f, 0.25f), quad.Colors![2]);
        Assert.Equal(new Color(0, 128 / 255f, 0, 1), normalized.Colors![1]);
    }

    [Fact]
    public void The_srgb_option_keeps_the_values_under_the_profile_the_import_reads()
    {
        Mesh quad = Converted("quad_attributes", colourProfile: ColorProfile.sRGB).Mesh;

        Assert.Equal(ColorProfile.sRGB, quad.ColorProfile);
        Assert.Equal(new Color(0, 0.04f, 0.0031f, 0.25f), quad.Colors![2]);
    }

    [Fact]
    public void Srgb_alpha_is_refused_for_glTF_colours()
    {
        Assert.Throws<ArgumentException>(() => Converted("quad_attributes", colourProfile: ColorProfile.sRGBAlpha));
        Assert.Throws<ArgumentException>(() => MeshToGltf.Convert(Converted("quad_attributes").Mesh, new MeshGltfOptions { VertexColourProfile = ColorProfile.sRGBAlpha }));
    }

    // Linear colours written for an sRGB file are encoded with the rounding reported and draw the same.
    [Fact]
    public void Linear_colours_written_for_an_srgb_file_are_encoded()
    {
        Mesh quad = Converted("quad_attributes").Mesh;
        var options = new MeshGltfOptions { VertexColourProfile = ColorProfile.sRGB, AllowedLosses = [MeshToGltf.ColourProfileRounding] };
        MeshGltfConversion written = MeshToGltf.Convert(quad, options);
        using GltfFile file = GltfFile.Read(new MemoryStream(written.Glb), baseDirectory: null);
        Mesh readBack = GltfToMesh.Convert(file, new GltfMeshOptions { VertexColourProfile = ColorProfile.sRGB }).Mesh;

        Assert.Equal([new ConversionLoss(MeshToGltf.ColourProfileRounding, quad.VertexCount)], written.Losses);
        Assert.Equal(ColorProfile.sRGB, readBack.ColorProfile);
        Assert.Equal(MeshToGltf.LinearToSrgb(0.04f), readBack.Colors![2].G);
        Assert.Equal(0.25f, readBack.Colors![2].A);
    }

    [Fact]
    public void Skin_names_bones_mirrors_bind_poses_and_sorts_influences()
    {
        Mesh mesh = Converted("skinned").Mesh;

        Assert.Equal(["Hips", "Spine", "nodes[2]"], mesh.Bones.Select(bone => bone.Name));
        Assert.Equal(-1f, mesh.Bones[1].BindPose.M13);
        Assert.Equal(0.25f, mesh.Bones[2].BindPose.M03);
        Assert.Equal(-MathF.Sin(MathF.PI / 6), mesh.Bones[2].BindPose.M02);
        Assert.Equal(MathF.Sin(MathF.PI / 6), mesh.Bones[2].BindPose.M20);
        Assert.Equal(new BoneBinding(0, -1, -1, -1, 1, 0, 0, 0), mesh.BoneBindings![0]);
        Assert.Equal(new BoneBinding(2, 1, 0, -1, 0.5f, 0.3f, 0.2f, 0), mesh.BoneBindings![2]);
        Assert.Equal(new BoneBinding(2, 1, -1, -1, 0.6f, 0.4f, 0, 0), mesh.BoneBindings![3]);
    }

    [Fact]
    public void More_than_four_influences_is_refused_unless_allowed()
    {
        var refused = Assert.Throws<LossRefusedException>(() => Converted("six_influences", allow: []));

        Assert.Equal([new ConversionLoss(GltfToMesh.BoneInfluencesOver4, 1)], refused.Losses);
    }

    [Fact]
    public void Trimmed_influences_are_renormalized_or_kept()
    {
        BoneBinding renormalized = Converted("six_influences").Mesh.BoneBindings![0];
        BoneBinding kept = Converted("six_influences", BoneInfluenceTrim.KeepWeights).Mesh.BoneBindings![0];

        Assert.Equal(new BoneBinding(0, 1, 2, 3, 0.3f, 0.25f, 0.2f, 0.1f), kept);
        Assert.Equal(new BoneBinding(0, 1, 2, 3, 0.3f, 0.25f, 0.2f, 0.1f).Normalized(), renormalized);
        Assert.Equal(new BoneBinding(4, 6, -1, -1, 0.7f, 0.3f, 0, 0), Converted("six_influences").Mesh.BoneBindings![2]);
    }

    [Fact]
    public void A_skin_without_inverse_bind_matrices_binds_with_identity()
    {
        Mesh mesh = Converted("skin_without_inverse_bind_matrices").Mesh;

        Assert.Equal(7, mesh.Bones.Count);
        Assert.All(mesh.Bones, bone => Assert.Equal(Float4x4.Identity, bone.BindPose));
    }

    [Fact]
    public void Morph_targets_become_named_blendshapes_with_mirrored_deltas()
    {
        Mesh mesh = Converted("morph_targets").Mesh;

        Assert.Equal(["Smile", "Blink"], mesh.BlendShapes.Select(shape => shape.Name));
        BlendShape smile = mesh.BlendShapes[0];
        Assert.True(smile.HasNormals);
        Assert.False(smile.HasTangents);
        Assert.Equal(new Float3(-0.2f, 0, 0.05f), smile.Frames.Single().PositionDeltas[1]);
        BlendShape blink = mesh.BlendShapes[1];
        Assert.Equal(1f, blink.Frames.Single().Weight);
        Assert.Equal([new(-0f, 0, 0), new(-0f, -0.25f, 0), new(-0f, 0, 0), new(-0.5f, 0, -0.75f)], blink.Frames.Single().PositionDeltas);
        Assert.Equal(new Float3(0.1f, 0, 0), blink.Frames.Single().TangentDeltas![3]);
    }

    [Fact]
    public void Primitives_become_submeshes_and_shared_attributes_share_vertices()
    {
        Mesh mesh = Converted("primitives").Mesh;

        Assert.Equal(20, mesh.VertexCount);
        Assert.Equal([2, 1, 0], mesh.Submeshes[0]!.Indices);
        Assert.Equal([6, 5, 4, 6, 7, 5, 8, 7, 6], mesh.Submeshes[1]!.Indices);
        Assert.Equal([3, 2, 0], mesh.Submeshes[2]!.Indices);
        Assert.Equal([9, 11, 10, 9, 12, 11, 9, 13, 12], mesh.Submeshes[3]!.Indices);
        Assert.Equal(new Submesh(SubmeshTopology.Points, [16, 14, 15, 14]).Indices, mesh.Submeshes[4]!.Indices);
        Assert.Equal(SubmeshTopology.Points, mesh.Submeshes[4]!.Topology);
        Assert.Equal([19, 18, 17], mesh.Submeshes[5]!.Indices);
    }

    [Fact]
    public void Every_unsupported_part_is_counted()
    {
        var refused = Assert.Throws<LossRefusedException>(() => Converted("lossy", allow: []));

        Assert.Equal(
        [
            new ConversionLoss(GltfToMesh.ColourSetsBeyondFirst, 1),
            new ConversionLoss(GltfToMesh.CustomAttributes, 1),
            new ConversionLoss(GltfToMesh.LinePrimitives, 1),
            new ConversionLoss(GltfToMesh.MorphTargetAttributes, 1),
            new ConversionLoss(GltfToMesh.UnskinnedJoints, 1),
        ], refused.Losses);
    }

    [Fact]
    public void Scene_parts_are_warned_about_and_a_mesh_is_chosen_by_name()
    {
        GltfMeshConversion conversion = Converted("scene_parts");

        Assert.Equal(4, conversion.Mesh.VertexCount);
        string warning = Assert.Single(conversion.Warnings);
        Assert.Contains("2 materials", warning);
        Assert.Contains("ResonitePackage", warning);
    }

    [Fact]
    public void A_chosen_skin_replaces_the_first_one_that_places_the_mesh()
    {
        TestGltf gltf = GltfFixtureCatalog.Skinned();
        gltf.Add("skins", new JsonObject { ["joints"] = new JsonArray(2, 1, 0) });
        gltf.Add("nodes", new JsonObject { ["name"] = "Second Body", ["mesh"] = 0, ["skin"] = 1 });
        using GltfFile file = GltfFile.Read(new MemoryStream(gltf.Glb()), null);

        GltfMeshConversion unset = GltfToMesh.Convert(file);
        GltfMeshConversion first = GltfToMesh.Convert(file, new GltfMeshOptions { SkinIndex = 0 });
        GltfMeshConversion second = GltfToMesh.Convert(file, new GltfMeshOptions { SkinIndex = 1 });
        GltfMeshConversion none = GltfToMesh.Convert(file, new GltfMeshOptions { SkinIndex = GltfMeshOptions.NoSkin, AllowedLosses = [GltfToMesh.UnskinnedJoints] });

        Assert.Contains(unset.Warnings, warning => warning.Contains("different skins"));
        Assert.DoesNotContain(first.Warnings.Concat(second.Warnings).Concat(none.Warnings), warning => warning.Contains("different skins"));
        Assert.Equal(unset.Mesh.Bones.Select(bone => bone.Name), first.Mesh.Bones.Select(bone => bone.Name));
        Assert.Equal(first.Mesh.Bones.Select(bone => bone.Name).Reverse(), second.Mesh.Bones.Select(bone => bone.Name));
        Assert.Empty(none.Mesh.Bones);
        Assert.Null(none.Mesh.BoneBindings);
        Assert.Equal(GltfToMesh.UnskinnedJoints, Assert.Single(none.Losses).Name);
        Assert.Throws<LossRefusedException>(() => GltfToMesh.Convert(file, new GltfMeshOptions { SkinIndex = GltfMeshOptions.NoSkin }));
        Assert.Throws<ArgumentException>(() => GltfToMesh.Convert(file, new GltfMeshOptions { SkinIndex = 2 }));
        Assert.Throws<ArgumentException>(() => GltfToMesh.Convert(file, new GltfMeshOptions { SkinIndex = -2 }));
    }

    [Fact]
    public void A_file_with_several_meshes_needs_a_choice()
    {
        using GltfFile file = GltfFile.Read(new MemoryStream(GltfFixtureCatalog.Cases.Single(candidate => candidate.Name == "scene_parts").Build().Glb()), null);

        Assert.Throws<ArgumentException>(() => GltfToMesh.Convert(file));
        Assert.Equal(3, GltfToMesh.Convert(file, new GltfMeshOptions { MeshIndex = 0 }).Mesh.VertexCount);
    }

    [Fact]
    public void An_unknown_loss_name_is_refused()
    {
        Assert.Throws<ArgumentException>(() => Converted("skinned", allow: ["no-such-loss"]));
    }

    [Theory]
    [MemberData(nameof(ContainerVariantFiles))]
    public void Gltf_with_separate_or_embedded_buffers_converts_like_the_glb(string relativePath, string glbRelativePath)
    {
        GltfCase gltfCase = GltfFixtureCatalog.Cases.Single(candidate => candidate.Name + ".glb" == Path.GetFileName(glbRelativePath));
        Mesh fromFile = GltfToMesh.Convert(FixtureFiles.PathOf(relativePath), new GltfMeshOptions { AllowedLosses = gltfCase.AllowedLosses }).Mesh;

        Assert.Equal(MeshXFormat.ToArray(Converted(gltfCase.Name).Mesh, AssetEncoding.Plain), MeshXFormat.ToArray(fromFile, AssetEncoding.Plain));
    }

    public static TheoryData<string, string> ContainerVariantFiles()
    {
        var data = new TheoryData<string, string>();
        foreach (string name in GltfFixtureCatalog.ContainerVariants)
        {
            data.Add($"gltf/{name}.gltf", $"gltf/{name}.glb");
            data.Add($"gltf/{name}.embedded.gltf", $"gltf/{name}.glb");
        }
        return data;
    }

    [Fact]
    public void Leaving_out_unused_vertices_is_linear_in_the_number_of_primitives()
    {
        static double Fastest(int primitives)
        {
            byte[] glb = OwnAccessorsPerPrimitive(primitives);
            double fastest = double.MaxValue;
            for (int run = 0; run < 3; run++)
            {
                using GltfFile file = GltfFile.Read(new MemoryStream(glb), baseDirectory: null);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                GltfMeshConversion conversion = GltfToMesh.Convert(file, new GltfMeshOptions { LeaveOutUnusedVertices = true });
                fastest = Math.Min(fastest, clock.Elapsed.TotalSeconds);
                Assert.Equal(primitives, conversion.UnusedVerticesLeftOut);
            }
            return fastest;
        }

        double small = Fastest(1_000);
        double large = Fastest(10_000);

        Assert.True(large < small * 30 + 0.2, $"1,000 primitives took {small:F3} s and 10,000 took {large:F3} s");
    }

    [Fact]
    public void Reading_a_glb_allocates_little_more_than_the_file_and_its_binary_chunk()
    {
        var gltf = new TestGltf();
        gltf.Floats(new float[3 * 1_000_000], "VEC3");
        byte[] glb = gltf.Glb();

        long before = GC.GetAllocatedBytesForCurrentThread();
        using GltfFile file = GltfFile.Read(new MemoryStream(glb), baseDirectory: null);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < glb.Length * 2.5, $"reading {glb.Length} bytes allocated {allocated}");
    }

    // One mesh whose primitives each name their own accessors over the same three of four vertices.
    private static byte[] OwnAccessorsPerPrimitive(int primitives)
    {
        var gltf = new TestGltf();
        gltf.Floats([0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0], "VEC3");
        gltf.Integers(TestGltf.UnsignedShort, [0, 1, 2], "SCALAR");
        var positions = (JsonObject)gltf.Array("accessors")[0]!;
        var indices = (JsonObject)gltf.Array("accessors")[1]!;
        var list = new JsonArray();
        for (int primitive = 0; primitive < primitives; primitive++)
        {
            int position = gltf.Add("accessors", (JsonObject)positions.DeepClone());
            int index = gltf.Add("accessors", (JsonObject)indices.DeepClone());
            list.Add(new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = position }, ["indices"] = index });
        }
        gltf.Add("meshes", new JsonObject { ["primitives"] = list });
        return gltf.Glb();
    }

    [Theory]
    [MemberData(nameof(UnusedCaseNames))]
    public void Leaving_out_unused_vertices_matches_its_fixture_and_counts_them(string name)
    {
        UnusedVertexCase unusedCase = GltfFixtureCatalog.UnusedVertices.Single(candidate => candidate.Name == name);
        GltfMeshConversion conversion = GltfToMesh.Convert(FixtureFiles.PathOf($"gltf/{name}.glb"),
            new GltfMeshOptions { AllowedLosses = unusedCase.AllowedLosses, LeaveOutUnusedVertices = true });

        Assert.Equal(unusedCase.LeftOut, conversion.UnusedVerticesLeftOut);
        Assert.Equal(File.ReadAllBytes(FixtureFiles.PathOf($"gltf/{name}.unused.plain.meshx")), MeshXFormat.ToArray(conversion.Mesh, AssetEncoding.Plain));
    }

    // The default conversion, reduced here by hand to the vertices its submeshes and the lines name.
    [Fact]
    public void What_stays_keeps_its_order_and_values()
    {
        string path = FixtureFiles.PathOf("gltf/shared_vertices_partly_used.glb");
        string[] allowed = [GltfToMesh.BoneInfluencesOver4, GltfToMesh.LinePrimitives];
        Mesh full = GltfToMesh.Convert(path, new GltfMeshOptions { AllowedLosses = allowed }).Mesh;
        Mesh kept = GltfToMesh.Convert(path, new GltfMeshOptions { AllowedLosses = allowed, LeaveOutUnusedVertices = true }).Mesh;

        int[] used = [1, 3, 5, 6, 8, 9, 10, 13, 15, 16];
        T[] Pick<T>(T[] values, int width = 1) => [.. used.SelectMany(vertex => values.Skip(vertex * width).Take(width))];

        Assert.Equal(Pick(full.Positions), kept.Positions);
        Assert.Equal(Pick(full.Normals!), kept.Normals);
        Assert.Equal(Pick(full.Tangents!), kept.Tangents);
        Assert.Equal(Pick(full.Colors!), kept.Colors);
        Assert.Equal(Pick(full.BoneBindings!), kept.BoneBindings);
        Assert.Equal(full.UvChannels.Count, kept.UvChannels.Count);
        foreach ((UvChannel before, UvChannel after) in full.UvChannels.Zip(kept.UvChannels))
            Assert.Equal(Pick(before.Values, before.Dimension), after.Values);
        Assert.Equal(full.BlendShapes.Count, kept.BlendShapes.Count);
        foreach ((BlendShape before, BlendShape after) in full.BlendShapes.Zip(kept.BlendShapes))
            Assert.Equal(Pick(before.Frames[0].PositionDeltas), after.Frames[0].PositionDeltas);
        Assert.Equal(full.Submeshes.Count, kept.Submeshes.Count);
        foreach ((Submesh? before, Submesh? after) in full.Submeshes.Zip(kept.Submeshes))
            Assert.Equal(before!.Indices, after!.Indices.Select(index => used[index]));
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void A_mesh_that_uses_every_vertex_is_the_same_with_the_option(string name)
    {
        GltfCase gltfCase = GltfFixtureCatalog.Cases.Single(candidate => candidate.Name == name);
        GltfMeshConversion conversion = GltfToMesh.Convert(FixtureFiles.PathOf($"gltf/{name}.glb"),
            new GltfMeshOptions { AllowedLosses = gltfCase.AllowedLosses, MeshName = gltfCase.MeshName, LeaveOutUnusedVertices = true });

        Assert.Equal(0, conversion.UnusedVerticesLeftOut);
        Assert.Equal(MeshXFormat.ToArray(Converted(name).Mesh, AssetEncoding.Plain), MeshXFormat.ToArray(conversion.Mesh, AssetEncoding.Plain));
    }

    public static TheoryData<string> UnusedCaseNames() => [.. GltfFixtureCatalog.UnusedVertices.Select(unusedCase => unusedCase.Name)];

    public static TheoryData<string> CaseNames() => [.. GltfFixtureCatalog.Cases.Select(gltfCase => gltfCase.Name)];

    private static Mesh WithMirroredSpine()
    {
        Mesh mesh = Converted("skinned").Mesh;
        Float4x4 pose = mesh.Bones[1].BindPose;
        mesh.Bones[1] = mesh.Bones[1] with { BindPose = pose with { M00 = -pose.M00, M10 = -pose.M10, M20 = -pose.M20, M30 = -pose.M30 } };
        return mesh;
    }

    private static (ImportChecks.ImportCheckReport Report, Mesh ReadBack) WrittenAndRead(Mesh mesh, bool bakeJointMirrors)
    {
        using GltfFile file = GltfFile.Read(new MemoryStream(MeshToGltf.Convert(mesh, new MeshGltfOptions { BakeJointMirrors = bakeJointMirrors }).Glb), null);
        return (ImportChecks.GltfImportCheck.Check(file), GltfToMesh.Convert(file).Mesh);
    }

    [Fact]
    public void A_mirrored_joint_is_written_with_a_frame_that_does_not_mirror()
    {
        Mesh mesh = WithMirroredSpine();
        (ImportChecks.ImportCheckReport report, Mesh readBack) = WrittenAndRead(mesh, bakeJointMirrors: true);
        Float4x4 pose = mesh.Bones[1].BindPose;

        Assert.DoesNotContain(report.Findings, finding => finding.Id == ImportChecks.GltfImportCheck.NegativeScaleNode);
        Assert.Equal(mesh.Bones[0], readBack.Bones[0]);
        Assert.Equal(mesh.Bones[2], readBack.Bones[2]);
        Assert.Equal(pose with { M00 = -pose.M00, M01 = -pose.M01, M02 = -pose.M02, M03 = -pose.M03 }, readBack.Bones[1].BindPose);
    }

    [Fact]
    public void Without_the_bake_a_mirrored_joint_is_written_as_it_is()
    {
        Mesh mesh = WithMirroredSpine();
        (ImportChecks.ImportCheckReport report, Mesh readBack) = WrittenAndRead(mesh, bakeJointMirrors: false);

        ImportChecks.ImportFinding finding = Assert.Single(report.Findings, finding => finding.Id == ImportChecks.GltfImportCheck.NegativeScaleNode);
        Assert.Equal(["Spine"], finding.Names);
        Assert.Equal(mesh.Bones, readBack.Bones);
    }

    // MeshX to glb and back gives the same MeshX bytes, apart from the UV rounding the writer reports.
    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Converted_meshes_survive_glb_and_back(string name)
    {
        Mesh original = Converted(name).Mesh;
        MeshGltfConversion written = MeshToGltf.Convert(original, new MeshGltfOptions { AllowedLosses = [MeshToGltf.UvFlipRounding] });
        using GltfFile file = GltfFile.Read(new MemoryStream(written.Glb), null);
        Mesh readBack = GltfToMesh.Convert(file, new GltfMeshOptions { AllowedLosses = [GltfToMesh.UvFlipRounding] }).Mesh;

        if (written.Losses.Count == 0)
        {
            Assert.Equal(MeshXFormat.ToArray(original, AssetEncoding.Plain), MeshXFormat.ToArray(readBack, AssetEncoding.Plain));
            return;
        }
        Assert.Equal([MeshToGltf.UvFlipRounding], written.Losses.Select(loss => loss.Name));
        Assert.Equal(original.Positions, readBack.Positions);
        for (int channel = 0; channel < original.UvChannels.Count; channel++)
            for (int index = 0; index < original.UvChannels[channel].Values.Length; index++)
                Assert.True(Math.Abs(original.UvChannels[channel].Values[index] - readBack.UvChannels[channel].Values[index]) <= 1f / (1 << 24));
    }

    [Fact]
    public void A_non_finite_number_in_the_glb_json_is_refused()
    {
        Mesh triangle = FixtureCatalog.Meshes["triangle"]();
        triangle.Positions[0] = new Float3(float.NaN, 0f, 0f);
        Assert.Throws<InvalidDataException>(() => MeshToGltf.Convert(triangle));
    }

    [Fact]
    public void A_plain_meshx_survives_glb_and_back_exactly()
    {
        Mesh triangle = FixtureCatalog.Meshes["triangle"]();
        using GltfFile file = GltfFile.Read(new MemoryStream(MeshToGltf.Convert(triangle).Glb), null);

        Assert.Equal(MeshXFormat.ToArray(triangle, AssetEncoding.Plain), MeshXFormat.ToArray(GltfToMesh.Convert(file).Mesh, AssetEncoding.Plain));
    }

    [Fact]
    public void Meshx_parts_glb_cannot_hold_are_counted()
    {
        var fullStatic = Assert.Throws<LossRefusedException>(() => MeshToGltf.Convert(FixtureCatalog.Meshes["full_static"]()));
        var blendShapes = Assert.Throws<LossRefusedException>(() => MeshToGltf.Convert(FixtureCatalog.Meshes["skinned_blendshapes"]()));

        Assert.Equal(
        [
            new ConversionLoss(MeshToGltf.ColourProfileRounding, 5),
            new ConversionLoss(MeshToGltf.EmptySubmeshSlots, 1),
            new ConversionLoss(MeshToGltf.EmptyUvChannels, 2),
            new ConversionLoss(MeshToGltf.UvChannels3D4D, 2),
        ], fullStatic.Losses);
        Assert.Equal([new ConversionLoss(MeshToGltf.BlendShapeFrames, 2)], blendShapes.Losses.Where(loss => loss.Name == MeshToGltf.BlendShapeFrames));
    }
}
