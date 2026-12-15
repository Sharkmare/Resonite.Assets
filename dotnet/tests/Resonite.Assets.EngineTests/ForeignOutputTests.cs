using Xunit.Abstractions;
#if ENGINE && FOREIGN
using Resonite.Assets.DataTrees;
using Resonite.Assets.Packages;
using EngineAnimJ = Elements.Assets.AnimJImporter;
using EngineAnimX = Elements.Assets.AnimX;
using EngineDataTrees = Elements.Core.DataTreeConverter;
using EngineMeshX = Elements.Assets.MeshX;
#endif

namespace Resonite.Assets.EngineTests;

// RESONITE_ASSETS_FOREIGN is the output of `conformance/run_conformance.py --keep`, one folder per language. It is read at build time to decide whether this test runs.
public class ForeignOutputTests(ITestOutputHelper output)
{
#if ENGINE && FOREIGN
    [Fact]
    public void Engine_reads_what_every_language_wrote()
    {
        string root = Environment.GetEnvironmentVariable("RESONITE_ASSETS_FOREIGN")!;
        var failures = new List<string>();
        foreach (string languageFolder in Directory.GetDirectories(root).Order(StringComparer.Ordinal))
        {
            int checkedFiles = 0;
            foreach (string file in Directory.EnumerateFiles(languageFolder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                string relative = Path.GetRelativePath(languageFolder, file).Replace(Path.DirectorySeparatorChar, '/');
                if (ReadWithEngine(file, relative) is not { } read)
                    continue;
                checkedFiles++;
                try
                {
                    if (!read.Engine().AsSpan().SequenceEqual(read.Expected))
                        failures.Add($"{Path.GetFileName(languageFolder)}/{relative}: the engine reads different content");
                }
                catch (Exception exception)
                {
                    failures.Add($"{Path.GetFileName(languageFolder)}/{relative}: the engine refused it: {exception.Message}");
                }
            }
            output.WriteLine($"{Path.GetFileName(languageFolder)}: {checkedFiles} files read by the engine");
        }
        foreach (string failure in failures)
            output.WriteLine($"  {failure}");
        Assert.Empty(failures);
    }

    private static (Func<byte[]> Engine, byte[] Expected)? ReadWithEngine(string file, string relative)
    {
        string folder = relative.Split('/')[0];
        string extension = Path.GetExtension(file);
        return (folder, extension) switch
        {
            ("meshx", ".meshx") => (() => new EngineMeshX(file).SaveToArray(EngineMeshX.Encoding.Plain), Golden(Fixtures.PlainSibling(relative))),
            ("animx", ".animx") => (() => EncodeAnimation(file), Golden(Fixtures.PlainSibling(relative))),
            ("animj", ".animj") => (() => Fixtures.Encode(EngineAnimJ.ImportFromFile(file), EngineAnimX.Encoding.Plain),
                Golden(Path.ChangeExtension(relative, ".imported.plain.animx"))),
            ("datatree", ".brson" or ".lz4bson" or ".7zbson") => (() => EngineBson(EngineDataTrees.Load(file)),
                EngineResaved(Path.ChangeExtension(relative, ".bson"))),
            ("package", ".resonitepackage") => (() => EngineBson(EngineDataTrees.LoadAuto(new MemoryStream(MainAsset(file)))),
                EngineResaved("datatree/every_value_kind.bson")),
            _ => null,
        };
    }

    private static byte[] EncodeAnimation(string file)
    {
        using FileStream stream = File.OpenRead(file);
        return Fixtures.Encode(new EngineAnimX(stream), EngineAnimX.Encoding.Plain);
    }

    private static byte[] EngineBson(Elements.Core.DataTreeDictionary tree)
    {
        using var bson = new MemoryStream();
        EngineDataTrees.ToRawBSON(tree, bson);
        return bson.ToArray();
    }

    private static byte[] MainAsset(string packagePath)
    {
        using ResonitePackage package = ResonitePackage.Open(packagePath);
        return package.ReadAsset(package.MainAssetSignature());
    }

    private static byte[] Golden(string relative) => File.ReadAllBytes(Fixtures.PathOf(relative));

    private static byte[] EngineResaved(string goldenBson) => Bson.Write(Fixtures.AsEngineResaves(Bson.Read(Golden(goldenBson))));
#else
    [Fact(Skip = "Needs a Resonite install and RESONITE_ASSETS_FOREIGN set when building; see conformance/README.md.")]
    public void Foreign_output() => output.WriteLine("skipped");
#endif
}
