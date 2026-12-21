using Resonite.Assets.Meshes;
using Resonite.Assets.Packages;

namespace Resonite.Assets.Cli;

public static class CommandLine
{
    public const int Succeeded = 0;
    public const int Failed = 1;
    public const int Misused = 2;

    private const string Usage = """
        usage:
          resonite-assets info <file>
          resonite-assets convert <input> <output> [--encoding plain|lz4|lzma|brotli]
          resonite-assets package tree <package> [<output>]
          resonite-assets package extract <package> <folder>
          resonite-assets package pack <folder> <package>
          resonite-assets image decode <file> | image to-png <input> <output.png> | image to-dds <input> <output.dds> [--storage bgra8|rgba16f|rgba32f] [--filter NAME] [--edge wrap|clamp] [--colour-space srgb|linear] [--normal-map] [--alpha-cutoff N] | image atlas <file>
          resonite-assets unity package <file.unitypackage>
          resonite-assets unity documents <file> | unity meta <file.meta> | unity material <file.mat> | unity documents-each <list file> | unity materials-each <list file> | unity texture-importer <file.meta> | unity texture-importers-each <list file> | unity human-description <file.meta> | unity human-descriptions-each <list file> | unity mesh <file.asset> | unity meshes-each <list file> | unity mesh-to-meshx <file.asset> <out.meshx> [--bone-names <file> | --bone-paths <file>] [--vertex-colours linear|srgb]
          resonite-assets check <model> [--import-vertex-colours] [--fixed ID[,ID]] [--fail-on ID[,ID]] [--expect-materials <file.json>] [--accept-strip NAME] [--accept-strips-below UNITS] [--blender <blender.exe>]

        The extension names the format: .meshx, .animx, .animj, .bson, .json (data tree as typed JSON),
        .brson, .lz4bson, .7zbson (data tree files) and .resonitepackage.
        convert stays within one kind: mesh to mesh, animation to animation, data tree to data tree.
        check reads .glb, .gltf, .fbx or .blend and prints what Resonite's model import does to it; exit 3 means it would not import.
        """;

    public static int Run(string[] args, TextWriter output, TextWriter errors)
    {
        try
        {
            switch (args)
            {
                case ["image", .. var imageArguments]:
                    return ImageCommands.Run(imageArguments, output);
                case ["unity", .. var unityArguments]:
                    return UnityCommands.Run(unityArguments, output);
                case ["check", var model, .. var options]:
                    return ModelCheck.Run(model, options, output);
                case ["info", var path]:
                    Describe.File(path, output);
                    return Succeeded;
                case ["convert", var input, var target, .. var options]:
                    Encoding? encoding = EncodingOption(options);
                    CheckConvertible(input, target, encoding);
                    WriteWhole(target, staged => Convert(input, staged, encoding));
                    return Succeeded;
                case ["package", "tree", var package]:
                    using (ResonitePackage opened = ResonitePackage.Open(package))
                        output.WriteLine(DataTrees.DataTreeJson.ToJson(opened.ReadMainTree()));
                    return Succeeded;
                case ["package", "tree", var package, var target]:
                    if (AssetFiles.KindOf(AssetFiles.FormatOf(target)) != AssetKind.DataTree)
                        throw new UsageException($"{Path.GetFileName(target)} is not a data tree format.");
                    using (ResonitePackage opened = ResonitePackage.Open(package))
                        WriteWhole(target, staged => AssetFiles.WriteDataTree(staged, opened.ReadMainTree(), encoding: null));
                    return Succeeded;
                case ["package", "extract", var package, var folder]:
                    using (ResonitePackage opened = ResonitePackage.Open(package))
                        PackageFolder.Extract(opened, folder);
                    return Succeeded;
                case ["package", "pack", var folder, var package]:
                    WriteWhole(package, staged =>
                    {
                        using FileStream file = File.Create(staged);
                        PackageFolder.Pack(folder, file);
                    });
                    return Succeeded;
                default:
                    errors.Write(Usage);
                    return Misused;
            }
        }
        catch (UsageException exception)
        {
            errors.WriteLine(exception.Message);
            return Misused;
        }
        // Past argument checking, anything thrown is a file that could not be read or written.
        catch (Exception exception)
        {
            errors.WriteLine(exception.Message);
            return Failed;
        }
    }

    // Checked before the input is opened, so a bad argument exits 2 even when the input is broken.
    private static void CheckConvertible(string input, string target, Encoding? encoding)
    {
        AssetKind kind = AssetFiles.KindOf(AssetFiles.FormatOf(input));
        if (kind != AssetFiles.KindOf(AssetFiles.FormatOf(target)))
            throw new UsageException($"{Path.GetFileName(input)} and {Path.GetFileName(target)} hold different kinds of asset.");
        if (kind == AssetKind.Package)
            throw new UsageException("Packages are rebuilt with 'package extract' and 'package pack'.");
        AssetFiles.CheckEncodingFits(target, encoding);
    }

    // A failed write leaves no file behind.
    internal static void WriteWhole(string target, Action<string> write)
    {
        string staged = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(target))!, $".{Guid.NewGuid():N}{Path.GetExtension(target)}");
        try
        {
            write(staged);
            File.Move(staged, target, overwrite: true);
        }
        finally
        {
            File.Delete(staged);
        }
    }

    private static void Convert(string input, string target, Encoding? encoding)
    {
        switch (AssetFiles.KindOf(AssetFiles.FormatOf(input)))
        {
            case AssetKind.Mesh:
                AssetFiles.WriteMesh(target, MeshXFormat.Read(input), encoding);
                break;
            case AssetKind.Animation:
                AssetFiles.WriteAnimation(target, AssetFiles.ReadAnimation(input), encoding);
                break;
            case AssetKind.DataTree:
                AssetFiles.WriteDataTree(target, AssetFiles.ReadDataTree(input), encoding);
                break;
        }
    }

    private static Encoding? EncodingOption(string[] options) => options switch
    {
        [] => null,
        ["--encoding", var name] => AssetFiles.ParseEncoding(name),
        _ => throw new UsageException($"Unknown options: {string.Join(' ', options)}"),
    };
}
