using System.Globalization;
using System.Text.Json;

namespace Guardkeep.Updates;

/// <summary>Microsoft's list of .NET releases. Guardkeep brings its own .NET, which the updates of the system do not touch.</summary>
public sealed class DotNetReleases(HttpClient http)
{
    public static HttpClient CreateClient() => new() { Timeout = TimeSpan.FromSeconds(60), MaxResponseContentBufferSize = 20_000_000 };

    /// <returns>What is wrong with this version, or null when it has all security fixes.</returns>
    /// <exception cref="HttpRequestException">The list cannot be read.</exception>
    public async Task<string?> ProblemOfAsync(Version version, CancellationToken cancellation)
    {
        try
        {
            return ProblemOf(version, await http.GetStringAsync($"https://builds.dotnet.microsoft.com/dotnet/release-metadata/{version.ToString(2)}/releases.json", cancellation));
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new HttpRequestException($"Microsoft's list of .NET releases has an unknown form: {e.Message}", e);
        }
        catch (TaskCanceledException e) when (!cancellation.IsCancellationRequested)
        {
            throw new HttpRequestException("Microsoft's list of .NET releases did not arrive in time.", e);
        }
    }

    internal static string? ProblemOf(Version version, string json)
    {
        using var list = JsonDocument.Parse(json);
        var missing = new List<(Version Version, DateOnly Date)>();
        foreach (var release in list.RootElement.GetProperty("releases").EnumerateArray())
        {
            // Some releases bring only a new SDK, and a preview has a name instead of a number.
            if (!release.GetProperty("security").GetBoolean() || !release.TryGetProperty("runtime", out var runtime) || runtime.ValueKind != JsonValueKind.Object) continue;
            if (Version.TryParse(runtime.GetProperty("version").GetString(), out var its) && its > version)
                missing.Add((its, DateOnly.ParseExact(release.GetProperty("release-date").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture)));
        }

        if (missing.Count > 0)
        {
            var (newest, date) = missing.MaxBy(m => m.Version);
            return string.Create(CultureInfo.InvariantCulture, $"Guardkeep here runs on .NET {version}, which misses security fixes. .NET {newest} has them since {date:d MMMM yyyy}. Install a newer Guardkeep package that was built with it.");
        }

        return list.RootElement.TryGetProperty("support-phase", out var phase) && phase.GetString() == "eol"
            ? $"Guardkeep here runs on .NET {version}, which gets no more security fixes. Install a newer version of Guardkeep." : null;
    }
}
