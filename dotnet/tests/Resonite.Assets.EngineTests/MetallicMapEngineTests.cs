#if ENGINE
using System.Reflection;
using Elements.Assets;
using Elements.Core;
using Resonite.Assets.Textures;
using Renderite.Shared;

namespace Resonite.Assets.EngineTests;

/// <summary>Compares the metallic map with ModelImportSettings.PBS's pixel delegate run on engine bitmaps.</summary>
// Only bilinear rounding (about 1e-7) remains on a uniform image, so 1e-6 tells channels apart.
public class MetallicMapEngineTests
{
    private const int Size = 4;
    private const float Occlusion = 0.3f;
    private const float Roughness = 0.6f;
    private const float Metallic = 0.8f;

    // `ModelImportSettings.PBS()` closes the generic closure with PBS_Metallic and PBS_Specular.
    private static Type CompositionClosure()
    {
        Type open = Nested(EngineLibraries.FrooxEngine.GetType("FrooxEngine.ModelImportSettings")!)
            .Single(type => type.GetField("metallicTex") is not null && type.GetField("roughnessTex") is not null);
        return open.MakeGenericType(EngineLibraries.FrooxEngine.GetType("FrooxEngine.PBS_Metallic")!, EngineLibraries.FrooxEngine.GetType("FrooxEngine.PBS_Specular")!);
    }

    private static IEnumerable<Type> Nested(Type type)
    {
        foreach (Type nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
        {
            yield return nested;
            foreach (Type inner in Nested(nested))
                yield return inner;
        }
    }

    // The engine's composition with the given images in its metallic and roughness slots.
    private static Bitmap2D EngineComposition(Bitmap2D? metallicImage, Bitmap2D? roughnessImage)
    {
        Type closureType = CompositionClosure();
        object closure = Activator.CreateInstance(closureType, nonPublic: true)!;
        closureType.GetField("metallicTex")!.SetValue(closure, metallicImage);
        closureType.GetField("roughnessTex")!.SetValue(closure, roughnessImage);
        MethodInfo pixel = closureType.GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
            .Single(method => method.ReturnType == typeof(color) && method.GetParameters() is [{ ParameterType: var uv }] && uv == typeof(float2));
        var generator = (Func<float2, color>)pixel.CreateDelegate(typeof(Func<float2, color>), closure);
        var output = new Bitmap2D(Size, Size, TextureFormat.RGBAFloat, mipmaps: false, ColorProfile.Linear);
        output.ForEachPixelUV(generator);
        return output;
    }

    private static Bitmap2D Uniform(color value)
    {
        var image = new Bitmap2D(Size, Size, TextureFormat.RGBAFloat, mipmaps: false, ColorProfile.Linear);
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
                image.SetPixel(x, y, in value);
        return image;
    }

    private static float[] Pixels(Bitmap2D image) =>
        [.. Enumerable.Range(0, Size * Size).SelectMany(index => { color value = image.GetPixel(index % Size, index / Size); return new[] { value.r, value.g, value.b, value.a }; })];

    private const float SamplingRounding = 1e-6f;

    private static void AssertSameLayout(float[] engine, float[] ours)
    {
        Assert.Equal(engine.Length, ours.Length);
        for (int index = 0; index < engine.Length; index++)
            Assert.True(MathF.Abs(engine[index] - ours[index]) <= SamplingRounding, $"Value {index}: engine {engine[index]}, ours {ours[index]}.");
    }

    private static RgbaImage GltfPacked() =>
        new(Size, Size, [.. Enumerable.Repeat(new[] { Occlusion, Roughness, Metallic, 1f }, Size * Size).SelectMany(texel => texel)]);

    // Metallic in its own image, roughness in red of its own: what the engine's composition expects.
    [Fact]
    public void TheMapHasTheLayoutTheEngineBuildsFromSeparateImages()
    {
        Bitmap2D engine = EngineComposition(Uniform(new color(Metallic, Metallic, Metallic, 1f)), Uniform(new color(Roughness, 0f, 0f, 1f)));

        AssertSameLayout(Pixels(engine), MetallicMap.FromGltfMetallicRoughness(GltfPacked()).Pixels);
    }

    // The import loads only the roughness slot's image, the packed texture, and leaves metallic null.
    [Fact]
    public void MatchingTheImportGivesWhatTheImportBuilds()
    {
        Bitmap2D engine = EngineComposition(null, Uniform(new color(Occlusion, Roughness, Metallic, 1f)));
        RgbaImage ours = MetallicMap.FromGltfMetallicRoughness(GltfPacked(), new GltfMetallicMapOptions { MatchImport = true });

        AssertSameLayout(Pixels(engine), ours.Pixels);
        Assert.NotEqual(MetallicMap.FromGltfMetallicRoughness(GltfPacked()).Pixels, ours.Pixels);
    }
}
#endif
