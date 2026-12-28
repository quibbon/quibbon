using Microsoft.AspNetCore.Http;
using Quibbon.Platform;
using Quibbon.Probes;

namespace Quibbon.Tests;

/// <summary>What other websites in the same browser, and other accounts on the same server, cannot do.</summary>
public sealed class OwnPagesTests
{
    [TestCase("127.0.0.1", true)]
    [TestCase("localhost", true)]
    [TestCase("home.localhost", true)]
    [TestCase("[::1]", true)]
    [TestCase("web-1", true, Description = "in the viewer")]
    [TestCase("care.example.com", true)]
    [TestCase("own.example.com", true)]
    [TestCase("evil.example.net", false)]
    [TestCase("127.0.0.1.evil.example.net", false)]
    [TestCase("localhost.evil.example.net", false)]
    public void Only_known_names_open_the_dashboard(string host, bool isKnown) =>
        Assert.That(OwnPagesOnly.IsKnown(new HostString(host).Host, new DashboardSettings { Url = "http://own.example.com:5088", Hosts = ["care.example.com"] }), Is.EqualTo(isKnown));

    [TestCase("GET", "evil", "cross-site", true)]
    [TestCase("POST", null, null, true, Description = "no browser")]
    [TestCase("POST", "http://127.0.0.1:5088", null, true)]
    [TestCase("POST", "http://127.0.0.1:5090", null, false)]
    [TestCase("POST", "null", null, false)]
    [TestCase("POST", "http://127.0.0.1:5088", "same-site", false)]
    [TestCase("POST", "https://care.example.com", "same-origin", true, Description = "behind a proxy that changes the name")]
    [TestCase("DELETE", null, "cross-site", false)]
    public void Another_page_cannot_change_anything(string method, string? origin, string? site, bool isAllowed)
    {
        var request = new DefaultHttpContext().Request;
        (request.Method, request.Host) = (method, new HostString("127.0.0.1", 5088));
        if (origin is not null) request.Headers.Origin = origin;
        if (site is not null) request.Headers["Sec-Fetch-Site"] = site;
        Assert.That(OwnPagesOnly.IsFromHere(request), Is.EqualTo(isAllowed));
    }

    [Test]
    public void The_viewer_calls_a_server_by_its_name()
    {
        var request = new DefaultHttpContext().Request;
        (request.Method, request.Host, request.Headers.Origin) = ("POST", new HostString("home"), "http://home.localhost:5087");
        Assert.That(OwnPagesOnly.IsFromHere(request), Is.True);
        request.Headers.Origin = "http://shop.localhost:5087";
        Assert.That(OwnPagesOnly.IsFromHere(request), Is.False);
    }

    [TestCase("root:$6$saltsalt$0123456789abcdefghijklmnopqrstuvwxyz./ABCDEF:19000:0:")]
    [TestCase("ale:$y$j9T$abcdefghijklmnop$0123456789abcdefghijklmnopqrstuvwxyz:19000:")]
    [TestCase("hash=$2y$10$0123456789abcdefghijklmnopqrstuvwxyz0123456789ABCDEFG")]
    [TestCase("$argon2id$v=19$m=65536,t=3,p=4$c29tZXNhbHQ$0123456789abcdefghijkl")]
    public void Password_hashes_are_masked(string line) =>
        Assert.That(Redactor.Redact(line), Does.Contain("[redacted]").And.Not.Contain("0123456789"));

    [Test]
    [Platform("Linux")]
    public async Task A_link_of_another_account_is_not_followed()
    {
        if (!Environment.IsPrivilegedProcess) Assert.Ignore("Only root can give a link to somebody else.");
        using var folder = new TempFolder();
        var secret = folder.File("secret", "of root");
        string Link(string name, string target, string owner)
        {
            var path = Path.Combine(folder.Path, name);
            File.CreateSymbolicLink(path, target);
            using var chown = System.Diagnostics.Process.Start("chown", ["-h", owner, path]);
            chown.WaitForExit();
            return path;
        }

        async Task<string> Read(string path) => System.Text.Encoding.UTF8.GetString(await TrustedFile.ReadAsync(path, default));
        Assert.That(await Read(secret), Is.EqualTo("of root"));
        Assert.That(await Read(Link("by-root", "secret", "0")), Is.EqualTo("of root"));
        Assert.That(() => Read(Link("by-other", "secret", "1234")), Throws.TypeOf<IOException>().With.Message.Contains("by-other is a link"));
        // Also when only the folder is a link, or another link is in between.
        Assert.That(() => Read(Path.Combine(Link("folder", folder.Path, "1234"), "secret")), Throws.TypeOf<IOException>());
        Assert.That(() => Read(Link("twice", "by-other", "0")), Throws.TypeOf<IOException>());
        Assert.That(() => TrustedFile.WriteAsync(Path.Combine(folder.Path, "by-other"), [1]), Throws.TypeOf<IOException>());
        Assert.That(await File.ReadAllTextAsync(secret), Is.EqualTo("of root"));

        // Their own file is theirs to show, and a shorter text leaves nothing of the longer one.
        var own = folder.File("own", "a long text");
        using (var chown = System.Diagnostics.Process.Start("chown", ["1234", own])) await chown.WaitForExitAsync();
        await TrustedFile.WriteAsync(Link("to-own", "own", "1234"), "short"u8.ToArray());
        Assert.That(await Read(own), Is.EqualTo("short"));
    }
}
