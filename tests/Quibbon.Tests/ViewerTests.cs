using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Quibbon.Fleet;
using Quibbon.Viewer;

namespace Quibbon.Tests;

/// <summary>The way from the browser on a PC to the dashboard of a server.</summary>
public class ViewerTests
{
    private TempFolder _folder = null!;
    private Settings _settings = null!;
    private Identity _server = null!, _pc = null!, _other = null!;
    private WebApplication _dashboard = null!, _viewer = null!;
    private LinkService? _port;
    private HttpClient _browser = null!;
    private int _viewerPort;
    private int _reached;
    private readonly TaskCompletionSource _left = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [SetUp]
    public async Task SetUp()
    {
        _folder = new TempFolder();
        (_server, _pc, _other) = (Key("server"), Key("pc"), Key("other"));
        (var dashboardPort, _viewerPort, _reached) = (LinkTests.FreePort(), LinkTests.FreePort(), 0);
        _settings = new Settings { Port = LinkTests.FreePort(), Dashboard = { Url = $"http://127.0.0.1:{dashboardPort}" }, Devices = [new DeviceSettings { Name = "laptop", Id = _pc.Id }] };

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        _dashboard = builder.Build();
        _dashboard.Urls.Add(_settings.Dashboard.Url);
        _dashboard.Run(async context =>
        {
            Interlocked.Increment(ref _reached);
            if (context.Request.Path == "/terminal")
            {
                await context.Response.WriteAsync("shop$ ");
                await context.Response.Body.FlushAsync();
                await Task.Delay(Timeout.Infinite, context.RequestAborted).ContinueWith(_ => _left.TrySetResult(), TaskScheduler.Default);
                return;
            }

            if (context.Request.Path == $"/api/where/{_other.Id}")
            {
                await context.Response.WriteAsJsonAsync("shop 1");
                return;
            }

            if (context.Request.Path.StartsWithSegments("/api/where"))
            {
                context.Response.StatusCode = 404;
                return;
            }

            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync();
            context.Response.StatusCode = context.Request.Path == "/missing" ? 404 : 200;
            context.Response.Headers.Append("Set-Cookie", "a=1");
            context.Response.Headers.Append("Set-Cookie", "b=2");
            await context.Response.WriteAsync($"{context.Request.Method} {context.Request.Path}{context.Request.QueryString} {context.Request.Headers.Cookie} {context.Request.ContentType} {body.Length}");
        });
        await _dashboard.StartAsync();
        await StartPortAsync();

        var servers = new ViewerServers(Path.Combine(_folder.Path, "viewer.json"));
        Assert.That(servers.Add("home", $"127.0.0.1:{_settings.Port}/{_server.Id}"), Is.Null);
        _viewer = ViewerApp.Create(servers, _pc, _viewerPort);
        await _viewer.StartAsync();
        _browser = new HttpClient(new SocketsHttpHandler { UseCookies = false, UseProxy = false, AllowAutoRedirect = false });
    }

    [TearDown]
    public async Task TearDown()
    {
        _browser.Dispose();
        await _viewer.DisposeAsync();
        await StopPortAsync();
        await _dashboard.DisposeAsync();
        foreach (var key in new[] { _server, _pc, _other }) key.Dispose();
        _folder.Dispose();
    }

    private Identity Key(string name) => Identity.LoadOrCreate(Path.Combine(_folder.Path, $"{name}.pem"));

    private async Task StartPortAsync()
    {
        _port = new LinkService(_settings, _server, [new DeviceGate(_settings, NullLogger<DeviceGate>.Instance)], NullLogger<LinkService>.Instance);
        await _port.StartAsync(default);
    }

    private async Task StopPortAsync()
    {
        if (_port is null) return;
        await _port.StopAsync(default);
        _port.Dispose();
        _port = null;
    }

    private async Task<(HttpStatusCode Status, string Text, HttpResponseMessage Response)> AskAsync(string host, string path, HttpMethod? method = null, HttpContent? content = null, string? origin = null, string? cookie = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, $"http://127.0.0.1:{_viewerPort}{path}") { Content = content };
        request.Headers.Host = $"{host}:{_viewerPort}";
        if (origin is not null) request.Headers.Add("Origin", origin);
        if (cookie is not null) request.Headers.Add("Cookie", cookie);
        var response = await _browser.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(), response);
    }

    [Test]
    public async Task The_dashboard_works_through_the_viewer()
    {
        var (status, text, response) = await AskAsync("home.localhost", "/api/x%2Fy?q=1", HttpMethod.Post, new StringContent(new string('x', 200_000), Encoding.UTF8, "application/json"), cookie: "quibbon=1");
        Assert.That((status, text), Is.EqualTo((HttpStatusCode.OK, "POST /api/x%2Fy?q=1 quibbon=1 application/json; charset=utf-8 200000")));
        Assert.That(response.Headers.GetValues("Set-Cookie"), Is.EqualTo(new[] { "a=1", "b=2" }));
        Assert.That((await AskAsync("home.localhost", "/missing")).Status, Is.EqualTo(HttpStatusCode.NotFound));

        // As many at once as a browser makes, and more.
        var all = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => AskAsync("home.localhost", $"/{i}")));
        Assert.That(all.Select(a => a.Text), Is.EqualTo(Enumerable.Range(0, 40).Select(i => $"GET /{i}   0")));
    }

    [Test]
    public async Task What_a_terminal_writes_comes_at_once_and_it_ends_with_the_page()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{_viewerPort}/terminal");
        request.Headers.Host = $"home.localhost:{_viewerPort}";
        using (var response = await _browser.SendAsync(request, HttpCompletionOption.ResponseHeadersRead))
        {
            var buffer = new byte[100];
            await using var stream = await response.Content.ReadAsStreamAsync();
            var count = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(Encoding.UTF8.GetString(buffer, 0, count), Is.EqualTo("shop$ "));
        }

        await _left.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public void The_key_of_this_PC_stays_when_the_folder_gets_its_new_name()
    {
        var parent = Directory.CreateDirectory(Path.Combine(_folder.Path, "local")).FullName;
        var former = Directory.CreateDirectory(Path.Combine(parent, "guardkeep-viewer")).FullName;
        File.WriteAllText(Path.Combine(former, "identity.pem"), "the key");
        for (var start = 0; start < 2; start++) Assert.That(File.ReadAllText(Path.Combine(ViewerApp.OwnFolder(parent), "identity.pem")), Is.EqualTo("the key"));
        Assert.That(File.Exists(Path.Combine(former, "identity.pem")), "The old viewer still works.");
    }

    [Test]
    public async Task It_works_again_after_the_server_was_away()
    {
        await AskAsync("home.localhost", "/");
        await StopPortAsync();
        var (status, text, _) = await AskAsync("home.localhost", "/");
        Assert.That(status, Is.EqualTo(HttpStatusCode.BadGateway));
        Assert.That(text, Does.Contain("home cannot be reached"));
        await StartPortAsync();
        await Task.Delay(300);
        Assert.That((await AskAsync("home.localhost", "/")).Status, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task A_server_with_a_closed_port_opens_on_the_hub_that_the_person_chose()
    {
        var own = $"http://localhost:{_viewerPort}";
        await AskAsync("localhost", "/api/servers", HttpMethod.Post, JsonContent.Create(new { name = "shop", line = $"127.0.0.1:{LinkTests.FreePort()}/{_other.Id}" }), own);

        // Any server could say that it is the hub, also one that somebody took over. So that alone leads nowhere.
        var (unknown, page, _) = await AskAsync("shop.localhost", "/");
        Assert.That((unknown, page), Is.EqualTo((HttpStatusCode.BadGateway, page)));
        Assert.That(page, Does.Contain($"href=\"{own}/\""));
        Assert.That((await AskAsync("localhost", "/api/servers/shop/check")).Text, Is.EqualTo("""{"problem":"It does not answer this PC.","hub":"","offers":["home"]}"""));

        foreach (var (hub, from, expected) in new[] { ("home", "http://home.localhost", HttpStatusCode.Forbidden), ("nobody", own, HttpStatusCode.NotFound), ("shop", own, HttpStatusCode.NotFound), ("home", own, HttpStatusCode.NoContent) })
            Assert.That((await AskAsync("localhost", "/api/servers/shop/hub", HttpMethod.Post, JsonContent.Create(new { hub }), from)).Status, Is.EqualTo(expected), $"{hub} {from}");
        var (status, _, response) = await AskAsync("shop.localhost", "/");
        Assert.That((status, response.Headers.Location!.OriginalString), Is.EqualTo((HttpStatusCode.Redirect, $"http://home.localhost:{_viewerPort}/?for=shop#shop%201/overview")));
        Assert.That((await AskAsync("localhost", "/api/servers/shop/check")).Text, Is.EqualTo("""{"problem":"","hub":"home","offers":[]}"""));
        Assert.That((await AskAsync("localhost", "/api/servers/home/check")).Text, Is.EqualTo("""{"problem":"","hub":"","offers":[]}"""));
        Assert.That(new ViewerServers(Path.Combine(_folder.Path, "viewer.json")).HubOf("shop")?.Key, Is.EqualTo("home"), "after a restart");
        Assert.That((await AskAsync("home.localhost", "/")).Status, Is.EqualTo(HttpStatusCode.OK));

        await StopPortAsync();
        var (gone, text, _) = await AskAsync("shop.localhost", "/");
        Assert.That((gone, text), Is.EqualTo((HttpStatusCode.BadGateway, text)));
        Assert.That(text, Does.Contain("shop cannot be reached"));
    }

    [Test]
    public async Task Only_an_added_PC_reaches_the_dashboard()
    {
        await StopPortAsync();
        _settings.Devices.Clear();
        _settings.Devices.Add(new DeviceSettings { Name = "other", Id = _other.Id });
        await StartPortAsync();
        await Task.Delay(300);

        var (status, text, _) = await AskAsync("home.localhost", "/");
        Assert.That(status, Is.EqualTo(HttpStatusCode.BadGateway));
        Assert.That(text, Does.Contain("refused the key"));
        Assert.That(_reached, Is.Zero);
    }

    [Test]
    public async Task The_key_of_a_server_does_not_open_the_dashboard()
    {
        // The hub takes the call of its server, but as a server, which gets no web page.
        var hub = new Hub(Path.Combine(_folder.Path, "servers.json"), null, TimeProvider.System);
        Assert.That(hub.Add("web1", _other.Id), Is.Null);
        using var links = new HubLinks(hub, new HubSettings { Enabled = true, AcceptCalls = true }, _server, NullLogger<HubLinks>.Instance);
        await StopPortAsync();
        _port = new LinkService(_settings, _server, [links, new DeviceGate(_settings, NullLogger<DeviceGate>.Instance)], NullLogger<LinkService>.Instance);
        await _port.StartAsync(default);
        await Task.Delay(300);

        using var link = await LinkCaller.CallAsync(new Peer("127.0.0.1", _settings.Port, _server.Id), _other, test: false, default);
        await link.Stream.WriteAsync("GET / HTTP/1.1\r\nHost: x\r\n\r\n"u8.ToArray());
        var answer = 0;
        try
        {
            answer = await link.Stream.ReadAsync(new byte[1]);
        }
        catch (IOException)
        {
            // Cut off.
        }

        Assert.That(answer, Is.Zero);
        Assert.That(_reached, Is.Zero);
    }

    [Test]
    public async Task Another_website_gets_nothing()
    {
        // evil.example can point its name to this PC. The browser then asks under that name.
        foreach (var host in new[] { "evil.example", "home.localhost.evil.example", "other.localhost", "home" })
            Assert.That((await AskAsync(host, "/")).Status, Is.EqualTo(HttpStatusCode.MisdirectedRequest), host);
        Assert.That(_reached, Is.Zero);

        var added = new { name = "evil", line = $"evil.example/{_other.Id}" };
        foreach (var origin in new[] { null, "http://evil.example", $"http://home.localhost:{_viewerPort}" })
            Assert.That((await AskAsync("localhost", "/api/servers", HttpMethod.Post, JsonContent.Create(added), origin)).Status, Is.EqualTo(HttpStatusCode.Forbidden), origin);
        Assert.That((await AskAsync("localhost", "/api/servers")).Text, Does.Not.Contain("evil"));
    }

    [Test]
    public async Task Servers_are_added_and_removed_on_the_page()
    {
        var own = $"http://localhost:{_viewerPort}";
        Assert.That((await AskAsync("localhost", "/")).Text, Does.Contain("Your servers"));
        Assert.That((await AskAsync("localhost", "/api/servers", HttpMethod.Post, JsonContent.Create(new { name = "vps", line = $"192.0.2.1:99/{_other.Id}" }), own)).Status, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((await AskAsync("localhost", "/api/servers", HttpMethod.Post, JsonContent.Create(new { name = "vps2", line = _other.Id }), own)).Text, Does.Contain("not the line"));
        Assert.That((await AskAsync("localhost", "/api/servers")).Text, Does.Contain(_pc.Id).And.Contain($"http://vps.localhost:{_viewerPort}/"));
        Assert.That((await AskAsync("localhost", "/api/servers/home/check")).Text, Is.EqualTo("""{"problem":"","hub":"","offers":[]}"""));
        Assert.That(new ViewerServers(Path.Combine(_folder.Path, "viewer.json")).All.Select(s => s.Key), Is.EqualTo(new[] { "home", "vps" }), "after a restart");
        Assert.That((await AskAsync("localhost", "/api/servers/vps/remove", HttpMethod.Post, JsonContent.Create(new { }), own)).Status, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((await AskAsync("vps.localhost", "/")).Status, Is.EqualTo(HttpStatusCode.MisdirectedRequest));
    }
}
