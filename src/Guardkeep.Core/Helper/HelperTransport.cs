using System.Globalization;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Guardkeep.Helper;

public interface IHelperListener : IDisposable
{
    Task<Stream> AcceptAsync(CancellationToken cancellation);
}

/// <summary>A Unix socket or a Windows named pipe. The operating system decides who may connect, and neither is reachable over the network.</summary>
public static class HelperTransport
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    public static IHelperListener Listen(string endpoint) => OperatingSystem.IsWindows() ? new PipeListener(endpoint) : new SocketListener(endpoint);

    public static async Task<Stream> ConnectAsync(string endpoint, CancellationToken cancellation)
    {
        if (OperatingSystem.IsWindows()) return await ConnectPipeAsync(endpoint, cancellation);

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(endpoint), cancellation);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task<Stream> ConnectPipeAsync(string name, CancellationToken cancellation)
    {
        // Anonymous: the other end cannot act in this account's name.
        var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
        try
        {
            await pipe.ConnectAsync(ConnectTimeout, cancellation);
            // Any program may create a pipe with a free name. Only one made by the system, an administrator or this account is the helper.
            var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            using var self = WindowsIdentity.GetCurrent();
            if (owner is null || !(owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || owner == self.User))
                throw new IOException($"The pipe {name} belongs to {owner}, not to the helper.");
            return pipe;
        }
        catch
        {
            await pipe.DisposeAsync();
            throw;
        }
    }
}

/// <summary>The socket that systemd opened for the service's account, or, without systemd, one for the own account only.</summary>
internal sealed partial class SocketListener : IHelperListener
{
    private const int FirstPassedDescriptor = 3;
    private const int SetDescriptorFlags = 2;
    private const int CloseOnExec = 1;
    private readonly Socket _socket;

    public SocketListener(string path)
    {
        if (Environment.GetEnvironmentVariable("LISTEN_PID") == Environment.ProcessId.ToString(CultureInfo.InvariantCulture) && Environment.GetEnvironmentVariable("LISTEN_FDS") == "1")
        {
            // The programs that actions start must not inherit it.
            if (SetDescriptor(FirstPassedDescriptor, SetDescriptorFlags, CloseOnExec) != 0) throw new IOException("The socket from systemd cannot be used.");
            _socket = new Socket(new SafeSocketHandle(FirstPassedDescriptor, ownsHandle: true));
            return;
        }

        _socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _socket.Bind(new UnixDomainSocketEndPoint(path));
        // Nobody can connect before Listen.
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        _socket.Listen();
    }

    public async Task<Stream> AcceptAsync(CancellationToken cancellation) => new NetworkStream(await _socket.AcceptAsync(cancellation), ownsSocket: true);

    public void Dispose() => _socket.Dispose();

    [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static partial int SetDescriptor(int descriptor, int command, int value);
}

/// <summary>A pipe for the account of the service <c>guardkeep</c>, administrators, and the account this runs under.</summary>
[SupportedOSPlatform("windows")]
internal sealed class PipeListener : IHelperListener
{
    private readonly string _name;
    private NamedPipeServerStream _next;

    public PipeListener(string name)
    {
        _name = name;
        // Fails when somebody else already took the name.
        _next = Create(PipeOptions.FirstPipeInstance);
    }

    public async Task<Stream> AcceptAsync(CancellationToken cancellation)
    {
        while (true)
        {
            var current = _next;
            var connected = true;
            try
            {
                await current.WaitForConnectionAsync(cancellation);
            }
            catch (IOException)
            {
                // The other side was gone before the connection was complete.
                connected = false;
            }

            // Before the old one is handed out or closed, so the name is never free.
            _next = Create(PipeOptions.None);
            if (connected) return current;
            await current.DisposeAsync();
        }
    }

    public void Dispose() => _next.Dispose();

    private NamedPipeServerStream Create(PipeOptions first)
    {
        using var self = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(self.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(ServiceSid("guardkeep"), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(_name, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | first, 0, 0, security);
    }

    /// <summary>The identity Windows gives a service, which is derived from its name and exists before the service is installed.</summary>
    internal static SecurityIdentifier ServiceSid(string service)
    {
#pragma warning disable CA5350 // Windows defines it with SHA-1.
        var hash = SHA1.HashData(Encoding.Unicode.GetBytes(service.ToUpperInvariant()));
#pragma warning restore CA5350
        return new SecurityIdentifier("S-1-5-80-" + string.Join('-', Enumerable.Range(0, 5).Select(i => BitConverter.ToUInt32(hash, i * 4).ToString(CultureInfo.InvariantCulture))));
    }
}
