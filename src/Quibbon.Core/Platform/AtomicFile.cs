using System.Text;

namespace Quibbon.Platform;

public static class AtomicFile
{
    /// <summary>Replaces one of Quibbon's own files in one step, so a crash never leaves half of it.</summary>
    /// <param name="toDisk">Waits until it is on the disk, so that it survives a power failure too.</param>
    /// <param name="onlyOwner">Nobody but the account of Quibbon can read it, not even for a moment. On Windows, the folder takes care of that.</param>
    public static void Write(string path, string content, bool toDisk = false, bool onlyOwner = false)
    {
        var temp = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (onlyOwner && !OperatingSystem.IsWindows())
        {
            // The mode only counts for a file that is new.
            File.Delete(temp);
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var file = new FileStream(temp, options))
        {
            file.Write(Encoding.UTF8.GetBytes(content));
            file.Flush(toDisk);
        }

        File.Move(temp, path, overwrite: true);
    }
}
