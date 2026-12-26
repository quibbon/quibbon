using Guardkeep.Attacks;
using Guardkeep.History;
using Guardkeep.Platform;
using Guardkeep.Watches;

namespace Guardkeep.Metrics;

public sealed record ServiceStatus(string Name, ServiceState State);

/// <param name="Up">The website answered with a status below 500.</param>
public sealed record WebsiteStatus(string Name, string Url, bool Up, int? StatusCode, int LatencyMs, string? Error);

/// <summary>Everything one monitoring round measured.</summary>
public sealed record Snapshot(DateTimeOffset At, MachineMetrics Machine, IReadOnlyList<ServiceStatus> Services, IReadOnlyList<WebsiteStatus> Websites)
{
    /// <summary>Null: not known.</summary>
    public IReadOnlyList<Attack>? Attacks { get; init; } = [];

    /// <summary>Backups, certificates, applications and so on. Null: not known.</summary>
    public IReadOnlyList<WatchResult>? Watches { get; init; } = [];

    /// <summary>The disks that will be full in some weeks.</summary>
    public IReadOnlyList<DiskForecast> Forecasts { get; init; } = [];
}

/// <summary>Takes the measurements. It never involves the LLM, so a healthy server costs nothing.</summary>
public sealed class Collector(Settings settings, IMetricsReader metrics, IServiceManager services, WebsiteChecker websites, AttackWatch attacks, IWatchSource watches, TimeProvider clock, Trends? trends = null)
{
    public async Task<Snapshot> CollectAsync(CancellationToken cancellation)
    {
        var serviceTasks = settings.Monitor.Services.Select(async name => new ServiceStatus(name, await StateAsync(name, cancellation))).ToList();
        var websiteTasks = settings.Monitor.Websites.Select(site => websites.CheckAsync(site, cancellation)).ToList();
        var report = await WatchesAsync(cancellation);
        var states = (await Task.WhenAll(serviceTasks)).Select(s => s.State == ServiceState.Stopped && report?.Stopped.Contains(s.Name) == true ? s with { State = ServiceState.StoppedOnPurpose } : s).ToList();
        return new Snapshot(clock.GetUtcNow(), metrics.Read(), states, await Task.WhenAll(websiteTasks)) { Attacks = await attacks.LookAsync(cancellation), Watches = report?.Results, Forecasts = trends?.Forecasts ?? [] };
    }

    private async Task<WatchReport?> WatchesAsync(CancellationToken cancellation)
    {
        try
        {
            return await watches.ReadAsync(wait: false, cancellation);
        }
        catch (ProcessFailedException)
        {
            return null;
        }
    }

    private async Task<ServiceState> StateAsync(string name, CancellationToken cancellation)
    {
        try
        {
            return await services.GetStateAsync(name, cancellation);
        }
        catch (ProcessFailedException)
        {
            return ServiceState.Unknown;
        }
    }
}

/// <summary>The client refused to go there, which says nothing about the website.</summary>
public abstract class NotCheckedException(string message) : Exception(message);

public sealed class WebsiteChecker(HttpClient http)
{
    private const int MaxPage = 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public static HttpClient CreateClient() => new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(1), ConnectTimeout = Timeout })
    {
        Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        DefaultRequestHeaders = { { "User-Agent", "guardkeep-monitor" } },
    };

    private static async Task<bool> ContainsAsync(HttpResponseMessage response, string text, CancellationToken cancellation)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
        var page = new byte[MaxPage];
        var length = await stream.ReadAtLeastAsync(page, MaxPage, throwOnEndOfStream: false, cancellation);
        return System.Text.Encoding.UTF8.GetString(page, 0, length).Contains(text, StringComparison.Ordinal);
    }

    /// <exception cref="NotCheckedException">See there.</exception>
    public async Task<WebsiteStatus> CheckAsync(WebsiteSettings site, CancellationToken cancellation)
    {
        var started = TimeProvider.System.GetTimestamp();
        int Elapsed() => (int)TimeProvider.System.GetElapsedTime(started).TotalMilliseconds;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(Timeout);
        try
        {
            using var response = await http.GetAsync(site.Url, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            var status = (int)response.StatusCode;
            var error = site.Status != 0 && status != site.Status ? $"The status is {status} instead of {site.Status}."
                : site.Contains.Length > 0 && status < 500 && !await ContainsAsync(response, site.Contains, limit.Token) ? $"The page does not contain \"{site.Contains}\"." : null;
            return new WebsiteStatus(site.Name, site.Url, error is null && status < 500, status, Elapsed(), error);
        }
        catch (IOException e)
        {
            return new WebsiteStatus(site.Name, site.Url, false, null, Elapsed(), e.Message);
        }
        catch (HttpRequestException e) when (e.InnerException is not NotCheckedException)
        {
            return new WebsiteStatus(site.Name, site.Url, false, null, Elapsed(), e.InnerException?.Message ?? e.Message);
        }
        catch (HttpRequestException e)
        {
            throw e.InnerException!;
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return new WebsiteStatus(site.Name, site.Url, false, null, Elapsed(), $"No answer within {Timeout.TotalSeconds:0} seconds.");
        }
    }
}
