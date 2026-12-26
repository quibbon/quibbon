using System.Collections.Concurrent;
using System.Net;
using System.Text.Encodings.Web;
using Guardkeep.Fleet;
using Microsoft.AspNetCore.Http.Features;

namespace Guardkeep.Viewer;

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

    public async Task PassOnAsync(HttpContext context, string name, Peer peer)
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
            response = await _ways.GetOrAdd(peer, NewWay).SendAsync(request, context.RequestAborted);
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
            <title>{name} · Guardkeep</title><h1>{name} cannot be reached</h1><p>{HtmlEncoder.Default.Encode(problem)}</p><p>This page tries again every 10 seconds.</p></html>
            """);
    }
}
