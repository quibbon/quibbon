using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Quibbon.Accounts;
using Quibbon.Fleet;
using Quibbon.Owners;

namespace Quibbon.Tests;

/// <summary>What somebody could try on a hub for customers: another customer, one of the people who run it, or whoever broke into it.</summary>
public partial class FleetTests
{
    [Test]
    public async Task The_team_cannot_become_somebody_of_a_customer()
    {
        var (care, team) = await OpenForCustomersAsync();
        using var _ = team;
        using var mia = await JoinTeamAsync(care, "mia", care.Miller);
        var id = Accounts.Of(care.Miller.Id).Single().Id;

        // The code would be a way in as mia.
        using var made = await team.PostAsJsonAsync($"/api/accounts/{id}/code", new { });
        Assert.That(await made.Content.ReadAsStringAsync(), Does.Not.Match("[0-9a-zA-Z]{20}"));
        Assert.That(await mia.LookAsync(), Is.EqualTo(HttpStatusCode.OK), "nothing happened to her passkey");

        // Neither is it one to remove everybody and to begin again.
        Assert.That(await PostAsync(team, $"/api/accounts/{id}/remove", new { }), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await PostAsync(team, "/api/accounts", new { name = "spy", role = "viewer", client = care.Miller.Id, mayApprove = true, isOwner = true }), Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task The_team_cannot_send_the_questions_of_a_customer_to_an_AI_of_its_own()
    {
        var (care, team) = await OpenForCustomersAsync();
        using var _ = team;
        using var mia = await JoinTeamAsync(care, "mia", care.Miller);
        Assert.That(await PostAsync(team, $"/api/clients/{care.Miller.Id}/ai-key", new { key = "sk-ant-of-the-team" }), Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await PostAsync(team, $"/api/clients/{care.Miller.Id}/ai-key/remove", new { }), Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task A_hub_cannot_use_up_the_numbers_of_the_lists()
    {
        using var anna = new TestPasskey("anna");
        Directory.CreateDirectory(Path.Combine(_folder.Path, "web1"));
        var desk = DeskFor(new Settings { Fleet = { Hub = Key("hub").Id, Access = "owner", Owners = [anna.Line], ApprovalPage = TestPasskey.Page } }, "web1");
        var last = new PeopleList("t1", int.MaxValue, PeopleList.Write([anna.Key()]));
        Assert.That(Reason(desk, last, anna.Sign(last)), Does.Contain("number"));
        Assert.That((await desk.PeopleAsync(default)).Version, Is.Zero);
    }

    [Test]
    public void A_server_that_lies_about_its_list_does_not_spoil_the_next_one_for_the_others()
    {
        var client = Clients.Add("Smith").Id;
        var (_, code) = Accounts.Add("sam", Role.Viewer, client);
        Assert.That(code, Is.Not.Empty);
        Lists.Saw(client, 900_000);
        Assert.That(Lists.HighestOf(client), Is.LessThan(PeopleList.MostAhead));
    }

    [Test]
    public async Task No_changed_bit_of_a_signature_counts()
    {
        using var anna = new TestPasskey("anna");
        Directory.CreateDirectory(Path.Combine(_folder.Path, "web1"));
        var desk = DeskFor(new Settings { Fleet = { Hub = Key("hub").Id, Access = "owner", Owners = [anna.Line], ApprovalPage = TestPasskey.Page } }, "web1");
        var statement = new Statement(Key("web1").Id, "web1", await desk.AskAsync(default), "Approve:1", "approve", "Restart nginx");
        var list = new PeopleList("t1", 1, PeopleList.Write([anna.Key()]));
        var (forStatement, forList) = (anna.Sign(new ToSign(statement.Server, statement.Machine, statement.Number, statement.Subject, statement.Choice, statement.Text, [])), anna.Sign(list));
        var tried = 0;
        foreach (var signature in Changed(forStatement))
        {
            Assert.ThrowsAsync<RejectedException>(() => desk.CheckAsync(statement, signature, default));
            tried++;
        }

        foreach (var signature in Changed(forList.Answer))
        {
            Assert.ThrowsAsync<RejectedException>(() => desk.ChangePeopleAsync(new SignedPeople(list, [forList with { Answer = signature }]), default));
            tried++;
        }

        // One kind is worth nothing for the other, and the untouched ones are good.
        Assert.ThrowsAsync<RejectedException>(() => desk.CheckAsync(statement, forList.Answer, default));
        Assert.ThrowsAsync<RejectedException>(() => desk.ChangePeopleAsync(new SignedPeople(list, [forList with { Answer = forStatement }]), default));
        Assert.That(tried, Is.GreaterThan(3000));
        Assert.That(await desk.CheckAsync(statement, forStatement, default), Is.EqualTo("anna"));
        Assert.That(await desk.ChangePeopleAsync(new SignedPeople(list, [forList]), default), Is.EqualTo(1));

        static IEnumerable<OwnerSignature> Changed(OwnerSignature good)
        {
            foreach (var text in Bits(good.ClientData!)) yield return good with { ClientData = text };
            foreach (var text in Bits(good.AuthenticatorData!)) yield return good with { AuthenticatorData = text };
            foreach (var text in Bits(good.Signature!)) yield return good with { Signature = text };
        }

        static IEnumerable<string> Bits(string text)
        {
            var bytes = System.Buffers.Text.Base64Url.DecodeFromChars(text);
            for (var i = 0; i < bytes.Length * 8; i++)
            {
                bytes[i / 8] ^= (byte)(1 << (i % 8));
                yield return System.Buffers.Text.Base64Url.EncodeToString(bytes);
                bytes[i / 8] ^= (byte)(1 << (i % 8));
            }
        }
    }

    [Test]
    public async Task An_old_command_does_not_bring_back_an_old_list()
    {
        using var anna = new TestPasskey("anna");
        using var max = new TestPasskey("max");
        Directory.CreateDirectory(Path.Combine(_folder.Path, "web1"));
        var settings = new Settings { Fleet = { Hub = Key("hub").Id, Access = "owner", Owners = [anna.Line], ApprovalPage = TestPasskey.Page, FirstList = 1 } };
        PeopleList with = new("t1", 2, PeopleList.Write([anna.Key(), max.Key()])), without = new("t1", 3, PeopleList.Write([anna.Key()]));
        var (signedWith, signedWithout) = (new SignedPeople(with, [anna.Sign(with)]), new SignedPeople(without, [anna.Sign(without)]));
        var desk = DeskFor(settings, "web1");
        await desk.ChangePeopleAsync(signedWith, default);
        await desk.ChangePeopleAsync(signedWithout, default);

        // Root runs an older command from the history of the shell. The hub was broken into, and still has the list with max on it.
        settings.Fleet.FirstList = 2;
        desk = DeskFor(settings, "web1");
        Assert.That(Reason(desk, with, anna.Sign(with)), Does.Contain("newer list"));
        Assert.That(await desk.ChangePeopleAsync(signedWithout, default), Is.EqualTo(3), "the newest one still counts");
        Assert.That(await NamesAsync(desk), Is.EqualTo("anna"));
    }

    [Test]
    public async Task A_server_goes_only_to_the_client_of_the_owner_whom_it_trusts()
    {
        var care = await OpenForTeamsAsync();
        using var mia = await JoinTeamAsync(care, "mia", care.Miller);
        using var jo = await JoinTeamAsync(care, "jo", care.Jones);
        using var server = new Visitor(care.Port);
        // Jo sends mia a link to the approval page, with mia's own passkey and jo's code in it. She would run the command, and jo would see her server.
        using var asked = await jo.PostAsync("/api/team/servers", new { name = "web1" });
        var code = (string)(await asked.Content.ReadFromJsonAsync<JsonNode>())!["code"]!;
        var owner = PeopleBook.LinesOf(Accounts.Of(care.Miller.Id).Single()).Single().Id;
        using var added = await server.PostAsync("/api/client/server", new { code, id = Key("a").Id, owners = new[] { owner } });
        Assert.That(added.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That(care.Hub.FindOf(care.Jones.Id, "web1"), Is.Null);
    }

    [Test, Explicit("It needs a browser. dotnet test tests/Quibbon.Tests --filter FullyQualifiedName~in_a_browser")]
    public async Task A_known_passkey_under_another_name_is_new_in_a_browser()
    {
        var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(Path.GetDirectoryName(Here())!, "PeopleListBrowser.js"));
        using var node = Process.Start(start)!;
        var (said, problems) = (node.StandardOutput.ReadToEndAsync(), node.StandardError.ReadToEndAsync());
        await node.WaitForExitAsync();
        TestContext.Out.WriteLine(await said);
        Assert.That(node.ExitCode, Is.Zero, await problems);

        static string Here([CallerFilePath] string path = "") => path;
    }
}
