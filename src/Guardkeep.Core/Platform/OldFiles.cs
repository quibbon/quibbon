using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Guardkeep.Platform;

/// <summary>
/// Deletes files below one folder, with full rights, although other accounts may own folders in there. Such an account can exchange its folder for
/// a link between the moment a file is found and the moment it is deleted. So on Linux each folder is opened once, never through a link, and
/// everything in it is reached through the open folder. On Windows each file is opened first, and only deleted when it really is where it was found.
/// </summary>
public static partial class OldFiles
{
    // Nobody has more by accident, and each level needs an open folder and a part of the stack.
    private const int MaxDepth = 64;

    public static EnumerationOptions Options(bool recursive) => new()
        { RecurseSubdirectories = recursive, MaxRecursionDepth = MaxDepth, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };

    /// <param name="wanted">Whether a file is to be deleted.</param>
    /// <param name="found">For tests: called with the name of each file right before it is deleted.</param>
    /// <returns>How many were deleted, their size, and how many could not be.</returns>
    /// <exception cref="IOException">The folder cannot be opened, or is a link.</exception>
    public static (int Count, long Bytes, int Failed) Delete(string root, bool recursive, Func<FileInfo, bool> wanted, CancellationToken cancellation, Action<string>? found = null)
    {
        var (count, bytes, failed) = (0, 0L, 0);
        if (OperatingSystem.IsWindows()) DeleteOnWindows();
        else
        {
            using var folder = OpenFolder(CurrentFolder, root);
            DeleteIn(folder, 0);
        }

        return (count, bytes, failed);

        void DeleteOnWindows()
        {
            root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            using var folder = OpenOnWindows(root, ReadAttributes);
            var place = RealPath(folder);
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", Options(recursive)).Where(wanted).ToList())
                Try(file, () =>
                {
                    using var handle = OpenOnWindows(file.FullName, DeleteAccess | ReadAttributes);
                    if (!string.Equals(RealPath(handle), Path.Join(place, Path.GetRelativePath(root, file.FullName)), StringComparison.OrdinalIgnoreCase)) throw new IOException($"{file.FullName} is somewhere else now.");
                    byte delete = 1;
                    if (!SetFileInformationByHandle(handle, FileDispositionInfo, in delete, sizeof(byte))) throw Failure(file.FullName);
                });
        }

        void DeleteIn(SafeFileHandle folder, int depth)
        {
            // The system leads this path to the open folder, wherever its name points by now.
            var here = new DirectoryInfo($"/proc/self/fd/{folder.DangerousGetHandle()}");
            var once = Options(recursive: false);
            foreach (var file in here.EnumerateFiles("*", once).Where(wanted).ToList()) Try(file, file.Delete);
            if (!recursive || depth == MaxDepth) return;
            foreach (var name in here.EnumerateDirectories("*", once).Select(d => d.Name).ToList())
            {
                cancellation.ThrowIfCancellationRequested();
                SafeFileHandle below;
                try
                {
                    below = OpenFolder((int)folder.DangerousGetHandle(), name);
                }
                catch (IOException)
                {
                    // It is gone, or a link by now.
                    continue;
                }

                using (below) DeleteIn(below, depth + 1);
            }
        }

        void Try(FileInfo file, Action delete)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                var size = file.Length;
                found?.Invoke(file.Name);
                delete();
                count++;
                bytes += size;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                failed++;
            }
        }
    }

    private static IOException Failure(string path) => new($"{path}: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");

    // ---- Linux ----

    private const int CurrentFolder = -100, CloseOnExec = 0x80000;

    private static SafeFileHandle OpenFolder(int parent, string name)
    {
        // These two numbers differ between processors.
        var onlyFolderNoLink = RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm ? 0x4000 | 0x8000 : 0x10000 | 0x20000;
        var handle = OpenAt(parent, name, onlyFolderNoLink | CloseOnExec);
        return handle >= 0 ? new SafeFileHandle(handle, ownsHandle: true) : throw Failure(name);
    }

    [LibraryImport("libc", EntryPoint = "openat", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int OpenAt(int parent, string name, int flags);

    // ---- Windows ----

    private const uint DeleteAccess = 0x10000, ReadAttributes = 0x80, ShareAll = 7, OpenExisting = 3, AlsoFoldersNoLink = 0x02000000 | 0x00200000;
    private const int FileDispositionInfo = 4;

    private static SafeFileHandle OpenOnWindows(string path, uint access)
    {
        var handle = CreateFile(path.StartsWith(@"\\", StringComparison.Ordinal) ? path : @"\\?\" + path, access, ShareAll, 0, OpenExisting, AlsoFoldersNoLink, 0);
        if (!handle.IsInvalid) return handle;
        var failure = Failure(path);
        handle.Dispose();
        throw failure;
    }

    private static string RealPath(SafeFileHandle handle)
    {
        var path = new char[32768];
        var length = GetFinalPathNameByHandle(handle, path, (uint)path.Length, 0);
        return length > 0 && length < path.Length ? new string(path, 0, (int)length) : throw Failure("The place of a file cannot be read");
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint how, uint flags, nint template);

    [LibraryImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetFinalPathNameByHandle(SafeFileHandle handle, [Out] char[] path, uint length, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetFileInformationByHandle(SafeFileHandle handle, int kind, in byte value, uint size);
}
