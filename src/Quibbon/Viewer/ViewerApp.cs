using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.HttpResults;
using Quibbon.Fleet;

namespace Quibbon.Viewer;

/// <summary>
/// <c>quibbon --view</c> on a person's PC: opens the dashboards of servers in the browser. Only this PC can reach it. Every server has a
/// name of its own, such as <c>http://web1.localhost:5087</c>, so the browser keeps their sign-ins apart.
/// </summary>
public static partial class ViewerApp
{
    private const int DefaultPort = 5087;
    private const string Mark = "X-Quibbon-Viewer";

    // Before version 0.46.0, Quibbon was called Guardkeep.
    private const string FormerMark = "X-Guardkeep-Viewer", FormerFolder = "guardkeep-viewer";

    private sealed record NewServer(string Name, string Line);

    /// <param name="Hub">The hub through which it opens, because it cannot be reached itself.</param>
    /// <param name="Offers">Servers that say they are its hub. The person decides whether that is true.</param>
    private sealed record Check(string Problem, string Hub, IReadOnlyList<string> Offers);

    private sealed record ChosenHub(string Hub);

    /// <param name="folder">Where the key of this PC and the list of servers are. Null: in the person's own folder.</param>
    public static async Task<int> RunAsync(string? folder, string? portText, bool openBrowser)
    {
        var port = DefaultPort;
        if (portText is not null && (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535))
        {
            Console.Error.WriteLine("The port must be between 1 and 65535.");
            return 2;
        }

        var address = $"http://localhost:{port}";
        if (await IsRunningAsync(address, FormerMark))
        {
            Console.Error.WriteLine("The viewer of an older version is still open. Close its window, then start this one again.");
            return 1;
        }

        if (await IsRunningAsync(address, Mark))
        {
            Console.WriteLine($"The viewer is already running: {address}");
            if (openBrowser) Open(address);
            return 0;
        }

        folder = Path.GetFullPath(folder ?? OwnFolder(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create)));
        DefaultPaths.CreatePrivate(folder);
        using var me = Identity.LoadOrCreate(Path.Combine(folder, "identity.pem"));
        await using var app = Create(new ViewerServers(Path.Combine(folder, "servers.json")), me, port);
        try
        {
            await app.StartAsync();
        }
        catch (IOException e)
        {
            Console.Error.WriteLine($"Another program uses port {port}. Choose another one with --view={port + 1}. {e.Message}");
            return 1;
        }

        Console.WriteLine($"The viewer runs at {address}. Keep this window open while you use it.");
        if (openBrowser) Open(address);
        await app.WaitForShutdownAsync();
        return 0;
    }

    internal static WebApplication Create(ViewerServers servers, Identity me, int port)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.WebHost.ConfigureKestrel(o => o.ListenLocalhost(port));
        builder.Logging.AddFilter("Microsoft", LogLevel.Error);
        builder.Services.AddSingleton(_ => new DashboardProxy(me));
        var app = builder.Build();

        app.Use(async (context, next) =>
        {
            // A website can give its own name the address of this PC. Under such a name there is nothing.
            var host = context.Request.Host;
            const string Ending = ".localhost";
            if (host.Port != port && (host.Port is not null || port != 80)) Refuse();
            else if (host.Host == "localhost") await next();
            else if (host.Host == "127.0.0.1" && HttpMethods.IsGet(context.Request.Method)) context.Response.Redirect($"http://localhost:{port}/");
            else if (host.Host.EndsWith(Ending, StringComparison.Ordinal) && host.Host[..^Ending.Length] is var name && servers.Find(name) is { } peer)
                await context.RequestServices.GetRequiredService<DashboardProxy>().PassOnAsync(context, name, peer, servers.HubOf(name));
            else Refuse();

            void Refuse() => context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
        });
        app.Use(async (context, next) =>
        {
            // Changes only come from the viewer's own page.
            if (!HttpMethods.IsGet(context.Request.Method) && context.Request.Headers.Origin != $"http://{context.Request.Host}")
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            Dashboard.AddSafetyHeaders(context.Response);
            context.Response.Headers[Mark] = "1";
            await next();
        });

        Dashboard.MapFile(app, "/", "viewer.html", "text/html; charset=utf-8");
        Dashboard.MapFile(app, "/viewer.js", "viewer.js", "text/javascript; charset=utf-8");
        Dashboard.MapLook(app);
        app.MapGet("/api/servers", () => TypedResults.Ok(new
        {
            me.Id,
            Pc = NotInName().Replace(Environment.MachineName.ToLowerInvariant(), "-").Trim('-'),
            Servers = servers.All.Select(s => new { Name = s.Key, s.Value.Address, Url = $"http://{s.Key}.localhost:{port}/" }),
        }));
        app.MapGet("/api/servers/{name}/check", async Task<Results<NotFound, Ok<Check>>> (string name, DashboardProxy proxy, CancellationToken cancellation) =>
        {
            if (servers.Find(name) is not { } peer) return TypedResults.NotFound();
            var direct = CallAsync();
            // Nobody waits for it when a hub has the answer.
            _ = direct.ContinueWith(d => _ = d.Exception, TaskScheduler.Default);
            if (await proxy.InsteadOfAsync(direct, peer, servers.HubOf(name), cancellation) is { } instead) return TypedResults.Ok(new Check("", instead.Hub, []));
            if (await proxy.OffersAsync(direct, peer, servers.All, cancellation) is { Count: > 0 } offers) return TypedResults.Ok(new Check("It does not answer this PC.", "", offers));

            try
            {
                await direct;
                return TypedResults.Ok(new Check("", "", []));
            }
            catch (IOException e)
            {
                return TypedResults.Ok(new Check(e.Message, "", []));
            }

            async Task CallAsync()
            {
                using var link = await LinkCaller.CallAsync(peer, me, test: true, cancellation);
            }
        });
        app.MapPost("/api/servers", IResult (NewServer added) => servers.Add(added.Name, added.Line) is { } message ? TypedResults.Conflict(new { message }) : TypedResults.NoContent());
        app.MapPost("/api/servers/{name}/hub", IResult (string name, ChosenHub chosen) => servers.SetHub(name, chosen.Hub ?? "") ? TypedResults.NoContent() : TypedResults.NotFound());
        app.MapPost("/api/servers/{name}/remove", IResult (string name) => servers.Remove(name) ? TypedResults.NoContent() : TypedResults.NotFound());
        return app;
    }

    /// <summary>The folder of this person. The servers know this PC by the key in there, so the one from before is copied. The old viewer keeps its own.</summary>
    internal static string OwnFolder(string parent)
    {
        var (folder, former) = (Path.Combine(parent, "quibbon-viewer"), Path.Combine(parent, FormerFolder));
        if (Directory.Exists(folder) || !Directory.Exists(former)) return folder;
        // The folder gets its name last, so that a copy that broke off is not taken for the whole.
        var part = $"{folder}.new";
        if (Directory.Exists(part)) Directory.Delete(part, recursive: true);
        DefaultPaths.CreatePrivate(part);
        foreach (var file in Directory.GetFiles(former)) File.Copy(file, Path.Combine(part, Path.GetFileName(file)));
        Directory.Move(part, folder);
        return folder;
    }

    private static async Task<bool> IsRunningAsync(string address, string mark)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(3) };
        try
        {
            using var response = await http.GetAsync(address);
            return response.Headers.Contains(mark);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    private static void Open(string address)
    {
        try
        {
            using var browser = OperatingSystem.IsWindows() ? Process.Start(new ProcessStartInfo(address) { UseShellExecute = true }) : Process.Start("xdg-open", address);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Console.WriteLine($"Open {address} in your browser.");
        }
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NotInName();
}
