using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Quibbon.Platform;

/// <summary>The sockets that systemd opened for this process.</summary>
public static partial class PassedSockets
{
    private const int First = 3;
    private const int SetDescriptorFlags = 2;
    private const int CloseOnExec = 1;

    /// <returns>Their descriptors, or none without systemd.</returns>
    /// <exception cref="IOException">They cannot be used.</exception>
    public static IReadOnlyList<int> Take()
    {
        if (OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("LISTEN_PID") != Environment.ProcessId.ToString(CultureInfo.InvariantCulture)
            || !int.TryParse(Environment.GetEnvironmentVariable("LISTEN_FDS"), CultureInfo.InvariantCulture, out var count)) return [];
        var passed = Enumerable.Range(First, count).ToList();
        // The programs that Quibbon starts must not inherit them.
        if (passed.Any(d => SetDescriptor(d, SetDescriptorFlags, CloseOnExec) != 0)) throw new IOException("The socket from systemd cannot be used.");
        return passed;
    }

    /// <param name="owned">Whether the descriptor is closed with it.</param>
    public static Socket Open(int descriptor, bool owned) => new(new SafeSocketHandle(descriptor, owned));

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int SetDescriptor(int descriptor, int command, int value);
}
