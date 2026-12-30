using System.Diagnostics;
using System.Runtime.CompilerServices;
using Quibbon.Accounts;
using Quibbon.Fleet;

namespace Quibbon.Tests;

public partial class FleetTests
{
    /// <summary>The real pages in a real browser with simulated passkeys: the dashboard of the clients and the approval page. Needs Node.js with Playwright, and with PICTURES a folder for pictures.</summary>
    [Test, Explicit("It needs a browser. dotnet test tests/Quibbon.Tests --filter FullyQualifiedName~in_a_browser")]
    public async Task An_owner_goes_to_the_approval_page_and_back_in_a_browser()
    {
        var care = await OpenForClientsAsync();
        _canWatch = true;
        care.Settings.ClientAccess.ApprovalPage = TestPasskey.Page;
        string CodeOf(string name, bool may, bool isOwner)
        {
            var (account, code) = Accounts.Add(name, Role.Viewer, care.Miller.Id);
            Accounts.SetMayApprove(account.Id, may, isOwner);
            return code;
        }

        var start = new ProcessStartInfo("node") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { Path.Combine(Path.GetDirectoryName(Here())!, "ClientOrderBrowser.js"), $"https://{CareHost}:{care.Port}", TestPasskey.Page, CodeOf("mia", true, true), CodeOf("eva", true, false), CodeOf("max", false, false) })
            start.ArgumentList.Add(argument);
        using var node = Process.Start(start)!;
        var problems = node.StandardError.ReadToEndAsync();
        FakeServices? services = null;
        FleetLink? link = null;
        try
        {
            while (await node.StandardOutput.ReadLineAsync() is { } line)
            {
                TestContext.Out.WriteLine(line);
                if (!line.StartsWith("TRUST ", StringComparison.Ordinal)) continue;
                // What root does on the server, with the line of the approval page.
                (link, services, _, _) = StageOwned(care, line[6..], Restart("p1"), Restart("p2"));
                await node.StandardInput.WriteLineAsync("done");
            }

            await node.WaitForExitAsync();
            Assert.That(node.ExitCode, Is.Zero, await problems);
            Assert.That(services!.Restarted, Is.EqualTo(new[] { "nginx" }));
        }
        finally
        {
            if (!node.HasExited) node.Kill(entireProcessTree: true);
            link?.Dispose();
        }

        static string Here([CallerFilePath] string path = "") => path;
    }
}
