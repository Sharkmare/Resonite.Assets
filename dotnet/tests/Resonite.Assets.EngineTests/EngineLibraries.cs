#if ENGINE
using System.Reflection;

namespace Resonite.Assets.EngineTests;

// FrooxEngine is loaded from the install rather than copied beside the tests, together with whatever it pulls in.
internal static class EngineLibraries
{
    private static readonly string ResoniteDir = typeof(EngineLibraries).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(attribute => attribute.Key == "ResoniteDir").Value!;

    public static Assembly FrooxEngine { get; } = Load("FrooxEngine");

    private static Assembly Load(string name)
    {
        AppDomain.CurrentDomain.AssemblyResolve += (_, request) =>
        {
            string candidate = Path.Combine(ResoniteDir, new AssemblyName(request.Name).Name + ".dll");
            return File.Exists(candidate) ? Assembly.LoadFrom(candidate) : null;
        };
        return Assembly.LoadFrom(Path.Combine(ResoniteDir, name + ".dll"));
    }
}
#endif
