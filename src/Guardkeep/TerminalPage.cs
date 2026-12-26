using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using Guardkeep.Incidents;
using Guardkeep.Fleet;
using Guardkeep.Platform;

namespace Guardkeep;

/// <summary>
/// The terminal in the browser. It exists on the dashboard of its own server only: a hub cannot pass it on, and the phone does not have it.
/// The answer to the request that opens it is what the shell writes, so when the page is gone, the terminal is too.
/// </summary>
public static class TerminalPage
{
    private const int MaxText = 64 * 1024;

    private sealed record Opening(string? Token, int Rows, int Columns);
    private sealed record Typed(string? Text, int Rows, int Columns);

    public static void Map(WebApplication app, RouteGroupBuilder api, string token, TerminalSettings settings)
    {
        Dashboard.MapFile(app, "/terminal", "terminal.html", "text/html; charset=utf-8", html => html.Replace("{server}", HtmlEncoder.Default.Encode(Environment.MachineName.ToLowerInvariant()), StringComparison.Ordinal).Replace("{account}", settings.Account, StringComparison.Ordinal).Replace("{password}", settings.AskPassword ? "yes" : "no", StringComparison.Ordinal),
            // The library for the screen writes styles into the page. Scripts stay limited to the files of Guardkeep.
            response => response.Headers.ContentSecurityPolicy = response.Headers.ContentSecurityPolicy.ToString().Replace("style-src 'self'", "style-src 'self' 'unsafe-inline'", StringComparison.Ordinal));
        foreach (var script in (string[])["terminal.js", "xterm.js", "xterm-fit.js"]) Dashboard.MapFile(app, $"/{script}", script, "text/javascript; charset=utf-8");
        Dashboard.MapFile(app, "/xterm.css", "xterm.css", "text/css; charset=utf-8");

        var open = new ConcurrentDictionary<string, ITerminal>();
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Guardkeep.Terminal");

        api.MapPost("/terminal", async (Opening request, HttpContext context, ITerminals terminals, IEnumerable<IAnnouncer> announcers) =>
        {
            // A browser that somebody left signed in is not enough for this.
            if (!DashboardAuth.Matches((request.Token ?? "").Trim(), token))
            {
                logger.LogWarning("Somebody tried to open the terminal with a wrong token");
                await Task.Delay(1000);
                await Results.Json(new { Message = "This is not the token of the dashboard." }, IncidentStore.Json, statusCode: 403).ExecuteAsync(context);
                return;
            }

            ITerminal terminal;
            try
            {
                terminal = await terminals.OpenAsync(new TerminalInput("", request.Rows, request.Columns), Dashboard.By, context.RequestAborted);
            }
            catch (Exception e) when (e is RejectedException or IOException or ProcessFailedException)
            {
                await Results.Json(new { e.Message }, IncidentStore.Json, statusCode: 409).ExecuteAsync(context);
                return;
            }

            await using var _ = terminal;
            // Without this, a restart of Guardkeep would wait for the person to finish.
            using var end = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, app.Lifetime.ApplicationStopping);
            var id = RandomNumberGenerator.GetHexString(32, lowercase: true);
            open[id] = terminal;
            logger.LogInformation("The terminal was opened");
            foreach (var announcer in announcers) announcer.Announce($"🟠 {Environment.MachineName.ToLowerInvariant()}: The terminal was opened on the dashboard, for the account {settings.Account}. If that was not you, change the token of the dashboard.");
            try
            {
                context.Response.ContentType = "application/octet-stream";
                context.Response.Headers["X-Terminal"] = id;
                // Asks nginx to pass everything on at once.
                context.Response.Headers["X-Accel-Buffering"] = "no";
                await context.Response.StartAsync(end.Token);
                var buffer = new byte[32 * 1024];
                while (await terminal.ReadAsync(buffer, end.Token) is > 0 and var count)
                {
                    await context.Response.Body.WriteAsync(buffer.AsMemory(0, count), end.Token);
                    await context.Response.Body.FlushAsync(end.Token);
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
                // The page was closed, or the helper is restarting.
            }
            finally
            {
                open.TryRemove(id, out ITerminal? _);
            }
        });

        api.MapPost("/terminal/{id}", async Task<IResult> (string id, Typed typed, CancellationToken cancellation) =>
        {
            if (typed.Text is { Length: > MaxText }) return TypedResults.BadRequest();
            if (!open.TryGetValue(id, out var terminal)) return TypedResults.NotFound();
            try
            {
                await terminal.SendAsync(new TerminalInput(typed.Text ?? "", typed.Rows, typed.Columns), cancellation);
                return TypedResults.NoContent();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                return TypedResults.NotFound();
            }
        });
    }
}
