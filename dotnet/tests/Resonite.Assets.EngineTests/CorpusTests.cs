using Xunit.Abstractions;
#if ENGINE && CORPUS
using Resonite.Assets.Compression;
using Resonite.Assets.DataTrees;
using Resonite.Assets.Packages;
using EngineAnimX = Elements.Assets.AnimX;
using EngineDataTrees = Elements.Core.DataTreeConverter;
using EngineMeshX = Elements.Assets.MeshX;
using OurAnimX = Resonite.Assets.Animations.AnimXFormat;
using OurMeshX = Resonite.Assets.Meshes.MeshXFormat;
#endif

namespace Resonite.Assets.EngineTests;

// Real files from disk: RESONITE_ASSETS_CORPUS lists folders (separated by ';'), searched recursively. RESONITE_ASSETS_CORPUS_LIMIT caps the files checked per kind (default 300). RESONITE_ASSETS_CORPUS_MAX_MB skips any asset stored larger than that (default 32): a saved world's tree decodes to tens of millions of nodes, and holding the engine's copy beside ours runs to tens of gigabytes. Both folders and limits are read at build time to decide whether these tests run, and at run time for the values.
public class CorpusTests(ITestOutputHelper output)
{
#if ENGINE && CORPUS
    private enum Outcome
    {
        Identical,
        Different,
        TooLarge,
    }

    private static readonly long MaxBytes =
        (long.TryParse(Environment.GetEnvironmentVariable("RESONITE_ASSETS_CORPUS_MAX_MB"), out long megabytes) ? megabytes : 32) << 20;

    [Fact]
    public void Meshes_decode_to_what_the_engine_decodes() => CheckEach("*.meshx", path =>
    {
        if (new FileInfo(path).Length > MaxBytes)
            return Outcome.TooLarge;
        byte[] engine = Engine(() => new EngineMeshX(path).SaveToArray(EngineMeshX.Encoding.Plain));
        byte[] ours = OurMeshX.ToArray(OurMeshX.Read(path), AssetEncoding.Plain);
        return Compare(engine, ours);
    });

    [Fact]
    public void Animations_decode_to_what_the_engine_decodes() => CheckEach("*.animx", path =>
    {
        if (new FileInfo(path).Length > MaxBytes)
            return Outcome.TooLarge;
        byte[] engine = Engine(() =>
        {
            using FileStream file = File.OpenRead(path);
            using var encoded = new MemoryStream();
            new EngineAnimX(file).Encode(encoded, EngineAnimX.Encoding.Plain);
            return encoded.ToArray();
        });
        return Compare(engine, OurAnimX.ToArray(OurAnimX.Read(path), AssetEncoding.Plain));
    });

    [Fact]
    public void Package_main_trees_decode_to_what_the_engine_decodes() => CheckEach("*.resonitepackage", path =>
    {
        using ResonitePackage package = ResonitePackage.Open(path);
        byte[] asset = package.ReadAsset(package.MainAssetSignature());
        if (asset.Length > MaxBytes)
            return Outcome.TooLarge;
        byte[] engine = Engine(() =>
        {
            using var engineBson = new MemoryStream();
            EngineDataTrees.ToRawBSON(EngineDataTrees.LoadAuto(new MemoryStream(asset)), engineBson);
            return engineBson.ToArray();
        });
        return Compare(engine, Bson.Write(Fixtures.AsEngineResaves(DataTreeFile.Read(new MemoryStream(asset)))));
    });

    // Any exception from the engine counts as the engine refusing the file, and the file is skipped.
    private static byte[] Engine(Func<byte[]> readWithEngine)
    {
        try
        {
            return readWithEngine();
        }
        catch (Exception exception)
        {
            throw new EngineRefusedException(exception);
        }
    }

    private sealed class EngineRefusedException(Exception inner) : Exception(inner.Message, inner);

    private static Outcome Compare(byte[] engine, byte[] ours)
        => engine.AsSpan().SequenceEqual(ours) ? Outcome.Identical : Outcome.Different;

    private void CheckEach(string pattern, Func<string, Outcome> compareWithEngine)
    {
        int limit = int.TryParse(Environment.GetEnvironmentVariable("RESONITE_ASSETS_CORPUS_LIMIT"), out int parsed) ? parsed : 300;
        string[] folders = (Environment.GetEnvironmentVariable("RESONITE_ASSETS_CORPUS") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries);
        var walk = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var files = folders.SelectMany(folder => Directory.EnumerateFiles(folder, pattern, walk)).Take(limit).ToList();
        var mismatches = new List<string>();
        int engineRefused = 0, tooLarge = 0;
        foreach (string file in files)
        {
            Outcome outcome;
            try
            {
                outcome = compareWithEngine(file);
            }
            catch (EngineRefusedException)
            {
                engineRefused++;
                continue;
            }
            if (outcome == Outcome.Different)
                mismatches.Add(file);
            else if (outcome == Outcome.TooLarge)
                tooLarge++;
        }
        int identical = files.Count - mismatches.Count - engineRefused - tooLarge;
        output.WriteLine($"{pattern}: {files.Count} files, {identical} identical, {mismatches.Count} different, {engineRefused} the engine itself refused, {tooLarge} skipped as larger than {MaxBytes >> 20} MB.");
        foreach (string mismatch in mismatches.Take(20))
            output.WriteLine($"  differs: {mismatch}");
        Assert.NotEmpty(files);
        Assert.Empty(mismatches);
    }
#else
    [Fact(Skip = "Needs a Resonite install and RESONITE_ASSETS_CORPUS set when building.")]
    public void Corpus() => output.WriteLine("skipped");
#endif
}
