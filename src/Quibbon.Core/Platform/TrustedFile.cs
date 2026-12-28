using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Quibbon.Platform;

/// <summary>
/// Opens files that the settings name, with the rights of root, in folders where another account may write. That account could put a link to a
/// file of somebody else in the place of the file. So a link only counts when root made it, or when it leads to a file of the account that made it.
/// Kernels keep the same rule in <c>/tmp</c>. On Windows, only administrators can make a link to a file.
/// </summary>
public static partial class TrustedFile
{
    private const int MaxLinks = 40, Tries = 3;

    /// <exception cref="IOException">The file is not there, or a link to it is not trusted.</exception>
    /// <exception cref="UnauthorizedAccessException">It may not be opened.</exception>
    public static FileStream Open(string path, FileAccess access)
    {
        for (var i = 1; ; i++)
        {
            var file = new FileStream(path, FileMode.Open, access, FileShare.ReadWrite | FileShare.Delete);
            try
            {
                // First opened, then checked: whatever somebody exchanges in between, this is the file that is read.
                if (!OperatingSystem.IsLinux() || Follow(path, file.SafeFileHandle) == new FileInfo($"/proc/self/fd/{file.SafeFileHandle.DangerousGetHandle()}").LinkTarget) return file;
            }
            catch
            {
                file.Dispose();
                throw;
            }

            file.Dispose();
            // A log can be renamed at just this moment.
            if (i == Tries) throw new IOException($"{path} is exchanged again and again, or is no ordinary file, so it is not opened.");
        }
    }

    public static async Task<byte[]> ReadAsync(string path, CancellationToken cancellation)
    {
        await using var file = Open(path, FileAccess.Read);
        var content = new MemoryStream();
        await file.CopyToAsync(content, cancellation);
        return content.ToArray();
    }

    /// <summary>In place, so the file keeps its owner, its rights and the links to it.</summary>
    public static async Task WriteAsync(string path, byte[] content)
    {
        await using var file = Open(path, FileAccess.Write);
        await file.WriteAsync(content, CancellationToken.None);
        file.SetLength(content.Length);
    }

    /// <returns>Where the path leads.</returns>
    private static string Follow(string path, SafeFileHandle file)
    {
        var parts = new Stack<string>();
        void Push(string more)
        {
            foreach (var part in more.Split('/').Reverse()) parts.Push(part);
        }

        Push(Path.GetFullPath(path));
        var (now, links) = ("/", 0);
        uint? owner = null;
        while (parts.TryPop(out var part))
        {
            if (part is "" or ".") continue;
            if (part == "..")
            {
                now = Path.GetDirectoryName(now) ?? "/";
                continue;
            }

            var next = Path.Combine(now, part);
            if (new FileInfo(next).LinkTarget is not { } target)
            {
                now = next;
                continue;
            }

            if (++links > MaxLinks) throw new IOException($"{path} has too many links.");
            var by = OwnerOf(CurrentFolder, next, NoFollow);
            if (by != 0 && by != (owner ??= OwnerOf((int)file.DangerousGetHandle(), "", OfTheHandle)))
                throw new IOException($"{next} is a link to a file of another account, so it is not followed. If you made it, name the file itself in the settings.");
            if (target.StartsWith('/')) now = "/";
            Push(target);
        }

        return now;
    }

    // ---- Linux ----

    private const int CurrentFolder = -100, NoFollow = 0x100, OfTheHandle = 0x1000;

    private static uint OwnerOf(int folder, string path, int flags)
    {
        // The same on every processor, unlike stat.
        const uint Owner = 8;
        const int Size = 256, OwnerAt = 20;
        var about = new byte[Size];
        if (StatX(folder, path, flags, Owner, about) != 0) throw new IOException($"The owner of {(path.Length > 0 ? path : "a file")} cannot be read: {Marshal.GetLastPInvokeErrorMessage()}");
        return BinaryPrimitives.ReadUInt32LittleEndian(about.AsSpan(OwnerAt));
    }

    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int StatX(int folder, string path, int flags, uint wanted, [Out] byte[] about);
}
