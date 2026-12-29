using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Quibbon.Accounts;

namespace Quibbon.Tests;

/// <summary>
/// What strangers and people of a client can send to the address for clients, beyond what a browser does. The random parts take a moment,
/// or as many seconds as QUIBBON_FUZZ_SECONDS says. The seed of a failure is in its message.
/// </summary>
public partial class FleetTests
{
    private static TimeSpan FuzzTime => TimeSpan.FromSeconds(double.TryParse(Environment.GetEnvironmentVariable("QUIBBON_FUZZ_SECONDS"), CultureInfo.InvariantCulture, out var seconds) ? seconds : 1.5);

    [Test]
    public async Task Who_only_asks_takes_nothing_from_who_answers()
    {
        var care = await OpenForClientsAsync();
        using var mia = await JoinAsync(care, "mia", care.Miller);
        using var keys = new ClientKeys(Accounts, new ClientPeople(Accounts, Clients), new Uri(care.Settings.ClientAccess.Url), _clock);
        var context = new DefaultHttpContext();
        async Task<HttpResponseMessage> AsAnswer(PasskeyQuestion question) => new(HttpStatusCode.OK) { Content = JsonContent.Create(question, options: System.Text.Json.JsonSerializerOptions.Web) };

        var first = await keys.AskAsync("sign in", null, context);
        for (var i = 0; i < 20_000; i++) await keys.AskAsync("sign in", null, context);
        var signed = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(await mia.SignAsync(await AsAnswer(first))))!;
        var (ticket, credential) = ((string)signed["ticket"]!, (string)signed["credential"]!);

        // A wrong try with it takes nothing away.
        Assert.That(await keys.CheckAsync("sign in", ticket, credential.Replace('A', 'B'), context), Is.Null);
        Assert.That(await keys.CheckAsync("approve x", ticket, credential, context), Is.Null, "for another purpose");
        // At the same moment, one of them wins.
        var all = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => keys.CheckAsync("sign in", ticket, credential, context))));
        Assert.That(all.Count(a => a is not null), Is.EqualTo(1));
        Assert.That(await keys.CheckAsync("sign in", ticket, credential, context), Is.Null);

        // Not from here, changed, or too old.
        var second = await keys.AskAsync("sign in", null, context);
        signed = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(await mia.SignAsync(await AsAnswer(second))))!;
        (ticket, credential) = ((string)signed["ticket"]!, (string)signed["credential"]!);
        using var others = new ClientKeys(Accounts, new ClientPeople(Accounts, Clients), new Uri(care.Settings.ClientAccess.Url), _clock);
        Assert.That(await others.CheckAsync("sign in", ticket, credential, context), Is.Null);
        for (var i = 0; i < ticket.Length; i += 7) Assert.That(await keys.CheckAsync("sign in", $"{ticket[..i]}{(ticket[i] == 'A' ? 'B' : 'A')}{ticket[(i + 1)..]}", credential, context), Is.Null);
        foreach (var bad in new[] { "", "A", "====", new string('A', 100_000), ticket[..20], ticket + "AAAA" }) Assert.That(await keys.CheckAsync("sign in", bad, credential, context), Is.Null);
        _clock.Now += TimeSpan.FromSeconds(121);
        Assert.That(await keys.CheckAsync("sign in", ticket, credential, context), Is.Null);
    }

    [Test]
    public async Task A_copy_of_a_cookie_ends_with_the_sign_in_and_the_files_of_the_hub_make_none()
    {
        var care = await OpenForClientsAsync();
        using var mia = new Visitor(care.Port);
        var cookie = (await mia.JoinAsync(InviteOf("mia", care.Miller))).Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        using var thief = new Visitor(care.Port);
        async Task<HttpStatusCode> WithCopyAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/servers");
            request.Headers.Add("Cookie", cookie);
            return (await thief.SendAsync(request)).StatusCode;
        }

        Assert.That(await WithCopyAsync(), Is.EqualTo(HttpStatusCode.OK));
        var kept = await File.ReadAllTextAsync(Path.Combine(_folder.Path, "client-sign-ins.json"));
        await mia.PostAsync("/api/logout");
        Assert.That(await WithCopyAsync(), Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(kept, Does.Contain("\"hash\"").And.Not.Contain(cookie.Split('=')[1][..20]));
    }

    /// <summary>Bytes as they are, over TLS.</summary>
    private static async Task<string> RawAsync(int port, string text)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        await using var tls = new SslStream(client.GetStream(), false, (_, certificate, _, _) => certificate!.Subject == $"CN={CareHost}");
        await tls.AuthenticateAsClientAsync(CareHost);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var (all, buffer) = (new StringBuilder(), new byte[16384]);
        try
        {
            await tls.WriteAsync(Encoding.Latin1.GetBytes(text), limit.Token);
            while (await tls.ReadAsync(buffer, limit.Token) is > 0 and var n) all.Append(Encoding.Latin1.GetString(buffer, 0, n));
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            // It ended the connection.
        }

        return all.ToString();
    }

    [Test]
    public async Task Requests_that_no_browser_sends_reach_nothing()
    {
        var care = await OpenForClientsAsync();
        var host = $"{CareHost}:{care.Port}";
        const string End = "Connection: close\r\n\r\n";
        // Two lengths, or a request within another one.
        foreach (var headers in new[]
        {
            "Content-Length: 4\r\nTransfer-Encoding: chunked\r\n", "Content-Length: 4\r\nContent-Length: 40\r\n", "Transfer-Encoding: xchunked\r\n", "Transfer-Encoding : chunked\r\n", "Transfer-Encoding: chunked, identity\r\n",
            "Content-Length: +4\r\n", "Content-Length: -4\r\n", "Content-Length: 99999999999999999999\r\n",
        })
        {
            var answer = await RawAsync(care.Port, $"POST /api/client/invited HTTP/1.1\r\nHost: {host}\r\nOrigin: https://{host}\r\nContent-Type: application/json\r\n{headers}{End}0\r\n\r\nGET /api/servers HTTP/1.1\r\nHost: {host}\r\n\r\n");
            Assert.That(System.Text.RegularExpressions.Regex.Count(answer, "HTTP/1.1 "), Is.LessThanOrEqualTo(1), headers);
            Assert.That(answer, Does.Not.Contain(" 200 ").And.Not.Contain(" 500 "), headers);
        }

        // No other name, however it is said.
        foreach (var start in new[]
        {
            $"GET /api/servers HTTP/1.1\r\nHost: evil.example\r\n", $"GET /api/servers HTTP/1.1\r\n", $"GET /api/servers HTTP/1.1\r\nHost: {host}\r\nHost: evil.example\r\n", $"GET https://evil.example/ HTTP/1.1\r\nHost: {host}\r\n",
            $"GET / HTTP/1.1\r\nHost: {CareHost}.evil.example:{care.Port}\r\n", $"GET / HTTP/1.1\r\nHost: {CareHost}@evil.example\r\n", "GET / HTTP/1.0\r\n",
        }) Assert.That(await RawAsync(care.Port, start + End), Does.Not.Contain(" 200 "), start);

        // No way around the sign-in, and nothing but the pages.
        foreach (var path in new[]
        {
            "/api/servers", "//api/servers", "/api//servers", "/API/SERVERS", "/api/servers/", "/x/../api/servers", "/%2e%2e/api/servers", "/api%2fservers", "/api/servers%00", "/api/servers;x", "/api/servers?x=%0d%0aSet-Cookie:a", "/./api/servers",
            "/..%5c..%5caccounts.clients.json", "/../../accounts.clients.json", "/client-keys", "/status/0123456789abcdef0123456789abcdef", "/api/accounts", "/api/hub", "/api/login", "/api/where/x", "/api/me",
        })
        {
            var answer = await RawAsync(care.Port, $"GET {path} HTTP/1.1\r\nHost: {host}\r\n{End}");
            Assert.That(answer, Does.Not.Contain("\"servers\"").And.Not.Contain("publicKey").And.Not.Contain("Set-Cookie").And.Not.Contain(" 500 "), path);
            if (answer.Contains(" 200 ", StringComparison.Ordinal)) Assert.That(answer, Does.Contain("text/html"), path);
        }

        // A claim about who calls is worth nothing here.
        var claims = string.Concat(new[] { "X-Forwarded-For", "X-Real-IP", "Forwarded", "X-Forwarded-Host", "X-Original-URL", "X-HTTP-Method-Override" }.Select(h => $"{h}: 127.0.0.1\r\n"));
        Assert.That(await RawAsync(care.Port, $"GET /api/servers HTTP/1.1\r\nHost: {host}\r\n{claims}{End}"), Does.StartWith("HTTP/1.1 401"));
        Assert.That(await RawAsync(care.Port, $"GET / HTTP/1.1\r\nHost: {host}\r\nX: {new string('a', 60_000)}\r\n{End}"), Does.Not.Contain(" 200 "));
        using var big = new Visitor(care.Port);
        Assert.That((await big.PostAsync("/api/client/invited", new { value = new string('a', 70_000) })).StatusCode, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
    }

    private static string Bend(Random random, string text)
    {
        string[] pieces = ["null", "[]", "{}", "\"", "\\", "\\u0000", "\\ud800", "-1", "1e999", "0", "true", new string('[', 200), new string('9', 400), "", ",", ":", "AAAA", "\u00e9", "\r\n", "__proto__", "\"id\":\"x\","];
        var bent = new StringBuilder(text);
        for (var i = random.Next(1, 4); i > 0 && bent.Length > 0; i--)
        {
            var at = random.Next(bent.Length);
            switch (random.Next(5))
            {
                case 0: bent.Remove(at, Math.Min(random.Next(1, 30), bent.Length - at)); break;
                case 1: bent.Insert(at, pieces[random.Next(pieces.Length)]); break;
                case 2: bent[at] = (char)random.Next(32, 126); break;
                case 3: bent.Insert(at, bent.ToString(at, Math.Min(random.Next(1, 60), bent.Length - at))); break;
                default: bent.Length = at; break;
            }
        }

        return bent.ToString();
    }

    [Test]
    public void The_first_bytes_of_a_connection_may_be_anything()
    {
        var seed = Environment.TickCount;
        var random = new Random(seed);
        byte[][] good = [Encoding.ASCII.GetBytes("PROXY TCP4 192.0.2.1 192.0.2.2 1234 443\r\n"), Encoding.ASCII.GetBytes("PROXY TCP6 2001:db8::1 2001:db8::2 1234 443\r\n"),
            [.. "\r\n\r\n\0\r\nQUIT\n"u8, 0x21, 0x11, 0, 12, 192, 0, 2, 1, 192, 0, 2, 2, 4, 210, 1, 187], [.. "\r\n\r\n\0\r\nQUIT\n"u8, 0x21, 0x21, 0, 40, .. new byte[36], 4, 0, 1, 7]];
        var (time, tried, taken) = (Stopwatch.StartNew(), 0L, 0L);
        while (time.Elapsed < FuzzTime)
        {
            var bytes = random.Next(20) == 0 ? new byte[random.Next(600)] : [.. good[random.Next(good.Length)], .. new byte[random.Next(3) == 0 ? random.Next(600) : 0]];
            if (random.Next(20) == 0) random.NextBytes(bytes);
            for (var i = random.Next(4); i > 0 && bytes.Length > 0; i--) bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
            if (random.Next(4) == 0) bytes = bytes[..random.Next(bytes.Length + 1)];
            tried++;
            try
            {
                var caller = ProxyHeader.Read(bytes, out var length);
                Assert.That(caller is null ? length <= 0 : length > 0 && length <= bytes.Length, Is.True);
                if (caller is null) continue;
                taken++;
                Assert.That(caller.Address.IsIPv4MappedToIPv6, Is.False);
                // Every shorter part of it is no header yet.
                Assert.That(ProxyHeader.Read(bytes.AsSpan(0, length - 1), out var less), Is.Null);
                Assert.That(less, Is.Zero);
            }
            catch (Exception e)
            {
                Assert.Fail($"seed {seed}, {Convert.ToHexString(bytes)}: {e}");
            }
        }

        TestContext.Out.WriteLine($"{tried} tried, {taken} were headers");
    }

    [Test]
    public async Task The_answer_of_a_passkey_may_be_anything()
    {
        var care = await OpenForClientsAsync();
        using var mia = await JoinAsync(care, "mia", care.Miller);
        using var keys = new ClientKeys(Accounts, new ClientPeople(Accounts, Clients), new Uri(care.Settings.ClientAccess.Url), _clock);
        var context = new DefaultHttpContext();
        var seed = Environment.TickCount;
        var random = new Random(seed);
        static HttpResponseMessage AsAnswer(PasskeyQuestion question) => new(HttpStatusCode.OK) { Content = JsonContent.Create(question, options: System.Text.Json.JsonSerializerOptions.Web) };
        var (time, tried, wrong) = (Stopwatch.StartNew(), 0, new Dictionary<string, string>());
        while (time.Elapsed < FuzzTime)
        {
            var isNew = random.Next(2) == 0;
            using var key = new Visitor.Passkey();
            var question = isNew ? await keys.AskForNewAsync("add", "x", "x", context) : await keys.AskAsync("sign in", null, context);
            var made = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(isNew ? await mia.MakeAsync(AsAnswer(question), key) : await mia.SignAsync(AsAnswer(question))))!;
            var credential = JsonNode.Parse((string)made["credential"]!)!;
            // Within the bytes of one part, or in the JSON around them.
            var part = random.Next(4) switch { 0 => "clientDataJSON", 1 => isNew ? "attestationObject" : "authenticatorData", 2 => isNew ? "attestationObject" : "signature", _ => "" };
            var bent = "";
            if (part.Length > 0)
            {
                var bytes = System.Buffers.Text.Base64Url.DecodeFromChars((string)credential["response"]![part]!);
                var before = bytes.ToArray();
                if (part == "clientDataJSON") bytes = Encoding.UTF8.GetBytes(Bend(random, Encoding.UTF8.GetString(bytes)));
                else
                {
                    for (var i = random.Next(1, 5); i > 0; i--) bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
                    if (random.Next(3) == 0) bytes = bytes[..random.Next(bytes.Length)];
                    if (random.Next(5) == 0) bytes = [.. bytes, .. new byte[random.Next(5000)]];
                }

                if (bytes.AsSpan().SequenceEqual(before)) continue;
                credential["response"]![part] = System.Buffers.Text.Base64Url.EncodeToString(bytes);
                bent = credential.ToJsonString();
            }
            else bent = Bend(random, credential.ToJsonString());

            tried++;
            try
            {
                var got = isNew ? await keys.NewAsync("add", "x", question.Ticket, bent, context) is not null : await keys.CheckAsync("sign in", question.Ticket, bent, context) is not null;
                // Only a change in what is not signed, such as a space, may pass.
                if (got && !isNew && part is "authenticatorData" or "signature") Assert.Fail($"seed {seed}: it took a signature that was changed: {bent}");
            }
            catch (Exception e) when (e is not AssertionException)
            {
                wrong.TryAdd($"{(isNew ? "new" : "sign in")} {part}: {e.GetType().Name} {e.Message.Split('\n')[0]} at {e.StackTrace?.Split('\n')[0].Trim()}", bent);
            }
        }

        TestContext.Out.WriteLine($"{tried} tried, seed {seed}");
        Assert.That(wrong.Keys, Is.Empty, string.Join("\n\n", wrong.Take(8).Select(w => $"{w.Key}\n{Text.Truncate(w.Value, 600)}")));
    }

    [Test]
    public async Task The_body_of_a_request_may_be_anything()
    {
        var care = await OpenForClientsAsync(behind: true);
        using var mia = new Visitor(care.Port, "192.0.2.1");
        var cookie = (await mia.JoinAsync(InviteOf("mia", care.Miller))).Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        var routes = care.App.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().SelectMany(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? []).Select(m => (Method: m, Route: e.RoutePattern.RawText!)))
            .Where(r => r.Method == "POST" && r.Route != "/api/logout").ToList();
        Assert.That(routes, Has.Count.GreaterThan(10));
        var seed = Environment.TickCount;
        var random = new Random(seed);
        const string Body = """{"value":"x","code":"0123456789abcdef0123456789abcdef","name":"Laptop","ticket":"AAAA","credential":"{}","kind":"approve","remove":"x","key":"sk-x","endpoint":"https://fcm.googleapis.com/x","p256dh":"AA","auth":"AA","on":true,"seen":"x"}""";
        string[] ids = ["bikes", "law", "local", "i1", "p1", "%00", "..%2f", "%ff", "'", new string('a', 3000), "%F0%9F%98%80", "x"];
        var (time, tried, seen) = (Stopwatch.StartNew(), 0, new SortedDictionary<int, int>());
        while (time.Elapsed < FuzzTime)
        {
            // Each caller has a limit, so there are many.
            using var caller = new Visitor(care.Port, $"198.{random.Next(18, 20)}.{random.Next(256)}.{random.Next(256)}");
            for (var i = 0; i < 20; i++)
            {
                var (_, route) = routes[random.Next(routes.Count)];
                var path = System.Text.RegularExpressions.Regex.Replace(route, @"\{\w+\}", _ => ids[random.Next(ids.Length)]);
                var body = Bend(random, Body);
                using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                if (random.Next(3) > 0) request.Headers.Add("Cookie", cookie);
                using var response = await caller.SendAsync(request);
                tried++;
                seen[(int)response.StatusCode] = seen.GetValueOrDefault((int)response.StatusCode) + 1;
                Assert.That((int)response.StatusCode, Is.LessThan(500), $"seed {seed}: {path} {body}");
            }
        }

        TestContext.Out.WriteLine($"{tried} tried, seed {seed}, {string.Join(", ", seen)}");
        Assert.That(tried, Is.GreaterThan(50));
    }
}
