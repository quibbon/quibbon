using System.Net;
using Quibbon.Platform;
using Quibbon.Security;

namespace Quibbon.Entrances;

/// <summary>The port of the address for clients, which systemd opens when it is one that the service itself may not open.</summary>
internal static class EntrancePort
{
    /// <summary>On Linux, only root may open a port below this one.</summary>
    private const int FirstFree = 1024;

    /// <returns>The port that systemd has to open, or null when Quibbon needs none or opens it itself.</returns>
    public static int? ForSystemd(Settings settings) => settings.ClientAccess.Enabled && settings.ClientAccess.Port is < FirstFree and var port ? port : null;

    /// <returns>The descriptor of the socket that systemd opened for this port, or null when there is none.</returns>
    /// <exception cref="IOException">It cannot be used.</exception>
    public static ulong? Passed(int port)
    {
        foreach (var descriptor in PassedSockets.Take())
        {
            using var socket = PassedSockets.Open(descriptor, owned: false);
            // After a change of the settings, it can still be the one from before.
            if (socket.LocalEndPoint is IPEndPoint { Port: var open } && open == port) return (ulong)descriptor;
        }

        return null;
    }

    /// <summary>Whether another program of this server has the port of the address for clients. Only root sees which one it is.</summary>
    /// <returns>What is wrong, or null.</returns>
    public static async Task<string?> TakenAsync(Settings settings, IProcessRunner runner, CancellationToken cancellation)
    {
        if (!settings.ClientAccess.Enabled || OperatingSystem.IsWindows()) return null;
        ProcessResult listening;
        try
        {
            listening = await runner.RunAsync("ss", ["-H", "-l", "-t", "-n", "-p"], TimeSpan.FromSeconds(15), cancellation);
        }
        catch (ProcessFailedException)
        {
            return null;
        }

        return listening.ExitCode == 0 ? TakenBy(settings.ClientAccess.Port, listening.Output, settings.ClientAccess.LocalPort is null ? "url" : "behindPort") : null;
    }

    /// <param name="listening">What <c>ss</c> shows.</param>
    /// <param name="setting">Where the port comes from.</param>
    internal static string? TakenBy(int port, string listening, string setting = "url")
    {
        // Quibbon itself may run now, with systemd beside it.
        var others = AccessReader.ProgramsAt(port, listening).Where(p => p is not ("quibbon" or "systemd")).ToList();
        return others.Count == 0 ? null
            : $"Port {port}, which clientAccess.{setting} needs, is already used on this server by {string.Join(" and ", others)}. Give clientAccess.{setting} another port, or free this one."
              + (setting == "url" ? " To share it with websites, see clientAccess.behindPort in docs/install.md." : "");
    }
}
