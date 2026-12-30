using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Quibbon.Accounts;

namespace Quibbon.Tests;

/// <summary>A cookie counts as long as its sign-in, and not longer.</summary>
public class SignInTests
{
    private static readonly string Token = new('t', 48);
    private readonly FakeClock _clock = new() { Now = DateTimeOffset.UtcNow };
    private TempFolder _folder = null!;

    [SetUp]
    public void SetUp() => _folder = new TempFolder();

    [TearDown]
    public void TearDown() => _folder.Dispose();

    private string FilePath => Path.Combine(_folder.Path, "sign-ins.json");

    private async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        DashboardAuth.AddTo(builder.Services, "0123456789abcdef", Token, null, new SignIns(FilePath, _clock));
        builder.Services.AddDataProtection().PersistKeysToFileSystem(Directory.CreateDirectory(Path.Combine(_folder.Path, "keys")));
        var app = builder.Build();
        app.Urls.Add("http://127.0.0.1:0");
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapPost("/in", (HttpContext context) => DashboardAuth.SignInAsync(context, null));
        app.MapPost("/out", async (HttpContext context) => await context.SignOutAsync());
        app.MapGet("/", () => "").RequireAuthorization();
        await app.StartAsync();
        return app;
    }

    /// <param name="cookie">As a browser that has a copy of it would send it.</param>
    private static async Task<(HttpStatusCode Status, string Cookie)> CallAsync(WebApplication app, string path, string cookie = "")
    {
        using var http = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(app.Urls.Single()) };
        using var request = new HttpRequestMessage(path == "/" ? HttpMethod.Get : HttpMethod.Post, path);
        if (cookie.Length > 0) request.Headers.Add("Cookie", cookie);
        using var response = await http.SendAsync(request);
        return (response.StatusCode, response.Headers.TryGetValues("Set-Cookie", out var set) ? set.Last().Split(';')[0] : "");
    }

    [Test]
    public async Task Signing_out_ends_the_sign_in_for_every_copy_of_its_cookie()
    {
        await using var app = await StartAsync();
        var (mine, other) = ((await CallAsync(app, "/in")).Cookie, (await CallAsync(app, "/in")).Cookie);
        Assert.That(((await CallAsync(app, "/", mine)).Status, (await CallAsync(app, "/", other)).Status), Is.EqualTo((HttpStatusCode.OK, HttpStatusCode.OK)));
        await CallAsync(app, "/out", mine);
        Assert.That(((await CallAsync(app, "/", mine)).Status, (await CallAsync(app, "/", other)).Status), Is.EqualTo((HttpStatusCode.Unauthorized, HttpStatusCode.OK)));

        // Whoever signs in again in the same browser has one sign-in, not two.
        var again = (await CallAsync(app, "/in", other)).Cookie;
        Assert.That(((await CallAsync(app, "/", other)).Status, (await CallAsync(app, "/", again)).Status), Is.EqualTo((HttpStatusCode.Unauthorized, HttpStatusCode.OK)));
    }

    [Test]
    public async Task A_sign_in_outlasts_a_restart_and_its_file_opens_nothing()
    {
        string cookie;
        await using (var app = await StartAsync()) cookie = (await CallAsync(app, "/in")).Cookie;
        await using (var app = await StartAsync()) Assert.That((await CallAsync(app, "/", cookie)).Status, Is.EqualTo(HttpStatusCode.OK));

        // Without the file, the key of the cookies alone is not enough.
        File.Delete(FilePath);
        await using (var app = await StartAsync()) Assert.That((await CallAsync(app, "/", cookie)).Status, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task Using_it_makes_a_sign_in_last_longer_and_without_that_it_ends()
    {
        await using var app = await StartAsync();
        var cookie = (await CallAsync(app, "/in")).Cookie;
        for (var i = 0; i < 4; i++)
        {
            _clock.Now += TimeSpan.FromDays(4);
            Assert.That((await CallAsync(app, "/", cookie)).Status, Is.EqualTo(HttpStatusCode.OK));
        }

        _clock.Now += TimeSpan.FromDays(7.1);
        Assert.That((await CallAsync(app, "/", cookie)).Status, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task One_person_has_only_so_many_sign_ins()
    {
        await using var app = await StartAsync();
        var first = (await CallAsync(app, "/in")).Cookie;
        for (var i = 0; i < 50; i++) await CallAsync(app, "/in");
        Assert.That((await CallAsync(app, "/", first)).Status, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await File.ReadAllTextAsync(FilePath)).Split("\"hash\"").Length - 1, Is.EqualTo(50));
    }
}
