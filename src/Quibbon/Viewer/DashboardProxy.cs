using System.Collections.Concurrent;
using System.Net;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Http.Features;
using Quibbon.Fleet;

namespace Quibbon.Viewer;

/// <param name="Hub">Its name on this PC.</param>
/// <param name="Name">What the hub calls the server.</param>
public sealed record OnHub(string Hub, string Name)
{
    /// <param name="opened">What this PC calls the server that the person opened, so that the hub's page can say why it asks for its own token.</param>
    public string Url(int? port, string opened) => $"http://{Hub}.localhost{(port is null ? "" : $":{port}")}/?for={opened}#{Uri.EscapeDataString(Name)}/overview";
}

/// <summary>Passes requests of the browser on to the dashboard of a server, over a connection on which both sides proved their keys.</summary>
public sealed class DashboardProxy(Identity me) : IDisposable
{
    private static readonly HashSet<string> OfOneConnection = new(StringComparer.OrdinalIgnoreCase)
        { "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization", "Proxy-Connection", "TE", "Trailer", "Transfer-Encoding", "Upgrade", "Host" };

    private readonly ConcurrentDictionary<Peer, HttpMessageInvoker> _ways = [];

    public void Dispose()
    {
        foreach (var way in _ways.Values) way.Dispose();
    }

    private HttpMessageInvoker NewWay(Peer peer)
    {
        // A server lets only a few callers from one address open a connection at the same time.
        var opening = new SemaphoreSlim(2, 2);
        return new HttpMessageInvoker(new SocketsHttpHandler
        {
            UseCookies = false,
            UseProxy = false,
            AllowAutoRedirect = false,
            ActivityHeadersPropagator = null,
            MaxConnectionsPerServer = 8,
            // Before the server closes it.
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            ConnectCallback = async (_, cancellation) =>
            {
                await opening.WaitAsync(cancellation);
                try
                {
                    return (await LinkCaller.CallAsync(peer, me, test: false, cancellation)).Stream;
                }
                finally
                {
                    opening.Release();
                }
            },
        });
    }

    /// <summary>A port that is closed on purpose gives no answer, and nobody wants to wait for that.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan HubPatience = TimeSpan.FromSeconds(5);

    /// <summary>The dashboard of a server on its hub, or null.</summary>
    /// <param name="direct">Reaches the server itself. The hub only counts when this fails or takes long.</param>
    /// <param name="hub">The one that the person chose. Null: there is none.</param>
    public async Task<OnHub?> InsteadOfAsync(Task direct, Peer peer, KeyValuePair<string, Peer>? hub, CancellationToken cancellation)
    {
        if (hub is not { } chosen) return null;
        var asked = AskAsync(chosen.Key, chosen.Value, peer.Id, cancellation);
        await Task.WhenAny(direct, Task.Delay(Patience, cancellation));
        return direct.IsCompletedSuccessfully ? null : await asked;
    }

    /// <summary>
    /// Which of the others say that they are the hub of a server that does not answer. Each of them could say so, also one that somebody took over
    /// and that wants to show a false page to sign in. So this is only for asking the person.
    /// </summary>
    public async Task<IReadOnlyList<string>> OffersAsync(Task direct, Peer peer, IReadOnlyList<KeyValuePair<string, Peer>> others, CancellationToken cancellation)
    {
        var asked = others.Where(o => o.Value.Id != peer.Id).Select(o => AskAsync(o.Key, o.Value, peer.Id, cancellation)).ToList();
        await Task.WhenAny(direct, Task.Delay(Patience, cancellation));
        return direct.IsCompletedSuccessfully ? [] : [.. (await Task.WhenAll(asked)).OfType<OnHub>().Select(h => h.Hub)];
    }

    private async Task<OnHub?> AskAsync(string hub, Peer peer, string id, CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(HubPatience);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"http://{hub}/api/where/{id}");
            using var response = await _ways.GetOrAdd(peer, NewWay).SendAsync(request, limit.Token);
            return response.StatusCode == HttpStatusCode.OK && await response.Content.ReadFromJsonAsync<string>(limit.Token) is { Length: > 0 } name ? new OnHub(hub, name) : null;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <param name="hub">The hub that the person chose for this server.</param>
    public async Task PassOnAsync(HttpContext context, string name, Peer peer, KeyValuePair<string, Peer>? hub)
    {
        var target = context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget;
        if (!target.StartsWith('/'))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), $"http://{name}{target}");
        if (context.Features.Get<IHttpRequestBodyDetectionFeature>() is { CanHaveBody: true }) request.Content = new StreamContent(context.Request.Body);
        foreach (var (header, values) in context.Request.Headers)
            if (!OfOneConnection.Contains(header) && !request.Headers.TryAddWithoutValidation(header, (IEnumerable<string?>)values)) request.Content?.Headers.TryAddWithoutValidation(header, (IEnumerable<string?>)values);

        HttpResponseMessage response;
        try
        {
            using var given = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            var sending = _ways.GetOrAdd(peer, NewWay).SendAsync(request, given.Token);
            if (target == "/" && HttpMethods.IsGet(context.Request.Method) && await InsteadOfAsync(sending, peer, hub, context.RequestAborted) is { } instead)
            {
                await given.CancelAsync();
                _ = sending.ContinueWith(s => { if (s.IsCompletedSuccessfully) s.Result.Dispose(); else _ = s.Exception; }, TaskScheduler.Default);
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Redirect(instead.Url(context.Request.Host.Port, name));
                return;
            }

            response = await sending;
        }
        catch (HttpRequestException e)
        {
            await ExplainAsync(context, name, e.InnerException is IOException inner ? inner.Message : e.Message);
            return;
        }

        using (response)
        {
            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var (header, values) in response.Headers.NonValidated.Concat(response.Content.Headers.NonValidated))
                if (!OfOneConnection.Contains(header)) context.Response.Headers[header] = values.ToArray();
            await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
    }

    private static async Task ExplainAsync(HttpContext context, string name, string problem)
    {
        context.Response.StatusCode = (int)HttpStatusCode.BadGateway;
        context.Response.Headers.CacheControl = "no-store";
        if (context.Request.Path != "/") return;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'";
        await context.Response.WriteAsync($"""
            <!doctype html><html lang="en"><meta charset="utf-8"><meta name="color-scheme" content="light dark"><meta http-equiv="refresh" content="10">
            <title>{name} · Quibbon</title><h1>{name} cannot be reached</h1><p>{HtmlEncoder.Default.Encode(problem)}</p><p>If one of your hubs looks after this server, choose it once in the list of <a href="http://localhost{(context.Request.Host.Port is { } port ? $":{port}" : "")}/">your servers</a>.</p><p>This page tries again every 10 seconds.</p></html>
            """);
    }
}
