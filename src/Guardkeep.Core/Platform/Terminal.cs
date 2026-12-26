using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Guardkeep.Incidents;

namespace Guardkeep.Platform;

/// <param name="Text">What was typed, or empty.</param>
/// <param name="Rows">The new size, or 0 when it stays.</param>
public sealed record TerminalInput(string Text = "", int Rows = 0, int Columns = 0)
{
    public bool HasSize => Rows > 0 && Columns > 0;
}

/// <summary>An open terminal. Disposing it ends what runs in it.</summary>
public interface ITerminal : IAsyncDisposable
{
    /// <returns>How many bytes there are, or 0 when it is over.</returns>
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellation);

    Task SendAsync(TerminalInput input, CancellationToken cancellation);
}

/// <summary>Opens terminals for a person. Nothing that the AI can reach knows of it.</summary>
public interface ITerminals
{
    /// <exception cref="RejectedException">It is off, or there are too many.</exception>
    /// <exception cref="IOException">It could not be opened.</exception>
    Task<ITerminal> OpenAsync(TerminalInput size, string by, CancellationToken cancellation);
}

/// <summary>
/// The side with the rights. The account comes from the settings file and never from a request. The shell runs as a unit of its own with
/// systemd, so it has none of the rights of the helper, and closing the terminal ends it.
/// </summary>
public sealed class Terminals(TerminalSettings settings, IProcessRunner runner, AuditLog audit, TimeProvider clock) : ITerminals
{
    private readonly TerminalSettings _settings = settings;
    private readonly IProcessRunner _runner = runner;
    private readonly AuditLog _audit = audit;
    private readonly TimeProvider _clock = clock;
    private const int MaxOpen = 2;
    private static readonly TimeSpan Longest = TimeSpan.FromHours(12);
    private int _open;

    public async Task<ITerminal> OpenAsync(TerminalInput size, string by, CancellationToken cancellation)
    {
        if (!_settings.Enabled) throw new RejectedException("The terminal is off. Only the settings file can switch it on.");
        if (!OperatingSystem.IsLinux()) throw new RejectedException("The terminal works on Linux only.");
        if (!Directory.Exists("/run/systemd/system")) throw new RejectedException("The terminal needs systemd.");
        if (Interlocked.Increment(ref _open) > MaxOpen)
        {
            Interlocked.Decrement(ref _open);
            throw new RejectedException($"There are already {MaxOpen} open terminals.");
        }

        try
        {
            var id = await _runner.RunAsync("id", ["-u", "--", _settings.Account], TimeSpan.FromSeconds(10), cancellation);
            if (id.ExitCode != 0) throw new RejectedException($"There is no account {_settings.Account} on this server.");
            if (id.Output.Trim() == "0") throw new RejectedException("The account of the terminal has all rights. Name an ordinary one, and use sudo.");

            var unit = $"guardkeep-terminal-{RandomNumberGenerator.GetHexString(8, lowercase: true)}";
            var pty = Pty.Open(size);
            _audit.Write("terminal-opened", new { unit, _settings.Account, by });
            return new Running(this, pty, unit, by);
        }
        catch
        {
            Interlocked.Decrement(ref _open);
            throw;
        }
    }

    /// <summary>With the password, <c>su</c> runs without any rights, so it asks for it like it asks anybody.</summary>
    internal static IReadOnlyList<string> Arguments(TerminalSettings settings, string unit, string device) =>
    [
        "--quiet", "--wait", "--collect", $"--unit={unit}", "--description=Terminal of the Guardkeep dashboard", settings.AskPassword ? "--uid=nobody" : "--uid=root",
        "--property=StandardInput=tty", "--property=StandardOutput=tty", "--property=StandardError=tty", $"--property=TTYPath={device}", "--property=TTYVHangup=yes",
        // A shell ignores the usual signal to end, but not that its terminal is gone.
        "--property=SendSIGHUP=yes", "--property=TimeoutStopSec=5", $"--property=RuntimeMaxSec={Longest.TotalSeconds:0}", "--setenv=TERM=xterm-256color", "--",
        .. settings.AskPassword ? ["su", "-l", settings.Account] : (string[])["runuser", "-l", settings.Account],
    ];

    private sealed class Running : ITerminal
    {
        private readonly Terminals _all;
        private readonly Pty _pty;
        private readonly string _unit;
        private readonly string _by;
        private readonly CancellationTokenSource _stop = new();
        private readonly SemaphoreSlim _writing = new(1, 1);
        private readonly Task<string> _process;
        private readonly long _started;
        private long _lastInput;
        private bool _isOver;

        public Running(Terminals all, Pty pty, string unit, string by)
        {
            (_all, _pty, _unit, _by) = (all, pty, unit, by);
            _started = _lastInput = all._clock.GetTimestamp();
            _process = Task.Run(RunAsync);
        }

        /// <returns>What systemd had to say, when it could not start the shell.</returns>
        private async Task<string> RunAsync()
        {
            try
            {
                return (await _all._runner.RunAsync("systemd-run", Arguments(_all._settings, _unit, _pty.Device), Longest + TimeSpan.FromMinutes(1), _stop.Token)).Combined.Trim();
            }
            catch (Exception e) when (e is ProcessFailedException or OperationCanceledException)
            {
                return e is ProcessFailedException ? e.Message : "";
            }
        }

        public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellation)
        {
            while (!_isOver)
            {
                cancellation.ThrowIfCancellationRequested();
                if (_all._clock.GetElapsedTime(Interlocked.Read(ref _lastInput)) > TimeSpan.FromMinutes(_all._settings.IdleMinutes))
                {
                    _isOver = true;
                    return Say($"Closed, because nothing was typed for {_all._settings.IdleMinutes} minutes.", buffer);
                }

                var ended = _process.IsCompleted;
                var count = await Task.Run(() => _pty.Read(buffer.Span, 250), cancellation);
                if (count > 0) return count;
                if (ended)
                {
                    _isOver = true;
                    return Say(await _process, buffer);
                }

                // Nobody has the other end open: the shell is still starting, or just ended.
                if (count < 0) await Task.Delay(50, cancellation);
            }

            return 0;
        }

        private static int Say(string text, Memory<byte> buffer)
        {
            if (text.Length == 0) return 0;
            var bytes = Encoding.UTF8.GetBytes($"\r\n{text.ReplaceLineEndings("\r\n")}\r\n").AsSpan();
            bytes = bytes[..Math.Min(bytes.Length, buffer.Length)];
            bytes.CopyTo(buffer.Span);
            return bytes.Length;
        }

        public async Task SendAsync(TerminalInput input, CancellationToken cancellation)
        {
            if (input.HasSize) _pty.Resize(input);
            if (input.Text.Length == 0) return;
            Interlocked.Exchange(ref _lastInput, _all._clock.GetTimestamp());
            await _writing.WaitAsync(cancellation);
            try
            {
                for (var rest = Encoding.UTF8.GetBytes(input.Text).AsMemory(); rest.Length > 0 && !_process.IsCompleted;)
                {
                    var written = _pty.Write(rest.Span);
                    rest = rest[written..];
                    // The program does not read at the moment.
                    if (written == 0) await Task.Delay(20, cancellation);
                }
            }
            finally
            {
                _writing.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!_process.IsCompleted) await _all._runner.RunAsync("systemctl", ["stop", $"{_unit}.service"], TimeSpan.FromSeconds(20), CancellationToken.None);
            }
            catch (ProcessFailedException)
            {
                // Without its terminal, the shell ends as well.
            }

            _pty.Dispose();
            await _stop.CancelAsync();
            await _process;
            _stop.Dispose();
            Interlocked.Decrement(ref _all._open);
            _all._audit.Write("terminal-closed", new { unit = _unit, by = _by, minutes = Math.Round(_all._clock.GetElapsedTime(_started).TotalMinutes, 1) });
        }
    }
}

/// <summary>A pseudo terminal of Linux: this side is the screen and the keyboard, and the shell has the other one.</summary>
internal sealed partial class Pty : IDisposable
{
    private const int ReadWrite = 2, NoControl = 0x100, NonBlocking = 0x800, CloseOnExec = 0x80000, SetSize = 0x5414;
    private const short CanRead = 1;
    private readonly Lock _lock = new();
    private int _file;

    public string Device { get; }

    private Pty(int file, string device) => (_file, Device) = (file, device);

    public static Pty Open(TerminalInput size)
    {
        var file = PosixOpenPt(ReadWrite | NoControl | NonBlocking | CloseOnExec);
        if (file < 0) throw new IOException($"Linux gave no terminal: {Marshal.GetLastPInvokeErrorMessage()}");
        var name = new byte[64];
        if (GrantPt(file) != 0 || UnlockPt(file) != 0 || PtsName(file, name, (nuint)name.Length) != 0)
        {
            _ = Close(file);
            throw new IOException("Linux gave no terminal.");
        }

        var pty = new Pty(file, Encoding.ASCII.GetString(name, 0, Array.IndexOf(name, (byte)0)));
        pty.Resize(size.HasSize ? size : new TerminalInput(Rows: 24, Columns: 80));
        return pty;
    }

    public void Resize(TerminalInput size)
    {
        ushort[] window = [(ushort)Math.Clamp(size.Rows, 2, 500), (ushort)Math.Clamp(size.Columns, 10, 1000), 0, 0];
        lock (_lock)
            if (_file >= 0) _ = Control(_file, SetSize, window);
    }

    /// <returns>How many bytes there were, 0 if none came in time, or -1 if nobody has the other side open.</returns>
    public int Read(Span<byte> buffer, int milliseconds)
    {
        int file;
        lock (_lock) file = _file;
        if (file < 0) return -1;
        var wait = new PollFile { File = file, Events = CanRead };
        if (Poll(ref wait, 1, milliseconds) <= 0) return 0;
        if ((wait.Returned & CanRead) == 0) return -1;
        lock (_lock) return _file < 0 ? -1 : (int)Read(_file, buffer, (nuint)buffer.Length);
    }

    public int Write(ReadOnlySpan<byte> bytes)
    {
        lock (_lock) return _file < 0 ? 0 : (int)Math.Max(0, Write(_file, bytes, (nuint)bytes.Length));
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_file >= 0) _ = Close(_file);
            _file = -1;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFile
    {
        public int File;
        public short Events;
        public short Returned;
    }

    [LibraryImport("libc", EntryPoint = "posix_openpt", SetLastError = true)]
    private static partial int PosixOpenPt(int flags);

    [LibraryImport("libc", EntryPoint = "grantpt")]
    private static partial int GrantPt(int file);

    [LibraryImport("libc", EntryPoint = "unlockpt")]
    private static partial int UnlockPt(int file);

    [LibraryImport("libc", EntryPoint = "ptsname_r")]
    private static partial int PtsName(int file, [Out] byte[] name, nuint length);

    [LibraryImport("libc", EntryPoint = "ioctl")]
    private static partial int Control(int file, nuint request, ushort[] window);

    [LibraryImport("libc", EntryPoint = "poll")]
    private static partial int Poll(ref PollFile file, nuint count, int milliseconds);

    [LibraryImport("libc", EntryPoint = "read")]
    private static partial nint Read(int file, Span<byte> buffer, nuint length);

    [LibraryImport("libc", EntryPoint = "write")]
    private static partial nint Write(int file, ReadOnlySpan<byte> buffer, nuint length);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int file);
}
