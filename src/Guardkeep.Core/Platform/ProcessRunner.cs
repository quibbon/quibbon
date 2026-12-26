using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Guardkeep.Platform;

public readonly record struct ProcessResult(int ExitCode, string Output, string Error)
{
    public string Combined => (Output + "\n" + Error).Trim();
}

/// <param name="notStarted">The program is not there or cannot run, so it changed nothing.</param>
public sealed class ProcessFailedException(string message, bool notStarted = false) : Exception(message)
{
    public bool NotStarted => notStarted;
}

/// <summary>Starts one program with a list of arguments. No shell is involved, so no argument can start anything else.</summary>
public interface IProcessRunner
{
    /// <exception cref="ProcessFailedException">The program could not be started or did not finish in time.</exception>
    Task<ProcessResult> RunAsync(string file, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellation, string? input = null, string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null);
}

public sealed class ProcessRunner : IProcessRunner
{
    private const int MaxOutput = 1_000_000;

    public async Task<ProcessResult> RunAsync(string file, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellation, string? input = null, string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var info = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory ?? "",
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        // Meant for Guardkeep alone. With it, systemd takes every program that Guardkeep starts for a confused Guardkeep and fills the log.
        info.Environment.Remove("NOTIFY_SOCKET");
        foreach (var (name, value) in environment ?? new Dictionary<string, string>()) info.Environment[name] = value;

        using var process = new Process { StartInfo = info };
        var output = new StringBuilder();
        var error = new StringBuilder();
        process.OutputDataReceived += (_, e) => Append(output, e.Data);
        process.ErrorDataReceived += (_, e) => Append(error, e.Data);

        try
        {
            process.Start();
        }
        catch (Win32Exception e)
        {
            throw new ProcessFailedException($"Cannot start {file}: {e.Message}", notStarted: true);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(timeout);
        try
        {
            try
            {
                if (input is not null) await process.StandardInput.WriteAsync(input.AsMemory(), limit.Token);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // The program closed its input early; its exit code tells the rest.
            }

            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception)
            {
                // It ended by itself in the meantime.
            }

            cancellation.ThrowIfCancellationRequested();
            throw new ProcessFailedException($"{Path.GetFileName(file)} did not finish within {timeout.TotalSeconds:0} seconds.");
        }

        lock (output)
        lock (error)
            return new ProcessResult(process.ExitCode, output.ToString().Trim(), error.ToString().Trim());
    }

    private static void Append(StringBuilder text, string? line)
    {
        if (line is null) return;
        lock (text)
            if (text.Length < MaxOutput) text.AppendLine(line);
    }
}
