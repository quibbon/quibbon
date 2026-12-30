using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Quibbon.Attacks;
using Quibbon.History;
using Quibbon.Platform;
using Quibbon.Watches;

namespace Quibbon.Metrics;

public sealed record ServiceStatus(string Name, ServiceState State);

/// <param name="Up">The website answered with a status below 500.</param>
public sealed record WebsiteStatus(string Name, string Url, bool Up, int? StatusCode, int LatencyMs, string? Error)
{
    public WebsiteFailure Failure { get; init; }

    /// <summary>Its name leads to another machine than the server that watches it. Null: not known.</summary>
    public bool? IsElsewhere { get; init; }
}

/// <summary>Reasons that are certain without looking any further.</summary>
public enum WebsiteFailure
{
    None,
    NameNotFound,
    CertificateExpired,
    CertificateOfAnother,
}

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
public sealed class Collector(Settings settings, IMetricsReader metrics, IServiceManager services, WebsiteChecker websites, AttackWatch attacks, IWatchSource watches, TimeProvider clock, Trends? trends = null, SitePlaces? places = null)
{
    public async Task<Snapshot> CollectAsync(CancellationToken cancellation)
    {
        var serviceTasks = settings.Monitor.Services.Select(async name => new ServiceStatus(name, await StateAsync(name, cancellation))).ToList();
        var websiteTasks = settings.Monitor.Websites.Select(site => VisitAsync(site, cancellation)).ToList();
        var report = await WatchesAsync(cancellation);
        var states = (await Task.WhenAll(serviceTasks)).Select(s => s.State == ServiceState.Stopped && report?.Stopped.Contains(s.Name) == true ? s with { State = ServiceState.StoppedOnPurpose } : s).ToList();
        return new Snapshot(clock.GetUtcNow(), metrics.Read(), states, await Task.WhenAll(websiteTasks)) { Attacks = await attacks.LookAsync(cancellation), Watches = report?.Results, Forecasts = trends?.Forecasts ?? [] };
    }

    private async Task<WebsiteStatus> VisitAsync(WebsiteSettings site, CancellationToken cancellation)
    {
        var place = places is null || site.BehindProxy ? Task.FromResult<bool?>(null) : places.IsElsewhereAsync(site.Url, cancellation);
        return await websites.CheckAsync(site, cancellation) with { IsElsewhere = await place };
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

/// <param name="findsNames">Whether this machine can find names at all. Null: it tries a name that is always there.</param>
public sealed class WebsiteChecker(HttpClient http, Func<CancellationToken, Task<bool>>? findsNames = null)
{
    private const int MaxPage = 1024 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public static HttpClient CreateClient() => new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(1), ConnectTimeout = Timeout })
    {
        Timeout = System.Threading.Timeout.InfiniteTimeSpan,
        DefaultRequestHeaders = { { "User-Agent", "quibbon-monitor" } },
    };

    private static async Task<bool> ContainsAsync(HttpResponseMessage response, string text, CancellationToken cancellation)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation);
        var page = new byte[MaxPage];
        var length = await stream.ReadAtLeastAsync(page, MaxPage, throwOnEndOfStream: false, cancellation);
        return System.Text.Encoding.UTF8.GetString(page, 0, length).Contains(text, StringComparison.Ordinal);
    }

    private async Task<WebsiteFailure> FailureOfAsync(Exception error, CancellationToken cancellation)
    {
        for (var e = error; e is not null; e = e.InnerException)
        {
            if (e is AuthenticationException && e.Message.Contains(nameof(X509ChainStatusFlags.NotTimeValid), StringComparison.Ordinal)) return WebsiteFailure.CertificateExpired;
            if (e is AuthenticationException && e.Message.Contains(nameof(SslPolicyErrors.RemoteCertificateNameMismatch), StringComparison.Ordinal)) return WebsiteFailure.CertificateOfAnother;
            // Without internet access, a machine finds no name at all.
            if (e is SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData }) return await (findsNames ?? FindsNamesAsync)(cancellation) ? WebsiteFailure.NameNotFound : WebsiteFailure.None;
        }

        return WebsiteFailure.None;
    }

    private static async Task<bool> FindsNamesAsync(CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return (await Dns.GetHostAddressesAsync("one.one.one.one", limit.Token)).Length > 0;
        }
        catch (Exception e) when (e is SocketException || e is OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            return false;
        }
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
            return new WebsiteStatus(site.Name, site.Url, false, null, Elapsed(), e.InnerException?.Message ?? e.Message) { Failure = await FailureOfAsync(e, cancellation) };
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
