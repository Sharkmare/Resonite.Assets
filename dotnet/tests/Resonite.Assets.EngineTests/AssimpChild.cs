using System.Diagnostics;

namespace Resonite.Assets.EngineTests;

// The test assembly run as a program imports one file through the engine's Assimp and exits 0, so an import that
// crashes the process can be observed from outside it.
public static class AssimpChild
{
    private const string Verb = "import-child";

    public static int Main(string[] args)
    {
        if (args.Length != 2 || args[0] != Verb)
            return 2;
#if ENGINE
        using var context = new Assimp.AssimpContext { Scale = 1f };
        context.ImportFile(args[1], GltfEngineTests.ImporterFlags);
        return 0;
#else
        return 3;
#endif
    }

    public static int ExitCodeOf(string path)
    {
        string assembly = typeof(AssimpChild).Assembly.Location;
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "exec", assembly, Verb, path })
            start.ArgumentList.Add(argument);
        using Process child = Process.Start(start)!;
        child.StandardOutput.ReadToEnd();
        child.StandardError.ReadToEnd();
        child.WaitForExit();
        return child.ExitCode;
    }
}
