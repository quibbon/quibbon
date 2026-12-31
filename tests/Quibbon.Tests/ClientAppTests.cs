using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Quibbon.Accounts;
using Quibbon.Fleet;
using Quibbon.Phones;

namespace Quibbon.Tests;

/// <summary>The address where the people of clients sign in. It is open to the internet, so everything is tried here that somebody might try.</summary>
public partial class FleetTests
{
    private const string CareHost = "care.example.test";
    private static readonly string[] ForStrangers = ["/api/client/invited", "/api/client/join", "/api/client/ask", "/api/client/sign-in", "/api/client/device", "/api/client/device/join", "/api/client/server"];

    private readonly PushReceiver _pushes = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _logged = new();

    /// <summary>Keeps every line of every log, to search for what must not be there.</summary>
    private sealed class Logged(System.Collections.Concurrent.ConcurrentQueue<string> lines) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => lines.Enqueue($"{formatter(state, exception)} {exception}");
        public void Dispose()
        {
        }
    }


    [OneTimeTearDown]
    public void EndPushes()
    {
        _pushes.Dispose();
        Anthropic.Dispose();
        _keys?.Dispose();
    }

    private sealed record Care(string Dashboard, Hub Hub, Client Miller, Client Jones, ClientApp App, Settings Settings, int Port);

    /// <param name="behind">Behind a web server, which has the port of the address.</param>
    private async Task<Care> OpenForClientsAsync(bool behind = false)
    {
        // The browser of a test throws away what has expired by the real time.
        _clock.Now = DateTimeOffset.UtcNow;
        var (url, hub, miller, jones) = await ServeClientsAsync();
        var (certificate, key) = (Path.Combine(_folder.Path, "care.crt"), Path.Combine(_folder.Path, "care.key"));
        using var pair = RSA.Create(2048);
        var request = new CertificateRequest($"CN={CareHost}", pair, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(CareHost);
        request.CertificateExtensions.Add(names.Build());
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        await File.WriteAllTextAsync(certificate, made.ExportCertificatePem());
        await File.WriteAllTextAsync(key, pair.ExportPkcs8PrivateKeyPem());
        var port = LinkTests.FreePort();
        var settings = new Settings { Hub = { Enabled = true }, ClientAccess = { Url = behind ? $"https://{CareHost}" : $"https://{CareHost}:{port}", BehindPort = behind ? port : 0, Certificate = certificate, Key = key } };
        if (_approvals.Length > 0) settings.ClientAccess.ApprovalPage = _approvals;
        return new Care(url, hub, miller, jones, await OpenAsync(settings), settings, port);
    }

    private async Task<ClientApp> OpenAsync(Settings settings)
    {
        var services = _running.OfType<WebApplication>().Single().Services;
        var alerts = new ClientAlerts(settings, services.GetRequiredService<Hub>(), Clients, Accounts, new WebPush(WebPush.LoadOrCreateKey(Path.Combine(_folder.Path, "client-push-key.pem")), new HttpClient(_pushes, disposeHandler: false), settings.ClientAccess.Url, _clock),
            Path.Combine(_folder.Path, "client-alerts.json"), _clock, NullLogger<ClientAlerts>.Instance) { Waits = [] };
        var app = new ClientApp(settings, Accounts, Clients, _folder.Path, alerts, Keys, services, _clock, services.GetRequiredService<ILogger<ClientApp>>());
        await app.StartAsync(default);
        _running.Insert(0, app);
        return app;
    }

    /// <summary>A browser with passkeys that are made here in software.</summary>
    private sealed class Visitor : IDisposable
    {
        public sealed class Passkey : IDisposable
        {
            public ECDsa Key { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            public byte[] Id { get; init; } = RandomNumberGenerator.GetBytes(16);
            public string User { get; set; } = "";
            public void Dispose() => Key.Dispose();
        }

        private readonly string _origin;
        private readonly HttpClient _http;

        /// <param name="from">Comes through a web server, which says that this is the caller.</param>
        public Visitor(int port, string from = "")
        {
            _origin = from.Length > 0 ? $"https://{CareHost}" : $"https://{CareHost}:{port}";
            _http = new HttpClient(new SocketsHttpHandler
            {
                SslOptions = { RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate!.Subject == $"CN={CareHost}" },
                ConnectCallback = async (_, cancellation) =>
                {
                    var client = new TcpClient();
                    await client.ConnectAsync(IPAddress.Loopback, port, cancellation);
                    if (from.Length > 0) await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(LineOf(from)), cancellation);
                    return client.GetStream();
                },
            }) { BaseAddress = new Uri(_origin) };
            _http.DefaultRequestHeaders.Add("Origin", _origin);
        }

        public Passkey Own { get; } = new();
        public string SignedOrigin { get; set; } = "";
        public string SignedHost { get; set; } = CareHost;
        public bool LooksAtFace { get; set; } = true;

        public Task<HttpResponseMessage> PostAsync(string path, object? body = null) => _http.PostAsJsonAsync(path, body ?? new { });
        public Task<HttpResponseMessage> GetAsync(string path) => _http.GetAsync(path);
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request) => _http.SendAsync(request);
        public async Task<HttpStatusCode> LookAsync() => (await GetAsync("/api/servers")).StatusCode;

        public async Task<HttpResponseMessage> JoinAsync(string code, string name = "Laptop")
        {
            var asked = await PostAsync("/api/client/invited", new { value = code });
            return asked.IsSuccessStatusCode ? await PostAsync("/api/client/join", await MakeAsync(asked, Own, code, name)) : asked;
        }

        public async Task<HttpResponseMessage> SignInAsync(Passkey? key = null) => await PostAsync("/api/client/sign-in", await SignAsync(await PostAsync("/api/client/ask"), key));

        /// <summary>Confirms with a passkey that is there, and adds another one.</summary>
        public async Task<HttpResponseMessage> AddAsync(Passkey key, string name = "Phone")
        {
            var allowed = await PostAsync("/api/me/passkeys/confirm", await SignAsync(await PostAsync("/api/me/passkeys/ask")));
            return allowed.IsSuccessStatusCode ? await PostAsync("/api/me/passkeys/add", await MakeAsync(allowed, key, "", name)) : allowed;
        }

        /// <param name="asRemoval">Signs for removing one instead.</param>
        public async Task<HttpResponseMessage> SetAiKeyAsync(string value, Passkey? key = null, bool asRemoval = false)
        {
            var body = JsonSerializer.SerializeToNode(await SignAsync(await PostAsync("/api/me/ai-key/ask", new { remove = asRemoval }), key))!;
            body["key"] = value;
            return await PostAsync("/api/me/ai-key", body);
        }

        public async Task<HttpResponseMessage> RemoveAiKeyAsync(bool asRemoval = true) => await PostAsync("/api/me/ai-key/remove", await SignAsync(await PostAsync("/api/me/ai-key/ask", new { remove = asRemoval })));

        /// <param name="signedFor">Another browser than the one that is sent.</param>
        public async Task<HttpResponseMessage> AlertAsync(PushAddress address, Passkey? key = null, string? signedFor = null)
        {
            var body = JsonSerializer.SerializeToNode(address, JsonSerializerOptions.Web)!;
            var signed = JsonSerializer.SerializeToNode(await SignAsync(await PostAsync("/api/me/alerts/browser/ask", new { endpoint = signedFor ?? address.Endpoint }), key))!;
            foreach (var part in new[] { "ticket", "credential" }) body[part] = signed[part]?.DeepClone();
            return await PostAsync("/api/me/alerts/browser", body);
        }

        public async Task<HttpResponseMessage> RemoveAsync(string id, Passkey? key = null) => await PostAsync($"/api/me/passkeys/{id}/remove", await SignAsync(await PostAsync("/api/me/passkeys/ask", new { remove = id }), key));

        public async Task<JsonArray> PasskeysAsync() => (await (await GetAsync("/api/me/passkeys")).Content.ReadFromJsonAsync<JsonArray>())!;

        public async Task<object> MakeAsync(HttpResponseMessage asked, Passkey key, string code = "", string name = "")
        {
            var (ticket, options) = await ReadAsync(asked);
            key.User = (string)options["user"]!["id"]!;
            var point = key.Key.ExportParameters(false).Q;
            byte[] cose = [0xa5, 0x01, 0x02, 0x03, 0x26, 0x20, 0x01, 0x21, 0x58, 0x20, .. point.X!, 0x22, 0x58, 0x20, .. point.Y!];
            var data = Data(0x40, [.. new byte[16], 0, (byte)key.Id.Length, .. key.Id, .. cose]);
            // {"fmt": "none", "attStmt": {}, "authData": data}
            byte[] attestation = [0xa3, 0x63, .. "fmt"u8, 0x64, .. "none"u8, 0x67, .. "attStmt"u8, 0xa0, 0x68, .. "authData"u8, 0x58, (byte)data.Length, .. data];
            return new { code, name, ticket, credential = Credential(key, new JsonObject { ["clientDataJSON"] = Encode(Signed("webauthn.create", options)), ["attestationObject"] = Encode(attestation), ["transports"] = new JsonArray("internal") }) };
        }

        /// <param name="otherTicket">Sends the signature with the ticket of another question.</param>
        public async Task<object> SignAsync(HttpResponseMessage asked, Passkey? key = null, string? otherTicket = null)
        {
            key ??= Own;
            if (!asked.IsSuccessStatusCode) return new { };
            var (ticket, options) = await ReadAsync(asked);
            var (data, client) = (Data(0, []), Signed("webauthn.get", options));
            var signature = key.Key.SignData([.. data, .. SHA256.HashData(client)], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return new { ticket = otherTicket ?? ticket, credential = Credential(key, new JsonObject { ["clientDataJSON"] = Encode(client), ["authenticatorData"] = Encode(data), ["signature"] = Encode(signature), ["userHandle"] = key.User }) };
        }

        public static async Task<(string Ticket, JsonNode Options)> ReadAsync(HttpResponseMessage asked)
        {
            var question = (await asked.Content.ReadFromJsonAsync<JsonNode>())!;
            return ((string)question["ticket"]!, JsonNode.Parse((string)question["options"]!)!);
        }

        private byte[] Signed(string type, JsonNode options) => JsonSerializer.SerializeToUtf8Bytes(new { type, challenge = (string)options["challenge"]!, origin = SignedOrigin.Length > 0 ? SignedOrigin : _origin, crossOrigin = false });

        private byte[] Data(byte flags, byte[] more)
        {
            var count = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(count, 0);
            return [.. SHA256.HashData(Encoding.UTF8.GetBytes(SignedHost)), (byte)(flags | 0x01 | (LooksAtFace ? 0x04 : 0)), .. count, .. more];
        }

        private static string Credential(Passkey key, JsonObject response) => new JsonObject { ["id"] = Encode(key.Id), ["rawId"] = Encode(key.Id), ["type"] = "public-key", ["clientExtensionResults"] = new JsonObject(), ["response"] = response }.ToJsonString();

        private static string Encode(byte[] bytes) => Base64Url.EncodeToString(bytes);

        public void Dispose()
        {
            _http.Dispose();
            Own.Dispose();
        }
    }

    private string InviteOf(string name, Client client) => Accounts.Add(name, Role.Viewer, client.Id).Code;

    private async Task<Visitor> JoinAsync(Care care, string name, Client client)
    {
        var visitor = new Visitor(care.Port);
        Assert.That((await visitor.JoinAsync(InviteOf(name, client))).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        return visitor;
    }

    private string AuditText => File.ReadAllText(Path.Combine(_folder.Path, "requests.jsonl"));

    [Test]
    public async Task Somebody_of_a_client_adds_a_passkey_with_the_link_and_sees_the_own_servers()
    {
        var care = await OpenForClientsAsync();
        using var mia = new Visitor(care.Port);
        var code = InviteOf("mia", care.Miller);
        Assert.That(await mia.LookAsync(), Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await mia.JoinAsync("ffffffffffffffffffffffffffffffff")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        var joined = await mia.JoinAsync(code);
        Assert.That(joined.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        var cookie = joined.Headers.GetValues("Set-Cookie").Single();
        Assert.That(cookie, Does.StartWith("__Host-quibbon-clients=").And.Contain("; path=/;").And.Contain("; secure").And.Contain("; httponly").And.Contain("; samesite=strict").And.Not.Contain("domain="));
        Assert.That(string.Join('\n', _announced.Texts), Does.Contain($"mia of the client {Miller} added a first passkey"));
        Assert.That(AuditText, Does.Contain("\"passkey_added\"").And.Contain("\"signed_in\"").And.Contain("127.0.0.1").And.Contain("Laptop"));

        var seen = await (await mia.GetAsync("/api/servers")).Content.ReadAsStringAsync();
        Assert.That(seen, Does.Contain("\"bikes\"").And.Contain("\"hasAccount\":true").And.Contain(Miller));
        foreach (var secret in new[] { "law", "ours", "pays late", Jones, Key("hub").Id, "hub-secret" }) Assert.That(seen, Does.Not.Contain(secret));
        Assert.That(await (await mia.GetAsync("/api/servers/bikes/incidents/i1")).Content.ReadAsStringAsync(), Does.Contain("bikes-shop"));

        // It is in the file for clients only, and signing in works after a restart too.
        var file = await File.ReadAllTextAsync(Path.Combine(_folder.Path, "accounts.clients.json"));
        Assert.That(file, Does.Contain("publicKey").And.Not.Contain(code));
        Assert.That(await File.ReadAllTextAsync(Path.Combine(_folder.Path, "accounts.json")), Does.Not.Contain("publicKey"));
        await mia.PostAsync("/api/logout");
        Assert.That(await mia.LookAsync(), Is.EqualTo(HttpStatusCode.Unauthorized));
        _running.Remove(care.App);
        await care.App.StopAsync(default);
        await care.App.DisposeAsync();
        _accounts!.Dispose();
        _accounts = null;
        await OpenAsync(care.Settings);
        Assert.That((await mia.SignInAsync()).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await mia.LookAsync(), Is.EqualTo(HttpStatusCode.OK));
    }

    /// <summary>The mail holds the only copy of the code, and it works like any other.</summary>
    [Test]
    public async Task An_invitation_goes_by_mail_and_nobody_else_sees_the_code()
    {
        var care = await OpenForClientsAsync();
        await using var mail = new MailReceiver();
        var settings = care.Settings;
        (settings.Email.Host, settings.Email.Port, settings.Email.Encrypted, settings.Email.From, settings.Email.To) = ("127.0.0.1", mail.Port, false, "alerts@example.com", ["team@example.com"]);
        var services = _running.OfType<WebApplication>().Single().Services;
        using var alerts = new ClientAlerts(settings, care.Hub, Clients, Accounts, new WebPush(WebPush.LoadOrCreateKey(Path.Combine(_folder.Path, "client-push-key.pem")), new HttpClient(_pushes, disposeHandler: false), settings.ClientAccess.Url, _clock),
            Path.Combine(_folder.Path, "invite-alerts.json"), _clock, NullLogger<ClientAlerts>.Instance);
        var url = await ServeAsync(care.Hub, services.GetRequiredService<LocalServer>(), services.GetRequiredService<FleetLead>(), alerts: alerts);
        using var owner = await SignInWithTokenAsync(url);

        async Task<JsonNode> AskAsync(string path, object body) => (await (await owner.PostAsJsonAsync(path, body)).Content.ReadFromJsonAsync<JsonNode>())!;
        string CodeOf(string body) => Regex.Match(body, $"^{Regex.Escape(settings.ClientAccess.Url)}/#join/([0-9a-f]{{32,}})$", RegexOptions.Multiline).Groups[1].Value;

        // Without an address or for somebody of the team, nothing is made.
        Assert.That(await PostAsync(owner, "/api/accounts", new { name = "mia", role = "viewer", client = care.Miller.Id, mail = true }), Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await PostAsync(owner, "/api/accounts", new { name = "anna", role = "viewer", mail = true }), Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That((Accounts.FindByName("mia"), Accounts.FindByName("anna"), mail.Mails.Count), Is.EqualTo(((Account?)null, (Account?)null, 0)));

        var made = await AskAsync("/api/accounts", new { name = "mia", role = "viewer", client = care.Miller.Id, email = "mia@example.com", mail = true });
        var first = mail.Mails.Single();
        var code = CodeOf(first.Body.ReplaceLineEndings("\n"));
        Assert.That((first.To, first.Subject, (string)made["sentTo"]!, code.Length), Is.EqualTo(("mia@example.com", "Your access to your servers", "mia@example.com", Accounts.Add("other", Role.Viewer).Code.Length)));
        Assert.That(made.ToJsonString(), Does.Not.Contain(code));
        Assert.That(first.Body, Does.Contain("Hello mia,").And.Contain("works once").And.Not.Contain("Miller").And.Not.Contain(Environment.MachineName));
        using var mia = new Visitor(care.Port);
        Assert.That((await mia.JoinAsync(code)).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        using var late = new Visitor(care.Port);
        Assert.That((await late.JoinAsync(code)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "it works once");

        // A lost passkey: the old one ends, and the link comes the same way.
        var id = Accounts.FindByName("mia")!.Id;
        mail.Mails.Clear();
        made = await AskAsync($"/api/accounts/{id}/code", new { mail = true });
        var second = CodeOf(mail.Mails.Single().Body.ReplaceLineEndings("\n"));
        Assert.That((mail.Mails.Single().Subject, await mia.LookAsync(), second == code), Is.EqualTo(("A new link to sign in", HttpStatusCode.Unauthorized, false)));
        Assert.That((await mia.JoinAsync(second)).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

        // When it cannot be sent, the administrator gets the link, as without mail.
        settings.Email.Port = LinkTests.FreePort();
        made = await AskAsync($"/api/accounts/{id}/code", new { mail = true });
        Assert.That(((string)made["problem"]!).Length, Is.GreaterThan(0));
        Assert.That(Accounts.Invited((string)made["code"]!)?.Name, Is.EqualTo("mia"));

        Assert.That(AuditText, Does.Contain("invitation_mailed").And.Contain("mia@example.com").And.Not.Contain(code).And.Not.Contain(second));
        foreach (var hidden in new[] { code, second, (string)made["code"]! })
        {
            Assert.That(string.Join('\n', _announced.Texts.Concat(_logged)), Does.Not.Contain(hidden));
            foreach (var file in Directory.EnumerateFiles(_folder.Path, "*", SearchOption.AllDirectories)) Assert.That(await File.ReadAllTextAsync(file), Does.Not.Contain(hidden), file);
        }
    }

    /// <summary>A sign-in alone is not enough, and neither is a signature for something else.</summary>
    [Test]
    public async Task Somebody_of_a_client_sets_its_AI_key_with_a_passkey_and_it_never_comes_out_again()
    {
        var care = await OpenForClientsAsync();
        using var mia = await JoinAsync(care, "mia", care.Miller);
        using var jo = await JoinAsync(care, "jo", care.Jones);
        using var owner = await SignInWithTokenAsync(care.Dashboard);
        using var other = new Visitor.Passkey();
        var (secret, second, wrong) = (AnthropicReceiver.Key('m'), AnthropicReceiver.Key('n'), AnthropicReceiver.Key('w'));
        var answers = new StringBuilder();
        async Task<HttpStatusCode> StatusOf(Task<HttpResponseMessage> asked)
        {
            using var response = await asked;
            answers.AppendLine(response.Headers.ToString()).AppendLine(await response.Content.ReadAsStringAsync());
            return response.StatusCode;
        }

        Assert.That(await StatusOf(mia.PostAsync("/api/me/ai-key", new { key = secret })), Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await StatusOf(mia.SetAiKeyAsync(secret, other)), Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await StatusOf(mia.SetAiKeyAsync(secret, asRemoval: true)), Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await StatusOf(mia.SetAiKeyAsync(secret, jo.Own)), Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((Keys.Of(care.Miller.Id), Anthropic.Asked.Any(a => a.Key == secret)), Is.EqualTo(((AiKeyInfo?)null, false)));

        Assert.That(await StatusOf(mia.SetAiKeyAsync(secret)), Is.EqualTo(HttpStatusCode.OK));
        Assert.That((Keys.Of(care.Miller.Id)!.LastFour, Keys.Of(care.Jones.Id)), Is.EqualTo(("mmmm", (AiKeyInfo?)null)));
        Assert.That((string)(await (await mia.GetAsync("/api/servers")).Content.ReadFromJsonAsync<JsonNode>())!["me"]!["aiKey"]!["lastFour"]!, Is.EqualTo("mmmm"));
        Assert.That((await (await jo.GetAsync("/api/servers")).Content.ReadFromJsonAsync<JsonNode>())!["me"]!["aiKey"], Is.Null);

        // Anthropic refuses it, and says it back.
        (Anthropic.Status, Anthropic.Answer) = (HttpStatusCode.BadRequest, wrong);
        try
        {
            Assert.That(await StatusOf(mia.SetAiKeyAsync(wrong)), Is.EqualTo(HttpStatusCode.BadRequest));
        }
        finally
        {
            (Anthropic.Status, Anthropic.Answer) = (HttpStatusCode.OK, AnthropicReceiver.Good);
        }

        Assert.That(await StatusOf(mia.RemoveAiKeyAsync(asRemoval: false)), Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await StatusOf(mia.RemoveAiKeyAsync()), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(Keys.Of(care.Miller.Id), Is.Null);
        Assert.That(await StatusOf(jo.RemoveAiKeyAsync()), Is.EqualTo(HttpStatusCode.NotFound));

        // An administrator can do the same on the dashboard, and an operator cannot.
        Assert.That(await StatusOf(owner.PostAsJsonAsync($"/api/clients/{care.Miller.Id}/ai-key", new { key = secret })), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await StatusOf(owner.PostAsJsonAsync($"/api/clients/{care.Jones.Id}/ai-key", new { key = second })), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await StatusOf(owner.PostAsJsonAsync("/api/clients/0123/ai-key", new { key = second })), Is.EqualTo(HttpStatusCode.NotFound));
        await StatusOf(owner.PostAsJsonAsync($"/api/clients/{care.Miller.Id}/limits", new { }));

        // Now everything that anybody can read is searched for the keys.
        foreach (var path in new[] { "/api/servers", "/api/accounts", "/api/me", "/api/servers/bikes/state", "/api/servers/local/state", "/api/week", $"/api/clients/{care.Miller.Id}/log" }) await StatusOf(owner.GetAsync(path));
        foreach (var path in new[] { "/api/servers", "/api/servers/bikes/state", "/api/me/passkeys", "/api/me/alerts", "/api/me/log" }) await StatusOf(mia.GetAsync(path));
        var kept = Path.Combine(_folder.Path, "client-ai-keys.json");
        Assert.That(await File.ReadAllTextAsync(kept), Does.Contain(secret).And.Contain(second), "they are kept there");
        foreach (var hidden in new[] { secret, second, wrong })
        {
            Assert.That(answers.ToString(), Does.Not.Contain(hidden));
            Assert.That(string.Join('\n', _announced.Texts.Concat(_logged)), Does.Not.Contain(hidden));
            foreach (var file in Directory.EnumerateFiles(_folder.Path, "*", SearchOption.AllDirectories).Where(f => f != kept)) Assert.That(await File.ReadAllTextAsync(file), Does.Not.Contain(hidden), file);
        }

        Assert.That(AuditText, Does.Contain("client_ai_key\"").And.Contain("client_ai_key_removed").And.Contain("mmmm"));
        Assert.That((Keys.Remove(care.Miller.Id), Keys.Remove(care.Jones.Id)), Is.EqualTo((true, true)));
    }

    /// <summary>All routes, tried one by one, so that a new one cannot be forgotten.</summary>
    [Test]
    public async Task Every_route_for_clients_is_closed_to_strangers_and_shows_nothing_of_others()
    {
        var care = await OpenForClientsAsync();
        using var mia = await JoinAsync(care, "mia", care.Miller);
        using var stranger = new Visitor(care.Port);
        var routes = care.App.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["GET"]).Select(m => $"{m} /{e.RoutePattern.RawText!.Trim('/')}")).Where(r => r.Contains("/api/", StringComparison.Ordinal)).ToList();
        string[] ofServers = ["GET /api/servers/{server}/state", "GET /api/servers/{server}/trends", "GET /api/servers/{server}/timeline", "GET /api/servers/{server}/incidents", "GET /api/servers/{server}/incidents/{id}", "POST /api/servers/{server}/incidents", "POST /api/servers/{server}/incidents/{id}/messages",
            .. new[] { "confirm", "approve", "decline" }.Select(d => $"POST /api/servers/{{server}}/incidents/{{id}}/proposals/{{proposal}}/{d}")];
        // For servers that belong to the client alone. What each role may do there has its own test.
        List<string> orders = [];
        Dashboard.MapOrders((pattern, _) => orders.Add($"POST /api/servers/{{server}}/signed{pattern}"));
        Assert.That(orders, Is.Unique.And.None.Contains("terminal").And.None.Contains("update"));
        ofServers = [.. ofServers, .. orders];
        string[] own = ["POST /api/logout", "GET /api/servers", "GET /api/me/log", "GET /api/me/passkeys", "POST /api/me/passkeys/ask", "POST /api/me/passkeys/confirm", "POST /api/me/passkeys/add", "POST /api/me/passkeys/{id}/remove",
            "GET /api/me/passkeys/keys", "GET /api/team", "POST /api/team", "POST /api/team/ask", "POST /api/team/list", "POST /api/team/servers", "GET /api/team/servers/{code}",
            "POST /api/me/passkeys/device", "GET /api/me/passkeys/device/{code}", "POST /api/me/passkeys/device/{code}/end",
            "GET /api/me/alerts", "POST /api/me/alerts/mail", "POST /api/me/alerts/browser", "POST /api/me/alerts/browser/is", "POST /api/me/alerts/browser/ask", "POST /api/me/alerts/browser/off", "POST /api/me/alerts/test",
            // The only one that changes something for the whole client.
            "POST /api/me/ai-key/ask", "POST /api/me/ai-key", "POST /api/me/ai-key/remove"];
        Assert.That(routes, Is.EquivalentTo(ofServers.Concat(own).Concat(ForStrangers.Select(r => $"POST {r}"))), "Nothing else exists here. Whoever adds a route thinks about strangers first.");

        async Task<(HttpStatusCode Status, string Text)> TryAsync(Visitor who, string route, string server)
        {
            var (method, path) = (route.Split(' ')[0], route.Split(' ')[1].Replace("{server}", server, StringComparison.Ordinal).Replace("{id}", "i1", StringComparison.Ordinal).Replace("{proposal}", "p1", StringComparison.Ordinal).Replace("{name}", "x", StringComparison.Ordinal).Replace("{key}", "x", StringComparison.Ordinal).Replace("{address}", "192.0.2.1", StringComparison.Ordinal));
            using var response = method == "GET" ? await who.GetAsync(path) : await who.PostAsync(path, new { text = "law-files" });
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        foreach (var route in ofServers.Concat(own)) Assert.That(await TryAsync(stranger, route, "bikes"), Is.EqualTo((HttpStatusCode.Unauthorized, "")), route);
        foreach (var route in ofServers)
        {
            var none = await TryAsync(mia, route, "nowhere");
            Assert.That(none.Status, Is.EqualTo(route.StartsWith("GET", StringComparison.Ordinal) ? HttpStatusCode.NotFound : HttpStatusCode.Forbidden), route);
            foreach (var server in new[] { "law", "ours", "local", "fleet", "LAW", "%6Caw" }) Assert.That(await TryAsync(mia, route, server), Is.EqualTo(none), $"{route} on {server}");
        }

        Assert.That((await TryAsync(mia, "POST /api/servers/{server}/incidents", "bikes")).Status, Is.EqualTo(HttpStatusCode.Forbidden), "asking the AI, also about the own server");
        // After the last day, its own server is like one that does not exist, on every route.
        Clients.SetLimits(care.Miller.Id, null, null, Clients.Today.AddDays(-1));
        foreach (var route in ofServers) Assert.That(await TryAsync(mia, route, "bikes"), Is.EqualTo(await TryAsync(mia, route, "nowhere")), route);
        foreach (var route in own.Where(r => r != "POST /api/logout"))
        {
            var (status, text) = await TryAsync(mia, route, "");
            Assert.That(text, Does.Not.Contain("\"bikes").And.Not.Contain("\"machine"), $"{route}: {status}");
        }

        var ended = (await (await mia.GetAsync("/api/servers")).Content.ReadFromJsonAsync<JsonNode>())!;
        Assert.That((ended["servers"]!.AsArray().Count, (bool)ended["me"]!["access"]!["hasEnded"]!), Is.EqualTo((0, true)));
        Assert.That((await mia.SetAiKeyAsync(AnthropicReceiver.Key('z'))).StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        // The team sees it as before, and a new day brings it back at once, with the same sign-in.
        using (var owner = await SignInWithTokenAsync(care.Dashboard)) Assert.That((await ReadAsync(owner, "/api/servers")).ToJsonString(), Does.Contain("\"bikes\""));
        Clients.SetLimits(care.Miller.Id, null, null, Clients.Today);
        Assert.That((await TryAsync(mia, ofServers[0], "bikes")).Status, Is.EqualTo(HttpStatusCode.OK));

        Assert.That((care.Hub.SetClient("bikes", null), care.Hub.SetClient("bikes", care.Jones)), Is.EqualTo((true, true)));
        Assert.That((await TryAsync(mia, ofServers[0], "bikes")).Status, Is.EqualTo(HttpStatusCode.NotFound), "at once, when it belongs to somebody else");
    }

    [Test]
    public async Task Only_a_passkey_of_somebody_of_a_client_opens_this_address()
    {
        var care = await OpenForClientsAsync();
        using var visitor = new Visitor(care.Port);
        // Somebody with a password on the dashboard, and with its token.
        await Accounts.JoinAsync(InviteOf("mia", care.Miller), Password, default);
        foreach (var (path, body) in new (string, object)[] { ("/api/login", new { token = DashboardToken }), ("/api/login", new { name = "mia", password = Password }), ("/api/join", new { code = "x", password = Password }), ("/api/invited", new { code = "x" }), ("/api/phone/ask", new { }), ("/api/phone/sign-in", new { }), ("/api/accounts", new { }), ("/api/me/password", new { }), ("/api/push", new { }) })
            Assert.That((await visitor.PostAsync(path, body)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), path);
        foreach (var path in new[] { "/status/x", "/terminal", "/terminal.html", "/api/me", "/api/accounts", "/api/week" }) Assert.That((await visitor.GetAsync(path)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), path);

        // The code of somebody of the team is no code here, and stays good on the dashboard.
        var ofTeam = Accounts.Add("anna", Role.Administrator).Code;
        Assert.That((await visitor.JoinAsync(ofTeam)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(Accounts.Join(ofTeam, new KeptPasskey([1], [2], _clock.Now, 0, [], true, false, false), "x"), Is.Null);
        Assert.That(Accounts.Invited(ofTeam)?.Name, Is.EqualTo("anna"));
        Assert.That(Accounts.AddPasskey(Accounts.FindByName("anna")!.Id, Accounts.FindByName("anna")!.Stamp, new KeptPasskey([1], [2], _clock.Now, 0, [], true, false, false), "x"), Is.Null);

        // A sign-in of the dashboard, under any name.
        using var dashboard = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(care.Dashboard) };
        var cookie = (await dashboard.PostAsJsonAsync("/api/login", new { token = DashboardToken })).Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        foreach (var sent in new[] { cookie, $"__Host-quibbon-clients={cookie.Split('=', 2)[1]}" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/servers") { Headers = { { "Cookie", sent } } };
            Assert.That((await visitor.SendAsync(request)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        }

        // And one from here is nothing on the dashboard.
        using var max = new Visitor(care.Port);
        var own = (await max.JoinAsync(InviteOf("max", care.Miller))).Headers.GetValues("Set-Cookie").Single().Split(';')[0].Split('=', 2)[1];
        using var there = new HttpRequestMessage(HttpMethod.Get, "/api/servers") { Headers = { { "Cookie", $"{cookie.Split('=')[0]}={own}" } } };
        Assert.That((await dashboard.SendAsync(there)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    /// <summary>Also when somebody writes one into the file of the team.</summary>
    [Test]
    public void Nobody_of_the_team_has_a_passkey_for_clients()
    {
        var path = Path.Combine(_folder.Path, "written.json");
        const string Entry = """[{"id":"a","name":"anna","role":"administrator","stamp":"s","addedAt":"2026-01-01T00:00:00Z","client":"","passkeys":[{"id":"p","name":"x","addedAt":"2026-01-01T00:00:00Z","key":{"id":"AQ==","publicKey":"Ag==","at":"2026-01-01T00:00:00Z","count":0,"transports":[],"isVerified":true,"canBeCopied":false,"isCopied":false}}]}]""";
        File.WriteAllText(path, Entry);
        File.WriteAllText(AccountBook.ClientsFileOf(path), Entry.Replace("\"client\":\"\"", "\"client\":\"c\"", StringComparison.Ordinal).Replace("anna", "mia", StringComparison.Ordinal).Replace("AQ==", "Aw==", StringComparison.Ordinal));
        using var book = new AccountBook(path, _clock);
        Assert.That((book.FindByName("anna")!.Passkeys.Count, book.FindByName("mia")!.Passkeys.Count, book.FindByPasskey([1]), book.FindByPasskey([3])?.Role), Is.EqualTo((0, 1, (Account?)null, (Role?)Role.Viewer)));
    }

    [Test]
    public async Task A_link_makes_one_passkey_and_a_failed_try_does_not_use_it_up()
    {
        var care = await OpenForClientsAsync();
        var code = InviteOf("mia", care.Miller);
        using var mia = new Visitor(care.Port);
        foreach (var spoil in new Action[] { () => mia.LooksAtFace = false, () => mia.SignedOrigin = "https://care.example.evil", () => mia.SignedHost = "care.example.evil" })
        {
            spoil();
            Assert.That((await mia.JoinAsync(code)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            (mia.LooksAtFace, mia.SignedOrigin, mia.SignedHost) = (true, "", CareHost);
        }

        // Both have a question that is good, and answer at the same time.
        using var other = new Visitor(care.Port);
        var answers = new List<(Visitor Who, object Answer)>();
        foreach (var who in new[] { mia, other }) answers.Add((who, await who.MakeAsync(await who.PostAsync("/api/client/invited", new { value = code }), who.Own, code)));
        var results = await Task.WhenAll(answers.Select(a => a.Who.PostAsync("/api/client/join", a.Answer)));
        Assert.That(results.Select(r => r.StatusCode), Is.EquivalentTo(new[] { HttpStatusCode.NoContent, HttpStatusCode.NotFound }));
        Assert.That(Accounts.FindByName("mia")!.Passkeys, Has.Count.EqualTo(1));
        Assert.That((await other.JoinAsync(code)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "used up");

        var late = InviteOf("max", care.Miller);
        _clock.Now += TimeSpan.FromDays(3) + TimeSpan.FromMinutes(1);
        using var max = new Visitor(care.Port);
        Assert.That((await max.JoinAsync(late)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "three days are over");
    }

    [Test]
    public async Task A_new_link_ends_all_passkeys_and_sign_ins()
    {
        var care = await OpenForClientsAsync();
        using var mia = await JoinAsync(care, "mia", care.Miller);
        var id = Accounts.FindByName("mia")!.Id;
        var before = await mia.SignAsync(await mia.PostAsync("/api/client/ask"));
        var code = Accounts.Invite(id)!.Value.Code;
        Assert.That(Accounts.Find(id)!.Passkeys, Is.Empty);
        Assert.That(await mia.LookAsync(), Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await mia.PostAsync("/api/client/sign-in", before)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "also with a question from before");

        // A question for the old link is worth nothing with the new one.
        using var again = new Visitor(care.Port);
        var old = await again.MakeAsync(await again.PostAsync("/api/client/invited", new { value = code }), again.Own);
        var next = Accounts.Invite(id)!.Value.Code;
        var (ticket, credential) = (old.GetType().GetProperty("ticket")!.GetValue(old), old.GetType().GetProperty("credential")!.GetValue(old));
        Assert.That((await again.PostAsync("/api/client/join", new { code = next, ticket, credential })).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await again.JoinAsync(next)).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await mia.LookAsync(), Is.EqualTo(HttpStatusCode.Unauthorized), "the old browser stays out");
    }

    [Test]
    public async Task Who_was_removed_is_out_at_once_also_with_the_client()
    {
        var care = await OpenForClientsAsync();
        using var mia = await JoinAsync(care, "mia", care.Miller);
        using var jo = await JoinAsync(care, "jo", care.Jones);
        Accounts.Remove(Accounts.FindByName("mia")!.Id);
        Assert.That((await mia.LookAsync(), await jo.LookAsync()), Is.EqualTo((HttpStatusCode.Unauthorized, HttpStatusCode.OK)));

        Clients.Remove(care.Jones.Id);
        Assert.That(await jo.LookAsync(), Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await jo.SignInAsync()).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await jo.JoinAsync(Accounts.Invite(Accounts.FindByName("jo")!.Id)!.Value.Code)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task A_sign_in_ends_after_a_day_also_when_it_is_used()
    {
        var care = await OpenForClientsAsync();
        using var mia = await JoinAsync(care, "mia", care.Miller);
        for (var i = 0; i < 2; i++)
        {
            _clock.Now += TimeSpan.FromHours(11.9);
            Assert.That(await mia.LookAsync(), Is.EqualTo(HttpStatusCode.OK));
        }

        _clock.Now += TimeSpan.FromHours(0.3);
        Assert.That(await mia.LookAsync(), Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await mia.SignInAsync()).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
    }

    /// <summary>Whatever is wrong, the answer is the same, so it tells nobody which accounts there are.</summary>
    [Test]
    public async Task Every_wrong_sign_in_gets_the_same_answer()
    {
        var care = await OpenForClientsAsync();
        using var mia = await JoinAsync(care, "mia", care.Miller);
        using var jo = await JoinAsync(care, "jo", care.Jones);
        using var gone = await JoinAsync(care, "gone", care.Jones);
        Accounts.Remove(Accounts.FindByName("gone")!.Id);
        using var stranger = new Visitor(care.Port);
        var (_, options) = await Visitor.ReadAsync(await stranger.PostAsync("/api/client/ask"));
        Assert.That(options["allowCredentials"]?.AsArray().Count ?? 0, Is.Zero, "the question names nobody");

        using var forged = new Visitor.Passkey { Id = mia.Own.Id, User = mia.Own.User };
        stranger.Own.User = mia.Own.User;
        async Task<object> SignedAsync(Visitor by, Action<Visitor>? spoil = null, Visitor.Passkey? key = null)
        {
            spoil?.Invoke(by);
            var answer = await by.SignAsync(await stranger.PostAsync("/api/client/ask"), key);
            (by.LooksAtFace, by.SignedOrigin, by.SignedHost) = (true, "", CareHost);
            return answer;
        }

        var used = await SignedAsync(mia);
        Assert.That((await stranger.PostAsync("/api/client/sign-in", used)).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        await stranger.PostAsync("/api/logout");
        var swapped = await mia.SignAsync(await stranger.PostAsync("/api/client/ask"), otherTicket: (await Visitor.ReadAsync(await stranger.PostAsync("/api/client/ask"))).Ticket);
        var forSomethingElse = await mia.SignAsync(await mia.PostAsync("/api/me/passkeys/ask"));
        var ofMia = mia.Own.User;
        mia.Own.User = jo.Own.User;
        var asJo = await SignedAsync(mia);
        mia.Own.User = ofMia;
        foreach (var (what, answer) in new (string, object)[]
        {
            ("a passkey that nobody knows", await SignedAsync(stranger)), ("of a removed account", await SignedAsync(gone)), ("a wrong signature", await SignedAsync(stranger, key: forged)), ("used before", used), ("with the ticket of another question", swapped),
            ("signed to change something", forSomethingElse), ("with the passkey of somebody else", asJo), ("without a look at the face", await SignedAsync(mia, m => m.LooksAtFace = false)),
            ("on another website", await SignedAsync(mia, m => m.SignedOrigin = "https://care.example.evil")), ("for another name", await SignedAsync(mia, m => m.SignedHost = "care.example.evil")),
        })
        {
            using var response = await stranger.PostAsync("/api/client/sign-in", answer);
            Assert.That((response.StatusCode, await response.Content.ReadAsStringAsync(), response.Headers.Contains("Set-Cookie")), Is.EqualTo((HttpStatusCode.Unauthorized, "", false)), what);
        }

    }

    [Test]
    public async Task A_question_is_good_for_two_minutes_and_nonsense_is_refused()
    {
        var care = await OpenForClientsAsync();
        using var mia = await JoinAsync(care, "mia", care.Miller);
        await mia.PostAsync("/api/logout");
        var (inTime, tooLate) = (await mia.SignAsync(await mia.PostAsync("/api/client/ask")), await mia.SignAsync(await mia.PostAsync("/api/client/ask")));
        _clock.Now += TimeSpan.FromMinutes(1.9);
        Assert.That((await mia.PostAsync("/api/client/sign-in", inTime)).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        await mia.PostAsync("/api/logout");
        _clock.Now += TimeSpan.FromMinutes(0.2);
        var ticket = (await Visitor.ReadAsync(await mia.PostAsync("/api/client/ask"))).Ticket;
        foreach (var answer in new[] { tooLate, new { }, new { ticket = "x", credential = "{" }, new { ticket, credential = "{" } }) Assert.That((await mia.PostAsync("/api/client/sign-in", answer)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), answer.ToString());
        Assert.That(await mia.LookAsync(), Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task Each_change_of_the_passkeys_is_signed_with_one_of_them()
    {
        var care = await OpenForClientsAsync();
        using var mia = await JoinAsync(care, "mia", care.Miller);
        using var jo = await JoinAsync(care, "jo", care.Jones);
        var first = (string)(await mia.PasskeysAsync()).Single()!["id"]!;
        Assert.That((await mia.RemoveAsync(first)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "the last one");

        // A sign-in alone is not enough.
        using var phone = new Visitor.Passkey();
        _announced.Texts.Clear();
        Assert.That((await mia.PostAsync("/api/me/passkeys/confirm")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await mia.PostAsync("/api/me/passkeys/add", new { name = "x" })).StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That((await mia.PostAsync("/api/me/passkeys/confirm", await mia.SignAsync(await mia.PostAsync("/api/client/ask")))).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "signed for signing in");
        Assert.That((await mia.PostAsync("/api/me/passkeys/confirm", await mia.SignAsync(await mia.PostAsync("/api/me/passkeys/ask"), jo.Own))).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "signed by somebody else");
        Assert.That((await jo.PostAsync("/api/me/passkeys/confirm", await mia.SignAsync(await mia.PostAsync("/api/me/passkeys/ask")))).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "sent by somebody else");
        var allowed = await mia.PostAsync("/api/me/passkeys/confirm", await mia.SignAsync(await mia.PostAsync("/api/me/passkeys/ask")));
        Assert.That((await jo.PostAsync("/api/me/passkeys/add", await jo.MakeAsync(allowed, phone))).StatusCode, Is.EqualTo(HttpStatusCode.Conflict), "allowed for somebody else");
        Assert.That((await mia.AddAsync(jo.Own)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest).Or.EqualTo(HttpStatusCode.Conflict), "a passkey that somebody else has");
        Assert.That((_announced.Texts.Count, Accounts.All.Sum(a => a.Passkeys.Count)), Is.EqualTo((0, 2)));

        Assert.That((await mia.AddAsync(phone, " My\nphone ")).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(_announced.Texts.Single(), Does.Contain($"mia of the client {Miller} added another passkey"));
        var both = await mia.PasskeysAsync();
        Assert.That(both.Select(p => ((string)p!["name"]!, (bool)p["isThis"]!)), Is.EqualTo(new[] { ("Laptop", true), ("My phone", false) }));
        Assert.That(both.ToJsonString(), Does.Not.Contain("publicKey"));

        // The other browser signs in with the new one, which the first one then removes.
        using var second = new Visitor(care.Port);
        Assert.That((await second.SignInAsync(phone)).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        var added = (string)both[1]!["id"]!;
        Assert.That((await mia.PostAsync($"/api/me/passkeys/{added}/remove")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "without a signature");
        Assert.That((await mia.PostAsync($"/api/me/passkeys/{added}/remove", await mia.SignAsync(await mia.PostAsync("/api/me/passkeys/ask", new { remove = first })))).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "signed for another one");
        Assert.That((await jo.PostAsync("/api/me/passkeys/ask", new { remove = added })).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "of somebody else");
        Assert.That(await second.LookAsync(), Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await mia.RemoveAsync(added)).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((await second.LookAsync(), await mia.LookAsync()), Is.EqualTo((HttpStatusCode.Unauthorized, HttpStatusCode.OK)));
        Assert.That((await second.SignInAsync(phone)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(AuditText, Does.Contain("\"passkey_removed\"").And.Contain("My phone"));
    }

    [Test]
    public void There_are_ten_passkeys_at_most()
    {
        KeptPasskey Made(byte id) => new([id], [2], _clock.Now, 0, [], true, false, false);
        var (mia, passkey) = Accounts.Join(Accounts.Add("mia", Role.Viewer, "c1").Code, Made(0), "")!.Value;
        Assert.That(passkey.Name, Is.EqualTo("Passkey"));
        Assert.Throws<RejectedException>(() => Accounts.AddPasskey(mia.Id, mia.Stamp, Made(0), "the same"));
        Assert.That(Accounts.AddPasskey(mia.Id, "old", Made(1), "x"), Is.Null);
        for (byte i = 1; i < AccountBook.MostPasskeys; i++) Assert.That(Accounts.AddPasskey(mia.Id, mia.Stamp, Made(i), "x"), Is.Not.Null);
        Assert.Throws<RejectedException>(() => Accounts.AddPasskey(mia.Id, mia.Stamp, Made(99), "one more"));
    }

    [Test]
    public async Task The_address_for_clients_answers_only_to_its_name_and_its_own_page()
    {
        var care = await OpenForClientsAsync();
        using var visitor = new Visitor(care.Port);
        foreach (var name in new[] { "sre.example.test", "127.0.0.1", "" })
        {
            using var scanner = new TcpClient();
            await scanner.ConnectAsync(IPAddress.Loopback, care.Port);
            var isSeen = false;
            await using var closed = new SslStream(scanner.GetStream(), false, (_, _, _, _) => isSeen = true);
            Assert.That(async () => await closed.AuthenticateAsClientAsync(name), Throws.InstanceOf<IOException>().Or.InstanceOf<AuthenticationException>(), name);
            Assert.That(isSeen, Is.False, "not even the certificate");
        }

        // The right name for the certificate, and then another one. HttpClient would use the same for both.
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, care.Port);
            await using var tls = new SslStream(client.GetStream(), false, (_, certificate, _, _) => certificate!.Subject == $"CN={CareHost}");
            await tls.AuthenticateAsClientAsync(CareHost);
            await tls.WriteAsync("GET / HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n"u8.ToArray());
            Assert.That(await new StreamReader(tls).ReadLineAsync(), Does.Contain("421"));
        }

        foreach (var origin in new[] { "https://evil.example", $"https://{CareHost}", $"http://{CareHost}:{care.Port}", "null" })
        {
            using var foreign = new HttpRequestMessage(HttpMethod.Post, "/api/client/ask") { Headers = { { "Origin", origin } }, Content = JsonContent.Create(new { }) };
            Assert.That((await visitor.SendAsync(foreign)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), origin);
        }

        var page = await visitor.GetAsync("/");
        Assert.That(await page.Content.ReadAsStringAsync(), Does.Contain("<body class=\"client\">").And.Contain("/app.js"));
        Assert.That(page.Headers.GetValues("Content-Security-Policy").Single(), Does.Contain("default-src 'none'").And.Contain("frame-ancestors 'none'"));
        Assert.That(page.Headers.GetValues("Strict-Transport-Security").Single(), Is.EqualTo("max-age=31536000"));
    }

    [Test]
    public async Task Strangers_have_few_attempts_at_the_address_for_clients()
    {
        var care = await OpenForClientsAsync();
        using var mia = await JoinAsync(care, "mia", care.Miller);
        var answers = new List<HttpStatusCode>();
        for (var i = 0; i < 40; i++) answers.Add((await mia.PostAsync(ForStrangers[i % ForStrangers.Length])).StatusCode);
        Assert.That(answers.Count(a => a == HttpStatusCode.TooManyRequests), Is.GreaterThanOrEqualTo(9), "all of them together");
        Assert.That(await mia.LookAsync(), Is.EqualTo(HttpStatusCode.OK), "who is signed in goes on");
    }

    [Test]
    public async Task An_administrator_sees_where_clients_sign_in_and_who_has_a_passkey()
    {
        var care = await OpenForClientsAsync();
        using var mia = await JoinAsync(care, "mia", care.Miller);
        using var owner = await SignInWithTokenAsync(care.Dashboard);
        var people = await ReadAsync(owner, "/api/accounts");
        Assert.That(((string)people["entrance"]!, (int)people["accounts"]!.AsArray().Single()!["passkeys"]!), Is.EqualTo(("", 1)), "this dashboard knows no such address");
        Assert.That(people.ToJsonString(), Does.Not.Contain("publicKey"));
        _announced.Texts.Clear();
        Assert.That(await PostAsync(owner, $"/api/accounts/{Accounts.FindByName("mia")!.Id}/code"), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(_announced.Texts.Single(), Does.Contain("mia, whose old password and passkeys no longer work"));
        Assert.That(await mia.LookAsync(), Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [TestCase("", null), TestCase("https://care.example.test", 443), TestCase("https://care.example.test:1023", 1023), TestCase("https://care.example.test:1024", null), TestCase("https://care.example.test:5444", null)]
    public void Systemd_opens_only_a_port_for_clients_that_the_service_may_not_open(string url, int? port) =>
        // The one for phones stays as it is.
        Assert.That(EntrancePort.ForSystemd(new Settings { ClientAccess = { Url = url }, Phone = { Url = "https://sre.example.test:444" } }), Is.EqualTo(port));

    [Test]
    public void Another_program_at_the_port_for_clients_is_named()
    {
        const string Quibbon = "LISTEN 0 512 *:443 *:* users:((\"quibbon\",pid=9,fd=3),(\"systemd\",pid=1,fd=49))\nLISTEN 0 5 127.0.0.1:5088 0.0.0.0:* users:((\"quibbon\",pid=9,fd=5))\nLISTEN 0 5 *:1443 *:* users:((\"nc\",pid=7,fd=5))\n";
        Assert.That(EntrancePort.TakenBy(443, Quibbon), Is.Null);
        Assert.That(EntrancePort.TakenBy(443, "LISTEN 0 511 0.0.0.0:443 0.0.0.0:* users:((\"nginx\",pid=4,fd=6),(\"nginx\",pid=5,fd=6))\nLISTEN 0 511 [::]:443 [::]:* users:((\"nginx\",pid=4,fd=7))\n"),
            Is.EqualTo("Port 443, which clientAccess.url needs, is already used on this server by nginx. Give clientAccess.url another port, or free this one. To share it with websites, see clientAccess.behindPort in docs/install.md."));
        // Also one that only this server reaches is in the way.
        Assert.That(EntrancePort.TakenBy(443, "LISTEN 0 5 127.0.0.1:443 0.0.0.0:* users:((\"python3\",pid=4,fd=6))"), Does.Contain("by python3."));
    }

    [Test]
    public async Task The_address_for_clients_needs_a_hub_a_name_a_certificate_and_a_port_of_its_own()
    {
        var care = await OpenForClientsAsync();
        var settings = care.Settings;
        Assert.That(SettingsCheck.Problems(settings), Is.Empty);
        var good = settings.ClientAccess.Url;
        foreach (var url in new[] { "http://care.example.test:5444", "https://192.168.1.5:5444", "https://care.example.test:5444/app", "https://care.example.test:5088", "https://care.example.test:5089" })
        {
            settings.ClientAccess.Url = url;
            Assert.That(SettingsCheck.Problems(settings), Has.Count.EqualTo(1).And.Some.Contains("clientAccess.url"), url);
        }

        settings.ClientAccess.Url = "";
        Assert.That(SettingsCheck.Problems(settings), Has.Count.EqualTo(1).And.Some.Contains("no url"));
        settings.ClientAccess.Url = good;
        settings.Hub.Enabled = false;
        Assert.That(SettingsCheck.Problems(settings), Has.Count.EqualTo(1).And.Some.Contains("only for a hub"));
        settings.Hub.Enabled = true;
        (settings.Phone.Url, settings.Phone.Certificate, settings.Phone.Key) = ($"https://sre.example.test:{care.Port}", settings.ClientAccess.Certificate, settings.ClientAccess.Key);
        Assert.That(SettingsCheck.Problems(settings), Has.Count.EqualTo(1).And.Some.Contains("another port than phone.url"));
        settings.Phone.Url = "";
        settings.ClientAccess.Key = "care.key";
        Assert.That(SettingsCheck.Problems(settings), Has.Count.EqualTo(1).And.Some.Contains("clientAccess.key"));
        Assert.That(SettingsCheck.Problems(new Settings()).Where(p => p.Contains("clientAccess", StringComparison.Ordinal)), Is.Empty, "off by default");

        var watch = new ClientCertificateWatch(settings.ClientAccess, new CertificateSettings { Days = 14 }, _clock);
        _clock.Now += TimeSpan.FromDays(25);
        Assert.That((await watch.ReadAsync(default)).Findings.Single().Title, Is.EqualTo("The certificate of the address for clients expires soon"));
    }

    [Test]
    public async Task Somebody_of_a_client_chooses_alerts_and_an_administrator_sees_which()
    {
        var care = await OpenForClientsAsync();
        using var owner = await SignInWithTokenAsync(care.Dashboard);
        using var mia = await JoinAsync(care, "mia", care.Miller);
        using var jo = await JoinAsync(care, "jo", care.Jones);
        var id = Accounts.FindByName("mia")!.Id;
        async Task<JsonNode> MineAsync(Visitor who) => (await (await who.GetAsync("/api/me/alerts")).Content.ReadFromJsonAsync<JsonNode>())!;
        Assert.That((await MineAsync(mia)).ToJsonString(), Does.StartWith("""{"hasMail":false,"email":"","mailOn":false,"browsers":0,"publicKey":"B"""));

        // Without mail settings on the hub, and without an address, there is nothing to switch on.
        Assert.That((await mia.PostAsync("/api/me/alerts/mail", new { on = true })).StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        await using var mails = new MailReceiver();
        care.Settings.Email.Host = "127.0.0.1";
        (care.Settings.Email.Port, care.Settings.Email.Encrypted, care.Settings.Email.From) = (mails.Port, false, "alerts@example.com");
        Assert.That((await mia.PostAsync("/api/me/alerts/mail", new { on = true })).StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
        Assert.That((await mia.PostAsync("/api/me/alerts/test")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        // Only an administrator writes the address, and only the person switches it on.
        using var worker = await SignInAsync(care.Dashboard, "otto", Role.Operator);
        Assert.That(await PostAsync(worker, $"/api/accounts/{id}/email", new { email = "mia@example.com" }), Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await PostAsync(owner, $"/api/accounts/{id}/email", new { email = "mia@example.com, eve@example.com" }), Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await PostAsync(owner, $"/api/accounts/{id}/email", new { email = " mia@example.com " }), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(AuditText, Does.Contain("account_email"));
        Assert.That((bool)(await MineAsync(mia))["mailOn"]!, Is.False);
        Assert.That((await mia.PostAsync("/api/me/alerts/mail", new { on = true })).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

        // The browser. Addresses of services that nobody knows are refused, as for phones.
        var browser = _pushes.Browser("mia");
        foreach (var bad in new[] { browser with { Endpoint = "https://127.0.0.1/x" }, browser with { Endpoint = "http://fcm.googleapis.com/x" }, browser with { Auth = "" }, new PushAddress("", "", "") })
            Assert.That((await mia.AlertAsync(bad)).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        // The sign-in alone is not enough, and neither is the passkey of somebody else or a signature for another browser.
        Assert.That((await mia.PostAsync("/api/me/alerts/browser", browser)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await mia.AlertAsync(browser, jo.Own)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((await mia.AlertAsync(browser, signedFor: _pushes.Browser("eve").Endpoint)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That((int)(await MineAsync(mia))["browsers"]!, Is.Zero);
        Assert.That((await mia.AlertAsync(browser)).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await (await mia.PostAsync("/api/me/alerts/browser/is", new { browser.Endpoint })).Content.ReadAsStringAsync(), Is.EqualTo("""{"on":true}"""));
        Assert.That(await (await jo.PostAsync("/api/me/alerts/browser/is", new { browser.Endpoint })).Content.ReadAsStringAsync(), Is.EqualTo("""{"on":false}"""));
        await jo.PostAsync("/api/me/alerts/browser/off", new { browser.Endpoint });
        Assert.That((int)(await MineAsync(mia))["browsers"]!, Is.EqualTo(1), "nobody else can switch it off");
        Assert.That((await MineAsync(jo)).ToJsonString(), Does.Not.Contain("mia"));

        _pushes.Texts.Clear();
        Assert.That((await mia.PostAsync("/api/me/alerts/test")).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((mails.Mails.Single().To, _pushes.Texts.Single().Of), Is.EqualTo(("mia@example.com", "mia")));

        // On the dashboard: who gets what, without the address of a browser.
        var people = await owner.GetStringAsync("/api/accounts");
        Assert.That(people, Does.Contain("\"email\":\"mia@example.com\",\"mailOn\":true,\"browsers\":1").And.Not.Contain("googleapis"));
        using var added = await owner.PostAsJsonAsync("/api/accounts", new { name = "max", role = "viewer", client = care.Miller.Id, email = "max@example.com" });
        Assert.That((added.StatusCode, Accounts.FindByName("max")!.Email), Is.EqualTo((HttpStatusCode.OK, "max@example.com")));
        Assert.That(await PostAsync(owner, "/api/accounts", new { name = "vera", role = "viewer", email = "vera@example.com" }), Is.EqualTo(HttpStatusCode.BadRequest), "one of the team");

        // It ends with the passkey.
        Accounts.Invite(id);
        Assert.That((int)(await MineAsync(jo))["browsers"]!, Is.Zero);
        Assert.That(Accounts.Find(id)!.Passkeys, Is.Empty);
        Assert.That((await mia.GetAsync("/api/me/alerts")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }
}
