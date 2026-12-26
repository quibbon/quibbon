namespace Guardkeep.Platform;

public static class AtomicFile
{
    /// <summary>Replaces one of Guardkeep's own files in one step, so a crash never leaves half of it.</summary>
    public static void Write(string path, string content)
    {
        var temp = path + ".tmp";
        File.WriteAllText(temp, content);
        File.Move(temp, path, overwrite: true);
    }
}
