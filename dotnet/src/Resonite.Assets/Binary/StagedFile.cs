namespace Resonite.Assets.Binary;

public static class StagedFile
{
    /// <summary>A write that throws leaves the target as it was.</summary>
    public static void Write(string target, Action<string> write)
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
}
