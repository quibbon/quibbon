using System.Diagnostics;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Quibbon.Accounts;
using Quibbon.Fleet;

namespace Quibbon.Tests;

public partial class FleetTests
{
    /// <summary>An owner adds a server and somebody else, in a real browser with simulated passkeys and with the real approval page. See the other test for what it needs.</summary>
    [Test, Explicit("It needs a browser. dotnet test tests/Quibbon.Tests --filter FullyQualifiedName~in_a_browser")]
    public async Task An_owner_adds_a_server_and_a_person_in_a_browser()
    {
        var care = await OpenForTeamsAsync();
        care.Hub.LetsTeamLook = Clients.LetsTeamLook;
        var (account, code) = Accounts.Add("mia", Role.Viewer, care.Miller.Id);
        Accounts.SetMayApprove(account.Id, true, isOwner: true);
        var start = new ProcessStartInfo("node") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { Path.Combine(Path.GetDirectoryName(Here())!, "ClientTeamBrowser.js"), $"https://{CareHost}:{care.Port}", TeamPage, $"hub.example.test:5089/{Key("hub").Id}", code, care.Dashboard, DashboardToken }) start.ArgumentList.Add(argument);
        using var node = Process.Start(start)!;
        var problems = node.StandardError.ReadToEndAsync();
        using var server = new Visitor(care.Port);
        (FleetLink Link, Quibbon.Owners.OwnerDesk Desk, FakeServices Services)? joined = null;
        try
        {
            while (await node.StandardOutput.ReadLineAsync() is { } line)
            {
                TestContext.Out.WriteLine(line);
                if (line.StartsWith("COMMAND ", StringComparison.Ordinal))
                {
                    // What the command does on the server.
                    var parts = Regex.Match(line, "--owner '(.+?)' --list (\\d+) .*#server/([0-9a-f]+)'");
                    using var added = await server.PostAsync("/api/client/server", new { code = parts.Groups[3].Value, id = Key("web1").Id, owners = new[] { parts.Groups[1].Value.Split('=')[1].Split('.')[0] } });
                    Assert.That(added.StatusCode, Is.EqualTo(HttpStatusCode.OK));

                    joined = StageJoined(care, "web1", care.Miller, parts.Groups[1].Value, int.Parse(parts.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture), Restart("p1"));
                }
                else if (line == "PASS") await CareFor(care.Hub).PassOnAsync(default);
                else continue;
                await node.StandardInput.WriteLineAsync("done");
            }

            await node.WaitForExitAsync();
            Assert.That(node.ExitCode, Is.Zero, await problems);
            Assert.That(joined!.Value.Services.Restarted, Is.EqualTo(new[] { "nginx" }));
            Assert.That(await NamesAsync(joined.Value.Desk), Is.EqualTo("mia"));
        }
        finally
        {
            if (!node.HasExited) node.Kill(entireProcessTree: true);
            joined?.Link.Dispose();
        }

        static string Here([CallerFilePath] string path = "") => path;
    }
}
