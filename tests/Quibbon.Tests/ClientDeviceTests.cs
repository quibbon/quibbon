using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Quibbon.Accounts;

namespace Quibbon.Tests;

/// <summary>Another device of somebody who belongs to a client adds its own passkey with a code.</summary>
public partial class FleetTests
{
    private static async Task<HttpResponseMessage> AskForCodeAsync(Visitor who, Visitor.Passkey? key = null, object? signedFor = null) =>
        await who.PostAsync("/api/me/passkeys/device", await who.SignAsync(await who.PostAsync("/api/me/passkeys/ask", signedFor ?? new { byCode = true }), key));

    /// <returns>The id that the page knows, and the code in the link.</returns>
    private static async Task<(string Id, string Code)> MakeCodeAsync(Visitor who)
    {
        using var response = await AskForCodeAsync(who);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var made = (await response.Content.ReadFromJsonAsync<JsonNode>())!;
        return ((string)made["id"]!, ((string)made["link"]!).Split("/#device/")[1]);
    }

    private static async Task<HttpResponseMessage> JoinWithCodeAsync(Visitor device, string code, string name = "Phone")
    {
        var asked = await device.PostAsync("/api/client/device", new { value = code });
        return asked.IsSuccessStatusCode ? await device.PostAsync("/api/client/device/join", await device.MakeAsync(asked, device.Own, code, name)) : asked;
    }

    private static async Task<(bool IsOpen, string? Added)> StateOfCodeAsync(Visitor who, string id)
    {
        var state = (await (await who.GetAsync($"/api/me/passkeys/device/{id}")).Content.ReadFromJsonAsync<JsonNode>())!;
        return ((bool)state["isOpen"]!, (string?)state["added"]?["name"]);
    }

    [Test]
    public async Task Another_device_adds_its_own_passkey_with_a_code()
    {
        var care = await OpenForClientsAsync();
        using var mia = await JoinAsync(care, "mia", care.Miller);
        _announced.Texts.Clear();
        using var response = await AskForCodeAsync(mia);
        var made = (await response.Content.ReadFromJsonAsync<JsonNode>())!;
        var (id, link) = ((string)made["id"]!, (string)made["link"]!);
        Assert.That(link, Does.Match($"^https://{CareHost}:{care.Port}/#device/[0-9a-f]{{32}}$"));
        Assert.That((((string)made["path"]!)[0], (int)made["size"]! > 30, (DateTimeOffset)made["until"]! - _clock.Now), Is.EqualTo(('M', true, TimeSpan.FromMinutes(10))));
        var code = link.Split("/#device/")[1];
        Assert.That(await StateOfCodeAsync(mia, id), Is.EqualTo((true, (string?)null)));

        // It says whose account it is, and opens nothing before the passkey is there.
        using var phone = new Visitor(care.Port);
        var asked = await phone.PostAsync("/api/client/device", new { value = code });
        var question = (await asked.Content.ReadFromJsonAsync<JsonNode>())!;
        Assert.That(((string)question["name"]!, (string)question["client"]!), Is.EqualTo(("mia", Miller)));
        Assert.That((await phone.LookAsync(), Accounts.FindByName("mia")!.Passkeys.Count, _announced.Texts.Count), Is.EqualTo((HttpStatusCode.Unauthorized, 1, 0)));

        // A try that failed does not use it up.
        phone.LooksAtFace = false;
        Assert.That((await JoinWithCodeAsync(phone, code)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        phone.LooksAtFace = true;
        Assert.That((await JoinWithCodeAsync(phone, code, " My\nphone ")).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((await phone.LookAsync(), await mia.LookAsync()), Is.EqualTo((HttpStatusCode.OK, HttpStatusCode.OK)), "the one from before stays signed in");
        Assert.That(await StateOfCodeAsync(mia, id), Is.EqualTo((false, "My phone")));
        Assert.That((await mia.PasskeysAsync()).Select(p => (string)p!["name"]!), Is.EqualTo(new[] { "Laptop", "My phone" }));
        Assert.That(_announced.Texts.Single(), Does.Contain($"mia of the client {Miller} added another device with a code"));
        Assert.That((await phone.SignInAsync()).StatusCode, Is.EqualTo(HttpStatusCode.NoContent), "also the next time");

        using var late = new Visitor(care.Port);
        Assert.That((await JoinWithCodeAsync(late, code)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "it works once");

        // The page where it was made can remove it, with a passkey.
        var added = (string)(await mia.PasskeysAsync())[1]!["id"]!;
        Assert.That((await mia.RemoveAsync(added)).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((await phone.LookAsync(), await StateOfCodeAsync(mia, id)), Is.EqualTo((HttpStatusCode.Unauthorized, (false, (string?)null))));

        // Only its hash is kept, and nothing on the disk or in a log has the code.
        Assert.That(AuditText, Does.Contain("\"device_code_made\"").And.Contain("\"passkey_added\"").And.Contain("My phone"));
        foreach (var file in Directory.EnumerateFiles(_folder.Path, "*", SearchOption.AllDirectories))
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Assert.That(await new StreamReader(stream).ReadToEndAsync(), Does.Not.Contain(code), file);
        }

        Assert.That(_logged.Concat(_announced.Texts).Where(l => l.Contains(code, StringComparison.Ordinal)), Is.Empty);
        Assert.That(Accounts.DeviceCodeOf(Accounts.FindByName("mia")!.Id, id)!.Value.Kept.ToString(), Does.Not.Contain(code));
    }

    [Test]
    public async Task A_code_for_a_device_takes_a_signature_for_just_that()
    {
        var care = await OpenForClientsAsync();
        using var mia = await JoinAsync(care, "mia", care.Miller);
        using var jo = await JoinAsync(care, "jo", care.Jones);
        Assert.That((await mia.PostAsync("/api/me/passkeys/device")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "a sign-in alone");
        Assert.That((await AskForCodeAsync(mia, signedFor: new { })).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "signed for adding a passkey here");
        Assert.That((await AskForCodeAsync(mia, jo.Own)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "signed by somebody else");
        Assert.That((await jo.PostAsync("/api/me/passkeys/device", await mia.SignAsync(await mia.PostAsync("/api/me/passkeys/ask", new { byCode = true })))).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "sent by somebody else");
        Assert.That((await mia.PostAsync("/api/me/passkeys/confirm", await mia.SignAsync(await mia.PostAsync("/api/me/passkeys/ask", new { byCode = true })))).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "and it is good for nothing else");
        var signed = await mia.SignAsync(await mia.PostAsync("/api/me/passkeys/ask", new { byCode = true }));
        Assert.That((await mia.PostAsync("/api/me/passkeys/device", signed)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await mia.PostAsync("/api/me/passkeys/device", signed)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "once");

        // Somebody else learns nothing of it, and cannot end it.
        var (id, code) = await MakeCodeAsync(mia);
        Assert.That(await StateOfCodeAsync(jo, id), Is.EqualTo((false, (string?)null)));
        await jo.PostAsync($"/api/me/passkeys/device/{id}/end");
        Assert.That(await StateOfCodeAsync(mia, id), Is.EqualTo((true, (string?)null)));
        Assert.That((await mia.PostAsync($"/api/me/passkeys/device/{id}/end")).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        using var phone = new Visitor(care.Port);
        Assert.That((await JoinWithCodeAsync(phone, code)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "closed");
        for (var i = 0; i < ClientApp.MostChanges; i++) await AskForCodeAsync(mia);
        Assert.That((await AskForCodeAsync(mia)).StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
    }

    [Test]
    public async Task A_code_for_a_device_ends_with_everything_it_depends_on()
    {
        var care = await OpenForClientsAsync();
        using var mia = await JoinAsync(care, "mia", care.Miller);
        var me = Accounts.FindByName("mia")!;
        var answers = new HashSet<string>();

        async Task EndsAsync(string why, Func<Task> end, Func<Task>? back = null)
        {
            var code = (await MakeCodeAsync(mia)).Code;
            // The other device has a good question already.
            using var phone = new Visitor(care.Port);
            var answer = await phone.MakeAsync(await phone.PostAsync("/api/client/device", new { value = code }), phone.Own, code);
            await end();
            foreach (var refused in new[] { await phone.PostAsync("/api/client/device/join", answer), await phone.PostAsync("/api/client/device", new { value = code }) })
            {
                Assert.That(refused.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), why);
                answers.Add(await refused.Content.ReadAsStringAsync());
            }

            Assert.That((await phone.LookAsync(), Accounts.FindByPasskey(phone.Own.Id)), Is.EqualTo((HttpStatusCode.Unauthorized, (Account?)null)), why);
            if (back is not null) await back();
        }

        await EndsAsync("a newer code", () => MakeCodeAsync(mia));
        await EndsAsync("ten minutes", () => Task.FromResult(_clock.Now += TimeSpan.FromMinutes(10)));
        // The limit for strangers counts by the real time, so the rest has an entrance of its own.
        care = care with { App = await AgainAsync(care), Port = care.Port };
        await EndsAsync("the last day of the client", () => Task.FromResult(Clients.SetLimits(care.Miller.Id, null, null, Clients.Today.AddDays(-1))), async () =>
        {
            Assert.That((await AskForCodeAsync(mia)).StatusCode, Is.EqualTo(HttpStatusCode.Conflict), "no new one either");
            Clients.SetLimits(care.Miller.Id, null, null);
        });
        using var key = new Visitor.Passkey();
        Assert.That((await mia.AddAsync(key, "Key")).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        // It was made with the first passkey, and the second one removes that.
        using var second = new Visitor(care.Port);
        Assert.That((await second.SignInAsync(key)).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        await EndsAsync("the passkey that allowed it", async () => Assert.That((await second.RemoveAsync(me.Passkeys[0].Id, key)).StatusCode, Is.EqualTo(HttpStatusCode.NoContent)));
        care = care with { App = await AgainAsync(care) };
        string link = "";
        using (var again = new Visitor(care.Port)) Assert.That((await again.PostAsync("/api/client/device", new { value = "" })).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        foreach (var (why, end) in new (string, Action)[] { ("a new invitation", () => link = Accounts.Invite(me.Id)!.Value.Code), ("the account", () => Accounts.Remove(me.Id)) })
        {
            if (link.Length > 0) Assert.That((await mia.JoinAsync(link)).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
            else Assert.That((await JoinFreshAsync()).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
            await EndsAsync(why, () => { end(); return Task.CompletedTask; });
        }

        using var jo = await JoinAsync(care, "jo", care.Jones);
        var ofJo = (await MakeCodeAsync(jo)).Code;
        Clients.Remove(care.Jones.Id);
        using var last = new Visitor(care.Port);
        Assert.That((await JoinWithCodeAsync(last, ofJo)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "the client");
        foreach (var nonsense in new[] { "", "x", new string('0', 32) }) answers.Add(await (await last.PostAsync("/api/client/device", new { value = nonsense })).Content.ReadAsStringAsync());
        Assert.That(answers, Has.Count.EqualTo(1), "every bad code gets the same answer");

        async Task<HttpResponseMessage> JoinFreshAsync() => await mia.JoinAsync(Accounts.Invite(me.Id)!.Value.Code);
    }

    /// <summary>The same address after a restart of the entrance, where the limits begin again.</summary>
    private async Task<ClientApp> AgainAsync(Care care)
    {
        _running.Remove(care.App);
        await care.App.StopAsync(default);
        await care.App.DisposeAsync();
        return await OpenAsync(care.Settings);
    }

    [Test]
    public async Task An_invitation_and_a_code_for_a_device_are_not_the_same()
    {
        var care = await OpenForClientsAsync();
        using var mia = await JoinAsync(care, "mia", care.Miller);
        var (code, invitation) = ((await MakeCodeAsync(mia)).Code, InviteOf("max", care.Miller));
        using var phone = new Visitor(care.Port);
        Assert.That((await phone.JoinAsync(code)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await JoinWithCodeAsync(phone, invitation)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        // Also not with a question from the other route.
        var asDevice = await phone.MakeAsync(await phone.PostAsync("/api/client/device", new { value = code }), phone.Own, invitation);
        var asInvited = await phone.MakeAsync(await phone.PostAsync("/api/client/invited", new { value = invitation }), phone.Own, code);
        Assert.That((await phone.PostAsync("/api/client/join", asDevice)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await phone.PostAsync("/api/client/device/join", asInvited)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(await Accounts.JoinAsync(code, "a long enough password", default), Is.Null);
        Assert.That((Accounts.FindByName("mia")!.Passkeys.Count, Accounts.FindByName("max")!.Passkeys.Count), Is.EqualTo((1, 0)));

        // Two devices with a good question each, at the same time.
        using var other = new Visitor(care.Port);
        var tries = new List<(Visitor Who, object Answer)>();
        foreach (var who in new[] { phone, other }) tries.Add((who, await who.MakeAsync(await who.PostAsync("/api/client/device", new { value = code }), who.Own, code)));
        var results = await Task.WhenAll(tries.Select(t => t.Who.PostAsync("/api/client/device/join", t.Answer)));
        Assert.That(results.Select(r => r.StatusCode), Is.EquivalentTo(new[] { HttpStatusCode.NoContent, HttpStatusCode.NotFound }));
        Assert.That(Accounts.FindByName("mia")!.Passkeys, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task The_guide_is_for_everybody_and_needs_no_script()
    {
        var care = await OpenForClientsAsync();
        using var stranger = new Visitor(care.Port);
        using var response = await stranger.GetAsync("/guide");
        var page = await response.Content.ReadAsStringAsync();
        Assert.That((response.StatusCode, response.Content.Headers.ContentType!.MediaType), Is.EqualTo((HttpStatusCode.OK, "text/html")));
        Assert.That(page, Does.Contain("Add your phone or another device").And.Contain("Approve a fix").And.Not.Contain("<script").And.Not.Contain("{product}").And.Not.Contain(Miller).And.Not.Contain("http"));
    }

    [Test]
    public async Task A_person_of_a_client_can_get_the_right_to_approve_from_the_start()
    {
        var care = await OpenForClientsAsync();
        using var owner = await SignInWithTokenAsync(care.Dashboard);
        Assert.That(await PostAsync(owner, "/api/accounts", new { name = "mia", role = "viewer", client = care.Miller.Id, mayApprove = true }), Is.EqualTo(HttpStatusCode.BadRequest), "without an address for clients");
        Assert.That(Accounts.FindByName("mia"), Is.Null);
        _running.OfType<Microsoft.AspNetCore.Builder.WebApplication>().Single().Services.GetRequiredService<Settings>().ClientAccess.Url = care.Settings.ClientAccess.Url;
        Assert.That(await PostAsync(owner, "/api/accounts", new { name = "mia", role = "viewer", client = care.Miller.Id, mayApprove = true }), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await PostAsync(owner, "/api/accounts", new { name = "max", role = "viewer", client = care.Miller.Id }), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await PostAsync(owner, "/api/accounts", new { name = "eva", role = "operator", mayApprove = true }), Is.EqualTo(HttpStatusCode.BadRequest), "somebody of the team has a role");
        Assert.That((Accounts.FindByName("mia")!.MayApprove, Accounts.FindByName("max")!.MayApprove, Accounts.FindByName("eva")), Is.EqualTo((true, false, (Account?)null)));
        Assert.That(AuditText.Split('\n').Count(l => l.Contains("\"account_approve\"", StringComparison.Ordinal)), Is.EqualTo(1));
    }

    [Test]
    public void A_code_for_a_device_keeps_to_ten_passkeys()
    {
        KeptPasskey Made(byte id) => new([id], [2], _clock.Now, 0, [], true, false, false);
        var (mia, first) = Accounts.Join(Accounts.Add("mia", Role.Viewer, "c1").Code, Made(0), "")!.Value;
        for (byte i = 1; i < AccountBook.MostPasskeys - 1; i++) Accounts.AddPasskey(mia.Id, mia.Stamp, Made(i), "x");
        Assert.That((Accounts.MakeDeviceCode(mia.Id, "old", first.Id), Accounts.MakeDeviceCode(mia.Id, mia.Stamp, "none")), Is.EqualTo((((DeviceCode, string)?)null, ((DeviceCode, string)?)null)));
        var (kept, code) = Accounts.MakeDeviceCode(mia.Id, mia.Stamp, first.Id)!.Value;
        Assert.That(kept.Hash, Is.Not.EqualTo(code));
        Accounts.AddPasskey(mia.Id, mia.Stamp, Made(50), "the tenth");
        Assert.Throws<RejectedException>(() => Accounts.JoinDevice(code, Made(51), "one more"));
        Assert.Throws<RejectedException>(() => Accounts.MakeDeviceCode(mia.Id, mia.Stamp, first.Id));
        Assert.That(Accounts.Find(mia.Id)!.Passkeys, Has.Count.EqualTo(AccountBook.MostPasskeys));
        var team = Accounts.Add("anna", Role.Administrator).Account;
        Assert.That(Accounts.MakeDeviceCode(team.Id, team.Stamp, first.Id), Is.Null, "nobody of the team");
    }
}
