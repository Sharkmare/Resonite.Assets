using System.Diagnostics;
using System.Globalization;

namespace Resonite.Assets.EngineTests;

// The test assembly run as a program imports one file through the engine's Assimp, set up as ModelImporter.ImportModelAsync
// sets it up, and exits 0, so an import that crashes the process can be observed from outside it.
public static class AssimpChild
{
    private const string Verb = "import-child";

    public static int Main(string[] args)
    {
        if (args.Length != 3 || args[0] != Verb || !int.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int flags))
            return 2;
#if ENGINE
        using var context = new Assimp.AssimpContext { Scale = 1f };
        context.SetConfig(new Assimp.Configs.NormalSmoothingAngleConfig(66f));
        context.SetConfig(new Assimp.Configs.TangentSmoothingAngleConfig(10f));
        context.ImportFile(args[1], (Assimp.PostProcessSteps)flags);
        return 0;
#else
        return 3;
#endif
    }

#if ENGINE
    public static int ExitCodeOf(string path, Assimp.PostProcessSteps flags)
    {
        string assembly = typeof(AssimpChild).Assembly.Location;
        var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in new[] { "exec", assembly, Verb, path, ((int)flags).ToString(CultureInfo.InvariantCulture) })
            start.ArgumentList.Add(argument);
        using Process child = Process.Start(start)!;
        child.StandardOutput.ReadToEnd();
        child.StandardError.ReadToEnd();
        child.WaitForExit();
        return child.ExitCode;
    }
#endif
}
