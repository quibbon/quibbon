using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Quibbon.Accounts;
using Quibbon.Actions;
using Quibbon.Alerts;
using Quibbon.Fleet;
using Quibbon.Incidents;
using Quibbon.Metrics;
using Quibbon.Phones;
using Quibbon.Platform;
using Quibbon.Probes;
using Quibbon.Setup;

namespace Quibbon.Tests;

public sealed class PhoneTests
{
    private const string Host = "sre.example.test";
    private const string Code = "00112233445566778899aabbccddeeff";
    private const string Restart = "/api/servers/local/incidents/i1/proposals/p1", Other = "/api/servers/local/incidents/i1/proposals/p2", Free = "/api/servers/local/incidents/i1/proposals/p3";

    private readonly FakeClock _clock = new();
    private TempFolder _folder = null!;
    private Settings _settings = null!;
    private FakeServices _services = null!;
    private PhoneApp _app = null!;
    private ServiceProvider _main = null!;
    private Announcer _announcer = null!;
    private StatusPages _pages = null!;
    private int _port;

    [SetUp]
    public async Task SetUp()
    {
        (_folder, _clock.Now) = (new TempFolder(), DateTimeOffset.UtcNow);
        using (var free = new TcpListener(IPAddress.Loopback, 0))
        {
            free.Start();
            _port = ((IPEndPoint)free.LocalEndpoint).Port;
        }

        var (certificate, key) = (Path.Combine(_folder.Path, "phone.crt"), Path.Combine(_folder.Path, "phone.key"));
        using var pair = RSA.Create(2048);
        var request = new CertificateRequest($"CN={Host}", pair, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(Host);
        request.CertificateExtensions.Add(names.Build());
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        await File.WriteAllTextAsync(certificate, made.ExportCertificatePem());
        await File.WriteAllTextAsync(key, pair.ExportPkcs8PrivateKeyPem());
        _settings = new Settings
        {
            Monitor = { Services = ["shop"] }, Harness = { DryRun = false, AnyCommand = { Enabled = true } },
            Phone = { Url = $"https://{Host}:{_port}", Certificate = certificate, Key = key },
            Phones = [new PhoneSettings { Name = "pixel", Code = PhoneBook.HashOf(Code), Until = _clock.Now.AddMinutes(10) }],
        };
        await StartAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        await StopAsync();
        _accounts?.Dispose();
        _accounts = null;
        _folder.Dispose();
    }

    private async Task StartAsync()
    {
        _services = new FakeServices();
        var audit = new AuditLog(Path.Combine(_folder.Path, "audit.jsonl"), _clock);
        var harness = new Harness([new RestartServiceAction(_settings, _services), new AnyCommandAction(_settings.Harness.AnyCommand, new FreeRunner(new FakeRunner()))], _settings.Harness, audit, _clock);
        var probes = new ProbeCatalog([new ServiceProbe(_settings, _services, new FakeRunner())]);
        var store = new IncidentStore(Path.Combine(_folder.Path, "incidents.json"));
        var restart = new Dictionary<string, string> { ["service"] = "shop" };
        if (store.Find("i1") is null)
            store.Add(new Incident("i1", null, "The shop is down", _clock.Now, "x")
            {
                State = IncidentState.WaitingForApproval,
                Proposals = [new Proposal("p1", "restart_service", restart, "r", "Restart the service shop, or start it if it is stopped.", ""), new Proposal("p2", "restart_service", restart, "r", "Restart the service shop, or start it if it is stopped.", ""), new Proposal("p3", AnyCommandAction.ActionName, new Dictionary<string, string> { ["command"] = "id" }, "r", "id", "")],
            });
        var desk = new IncidentDesk(store, probes, new FirstChecks(_settings), harness, new ScriptedModel(), _settings.Llm, [], _clock);
        var latest = new LatestSnapshot();
        latest.Set(new Snapshot(_clock.Now, new MachineMetrics(12, 100, 50, [new DiskUsage("/", 100, 25)], 0, 0), [], []));
        var local = new LocalServer(_settings, latest, store, desk, probes, harness, new BlockList(new FakeFirewall(), Path.Combine(_folder.Path, "blocks.json"), audit, _clock), new AutomationSchedule([], _ => null, _clock));
        _main = new ServiceCollection().AddSingleton(local).AddSingleton<IAnnouncer>(_announcer = new Announcer())
            .AddSingleton(_pages = new StatusPages(Path.Combine(_folder.Path, "status.json"), (_, _) => true, () => [("local", "shop")], _clock, NullLogger<StatusPages>.Instance)).BuildServiceProvider();
        var push = new WebPush(WebPush.LoadOrCreateKey(Path.Combine(_folder.Path, "push-key.pem")), new HttpClient(), _settings.Phone.Url, _clock);
        _app = new PhoneApp(_settings, new PhoneBook(Path.Combine(_folder.Path, "phones.json"), _settings.Phones, _clock, _accounts), push, _folder.Path, _main, _clock, NullLogger<PhoneApp>.Instance);
        await _app.StartAsync(default);
    }

    private sealed class Announcer : IAnnouncer
    {
        public List<string> Texts { get; } = [];
        public void Announce(string text, bool quiet = false) => Texts.Add(text);
    }

    private AccountBook? _accounts;

    private async Task StopAsync()
    {
        await _app.StopAsync(default);
        await _app.DisposeAsync();
        await _main.DisposeAsync();
    }

    /// <summary>A phone with its browser, whose passkey is made here in software.</summary>
    private sealed class Browser : IDisposable
    {
        private readonly HttpClient _http;
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly byte[] _id = RandomNumberGenerator.GetBytes(16);
        private readonly string _origin;
        private string _user = "";

        public Browser(int port)
        {
            _origin = $"https://{Host}:{port}";
            _http = new HttpClient(new SocketsHttpHandler
            {
                SslOptions = { RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate!.Subject == $"CN={Host}" },
                ConnectCallback = async (_, cancellation) =>
                {
                    var client = new TcpClient();
                    await client.ConnectAsync(IPAddress.Loopback, port, cancellation);
                    return client.GetStream();
                },
            }) { BaseAddress = new Uri(_origin) };
            _http.DefaultRequestHeaders.Add("Origin", _origin);
        }

        public string SignedOrigin { get; set; } = "";
        public bool LooksAtFace { get; set; } = true;

        public Task<HttpResponseMessage> PostAsync(string path, object? body = null) => _http.PostAsJsonAsync(path, body ?? new { });
        public Task<HttpResponseMessage> GetAsync(string path) => _http.GetAsync(path);
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request) => _http.SendAsync(request);

        public async Task<HttpStatusCode> AddAsync(string code)
        {
            var asked = await PostAsync("/api/phone/invited", new { value = code });
            if (!asked.IsSuccessStatusCode) return asked.StatusCode;
            var (ticket, options) = await ReadAsync(asked);
            _user = (string)options["user"]!["id"]!;
            var point = _key.ExportParameters(false).Q;
            byte[] cose = [0xa5, 0x01, 0x02, 0x03, 0x26, 0x20, 0x01, 0x21, 0x58, 0x20, .. point.X!, 0x22, 0x58, 0x20, .. point.Y!];
            var data = Data(0x40, [.. new byte[16], 0, (byte)_id.Length, .. _id, .. cose]);
            // {"fmt": "none", "attStmt": {}, "authData": data}
            byte[] attestation = [0xa3, 0x63, .. "fmt"u8, 0x64, .. "none"u8, 0x67, .. "attStmt"u8, 0xa0, 0x68, .. "authData"u8, 0x58, (byte)data.Length, .. data];
            var credential = Credential(new JsonObject { ["clientDataJSON"] = Encode(Client("webauthn.create", options)), ["attestationObject"] = Encode(attestation), ["transports"] = new JsonArray("internal") });
            return (await PostAsync("/api/phone/add", new { code, ticket, credential })).StatusCode;
        }

        public async Task<HttpStatusCode> SignInAsync() => (await PostAsync("/api/phone/sign-in", await SignAsync(await PostAsync("/api/phone/ask")))).StatusCode;

        /// <summary>Signs the question for one proposal, and sends the answer for another if <paramref name="sendTo"/> says so.</summary>
        public async Task<HttpStatusCode> DecideAsync(string proposal, string kind = "approve", string? sendTo = null)
        {
            var shown = await ShownAsync(proposal);
            var asked = await PostAsync($"{proposal}/confirm", new { kind, shown });
            if (!asked.IsSuccessStatusCode) return asked.StatusCode;
            return (await PostAsync(sendTo ?? $"{proposal}/{kind}", await SignAsync(asked, shown))).StatusCode;
        }

        /// <summary>What the page shows of a proposal.</summary>
        public async Task<JsonNode?> ShownAsync(string proposal)
        {
            using var response = await GetAsync(proposal[..proposal.IndexOf("/proposals/", StringComparison.Ordinal)]);
            if (!response.IsSuccessStatusCode) return null;
            var found = (await response.Content.ReadFromJsonAsync<JsonNode>())!["proposals"]!.AsArray().Single(p => (string)p!["id"]! == proposal[(proposal.LastIndexOf('/') + 1)..])!;
            return new JsonObject { ["preview"] = found["preview"]!.DeepClone(), ["estimate"] = found["estimate"]!.DeepClone(), ["reason"] = found["reason"]!.DeepClone() };
        }

        public async Task<object> SignAsync(HttpResponseMessage asked, JsonNode? shown = null)
        {
            var (ticket, options) = await ReadAsync(asked);
            var (data, client) = (Data(0, []), Client("webauthn.get", options));
            var signature = _key.SignData([.. data, .. SHA256.HashData(client)], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return new { ticket, shown, credential = Credential(new JsonObject { ["clientDataJSON"] = Encode(client), ["authenticatorData"] = Encode(data), ["signature"] = Encode(signature), ["userHandle"] = _user }) };
        }

        private static async Task<(string Ticket, JsonNode Options)> ReadAsync(HttpResponseMessage asked)
        {
            var question = (await asked.Content.ReadFromJsonAsync<JsonNode>())!;
            return ((string)question["ticket"]!, JsonNode.Parse((string)question["options"]!)!);
        }

        private byte[] Client(string type, JsonNode options) => JsonSerializer.SerializeToUtf8Bytes(new { type, challenge = (string)options["challenge"]!, origin = SignedOrigin.Length > 0 ? SignedOrigin : _origin, crossOrigin = false });

        private byte[] Data(byte flags, byte[] more)
        {
            var count = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(count, 0);
            return [.. SHA256.HashData(Encoding.UTF8.GetBytes(Host)), (byte)(flags | 0x01 | (LooksAtFace ? 0x04 : 0)), .. count, .. more];
        }

        private string Credential(JsonObject response) => new JsonObject { ["id"] = Encode(_id), ["rawId"] = Encode(_id), ["type"] = "public-key", ["clientExtensionResults"] = new JsonObject(), ["response"] = response }.ToJsonString();

        private static string Encode(byte[] bytes) => Base64Url.EncodeToString(bytes);

        public void Dispose()
        {
            _http.Dispose();
            _key.Dispose();
        }
    }

    [Test]
    public async Task A_phone_is_added_once_and_gets_in_with_its_passkey_only()
    {
        using var phone = new Browser(_port);
        Assert.That((await phone.GetAsync("/api/servers")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(await phone.AddAsync("ffffffffffffffffffffffffffffffff"), Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(await phone.AddAsync(Code), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await (await phone.GetAsync("/api/servers")).Content.ReadAsStringAsync(), Does.Contain("\"phone\":\"pixel\""));

        using var second = new Browser(_port);
        Assert.That(await second.AddAsync(Code), Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That(await second.SignInAsync(), Is.EqualTo(HttpStatusCode.Unauthorized));

        // Signing out also ends every copy of the cookie.
        var cookie = (await phone.PostAsync("/api/phone/sign-in", await phone.SignAsync(await phone.PostAsync("/api/phone/ask")))).Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        async Task<HttpStatusCode> WithCopyAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/api/servers");
            request.Headers.Add("Cookie", cookie);
            return (await second.SendAsync(request)).StatusCode;
        }

        Assert.That(await WithCopyAsync(), Is.EqualTo(HttpStatusCode.OK));
        await phone.PostAsync("/api/logout");
        Assert.That((await phone.GetAsync("/api/servers")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(await WithCopyAsync(), Is.EqualTo(HttpStatusCode.Unauthorized));
        phone.LooksAtFace = false;
        Assert.That(await phone.SignInAsync(), Is.EqualTo(HttpStatusCode.Unauthorized));
        (phone.LooksAtFace, phone.SignedOrigin) = (true, "https://sre.example.evil");
        Assert.That(await phone.SignInAsync(), Is.EqualTo(HttpStatusCode.Unauthorized));
        phone.SignedOrigin = "";
        Assert.That(await phone.SignInAsync(), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That((await phone.GetAsync("/api/servers")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task The_role_of_its_account_counts_for_a_phone()
    {
        await StopAsync();
        _accounts = new AccountBook(Path.Combine(_folder.Path, "accounts.json"), _clock);
        var anna = _accounts.Add("anna", Role.Viewer).Account;
        _settings.Phones[0].Account = anna.Id;
        await StartAsync();
        using var phone = new Browser(_port);
        Assert.That(await phone.AddAsync(Code), Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(await (await phone.GetAsync("/api/servers")).Content.ReadAsStringAsync(), Does.Contain("\"role\":\"viewer\"").IgnoreCase);
        Assert.That((await phone.GetAsync("/api/servers/local/state")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await phone.PostAsync("/api/servers/local/incidents", new { text = "Why?" })).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        foreach (var kind in new[] { "approve", "decline" })
        {
            Assert.That(await phone.DecideAsync(Restart, kind), Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That((await phone.PostAsync($"{Restart}/{kind}")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "without asking first");
        }

        Assert.That((await phone.PostAsync("/api/push/off")).StatusCode, Is.EqualTo(HttpStatusCode.NoContent), "its own messages");

        // At once, without signing in again.
        _accounts.SetRole(anna.Id, Role.Operator);
        Assert.That(await phone.DecideAsync(Restart), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await File.ReadAllTextAsync(Path.Combine(_folder.Path, "audit.jsonl")), Does.Contain("anna (phone pixel)"));
        _accounts.SetRole(anna.Id, Role.Administrator);
        Assert.That(await phone.DecideAsync(Free), Is.EqualTo(HttpStatusCode.Forbidden), "a command that the AI wrote, on any phone");

        _accounts.Remove(anna.Id);
        Assert.That((await phone.GetAsync("/api/servers")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(await phone.SignInAsync(), Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    /// <summary>Alerts are about all servers.</summary>
    [Test]
    public void A_phone_of_a_client_gets_no_alerts()
    {
        using var accounts = new AccountBook(Path.Combine(_folder.Path, "accounts.json"), _clock);
        var mia = accounts.Add("mia", Role.Viewer, "c1").Account;
        PhoneSettings[] allowed = [new() { Name = "pixel", Code = "a", Until = _clock.Now.AddMinutes(10), Account = mia.Id }];
        var book = new PhoneBook(Path.Combine(_folder.Path, "book.json"), allowed, _clock, accounts);
        book.Add(new Phone("a", "pixel"), new Microsoft.AspNetCore.Identity.UserPasskeyInfo([1], [2], _clock.Now, 0, [], true, false, false, [], []));
        book.SetPush("a", new PushAddress("https://push.example.test", "x", "y"));
        Assert.That((book.Receivers.Count, book.IsAdded("a"), book.MayHaveAlerts("a")), Is.EqualTo((0, true, false)));
    }

    /// <summary>This phone app has no hub, so nothing here belongs to the client.</summary>
    [Test]
    public async Task A_phone_of_a_client_reaches_no_server_of_somebody_else()
    {
        await StopAsync();
        _accounts = new AccountBook(Path.Combine(_folder.Path, "accounts.json"), _clock);
        _settings.Phones[0].Account = _accounts.Add("mia", Role.Viewer, "c1").Account.Id;
        await StartAsync();
        using var phone = new Browser(_port);
        Assert.That(await phone.AddAsync(Code), Is.EqualTo(HttpStatusCode.NoContent));
        foreach (var path in new[] { "/api/servers/local/state", "/api/servers/local/incidents/i1", "/api/servers/fleet/state" }) Assert.That((await phone.GetAsync(path)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), path);
        Assert.That((await phone.GetAsync("/api/push")).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(await phone.DecideAsync(Restart), Is.EqualTo(HttpStatusCode.Forbidden));
        Assert.That(_services.Restarted, Is.Empty);
        Assert.That(await (await phone.GetAsync("/api/servers")).Content.ReadAsStringAsync(), Does.Not.Contain("shop"));
    }

    [Test]
    public void A_phone_of_a_removed_account_gets_no_alerts()
    {
        using var accounts = new AccountBook(Path.Combine(_folder.Path, "accounts.json"), _clock);
        var anna = accounts.Add("anna", Role.Viewer).Account;
        PhoneSettings[] allowed = [new() { Name = "pixel", Code = "a", Until = _clock.Now.AddMinutes(10), Account = anna.Id }];
        var path = Path.Combine(_folder.Path, "book.json");
        var book = new PhoneBook(path, allowed, _clock, accounts);
        book.Add(new Phone("a", "pixel"), new Microsoft.AspNetCore.Identity.UserPasskeyInfo([1], [2], _clock.Now, 0, [], true, false, false, [], []));
        book.SetPush("a", new PushAddress("https://push.example.test", "x", "y"));
        Assert.That(book.Receivers, Has.Count.EqualTo(1));

        // Its passkey stays while the administrator lists the phone, also if the accounts could not be read for once.
        Assert.That((new PhoneBook(path, allowed, _clock).Receivers.Count, new PhoneBook(path, allowed, _clock, accounts).Receivers.Count), Is.EqualTo((0, 1)));
        accounts.Remove(anna.Id);
        Assert.That((book.Receivers.Count, book.IsAdded("a"), book.Find("a")), Is.EqualTo((0, false, (Phone?)null)));
    }

    [Test]
    public async Task A_code_ends_after_its_time()
    {
        _clock.Now += TimeSpan.FromMinutes(11);
        using var phone = new Browser(_port);
        Assert.That(await phone.AddAsync(Code), Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task A_signature_is_good_for_one_proposal()
    {
        using var phone = new Browser(_port);
        await phone.AddAsync(Code);
        Assert.That((await phone.PostAsync($"{Restart}/approve", new { shown = await phone.ShownAsync(Restart) })).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "without a signature");
        Assert.That((await phone.PostAsync($"{Restart}/confirm", new { kind = "approve", shown = new { preview = "Something else", estimate = "", reason = "r" } })).StatusCode, Is.EqualTo(HttpStatusCode.Conflict), "for a text that it does not have");
        Assert.That((await phone.PostAsync($"{Restart}/approve", await phone.SignAsync(await phone.PostAsync("/api/phone/ask"), await phone.ShownAsync(Restart)))).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "with the one for signing in");
        Assert.That((int)await phone.DecideAsync(Other, sendTo: $"{Restart}/approve"), Is.GreaterThanOrEqualTo(400), "with the one for another proposal");
        Assert.That((int)await phone.DecideAsync(Restart, "decline", $"{Restart}/approve"), Is.GreaterThanOrEqualTo(400), "with the one for declining");
        Assert.That(_services.Restarted, Is.Empty);

        Assert.That(await phone.DecideAsync(Restart), Is.EqualTo(HttpStatusCode.OK));
        Assert.That(_services.Restarted, Is.EqualTo(new[] { "shop" }));
        Assert.That(await File.ReadAllTextAsync(Path.Combine(_folder.Path, "audit.jsonl")), Does.Contain("phone pixel"));
    }

    [Test]
    public async Task What_a_phone_may_not_do_does_not_exist()
    {
        using var phone = new Browser(_port);
        await phone.AddAsync(Code);
        Assert.That(await phone.DecideAsync(Free), Is.EqualTo(HttpStatusCode.Forbidden));
        foreach (var path in new[] { "/api/login", "/api/hub/servers", "/api/hub/updates/start", "/api/servers/local/automations", "/api/servers/local/alerts/problems", "/api/servers/local/blocks/1.1.1.1/remove", "/api/servers/local/changes/x/undo" })
            Assert.That((await phone.PostAsync(path)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), path);
        Assert.That(await phone.DecideAsync(Free, "decline"), Is.EqualTo(HttpStatusCode.NoContent));
    }

    [Test]
    public async Task Customers_see_a_status_page_here_but_cannot_change_one()
    {
        var id = _pages.Put("", "Shop", "", [new StatusSite("local", "shop", "Online shop")]);
        using var visitor = new Browser(_port);
        Assert.That(await (await visitor.GetAsync($"/status/{id}")).Content.ReadAsStringAsync(), Does.Contain("Online shop"));
        Assert.That((await visitor.GetAsync("/status/other")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        Assert.That((await visitor.PostAsync($"/api/status/{id}/remove")).IsSuccessStatusCode, Is.False);
        Assert.That(_pages.Pages, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Another_name_or_website_gets_nothing()
    {
        using var phone = new Browser(_port);
        // The right name for the certificate, and then another one. HttpClient would use the same for both.
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, _port);
            await using var tls = new SslStream(client.GetStream(), false, (_, certificate, _, _) => certificate!.Subject == $"CN={Host}");
            await tls.AuthenticateAsClientAsync(Host);
            await tls.WriteAsync("GET / HTTP/1.1\r\nHost: 192.168.1.5\r\nConnection: close\r\n\r\n"u8.ToArray());
            Assert.That(await new StreamReader(tls).ReadLineAsync(), Does.Contain("421"));
        }

        using var foreign = new HttpRequestMessage(HttpMethod.Post, "/api/phone/ask") { Headers = { { "Origin", "https://evil.example" } } };
        Assert.That((await phone.SendAsync(foreign)).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        var page = await phone.GetAsync("/");
        Assert.That(await page.Content.ReadAsStringAsync(), Does.Contain("class=\"phone\"").And.Contain("/app.js").And.Contain("/manifest.json"));
        Assert.That(page.Headers.GetValues("Content-Security-Policy").Single(), Does.Contain("worker-src 'self'").And.Contain("default-src 'none'"));
    }

    [Test]
    public async Task A_phone_that_was_removed_is_out_at_once_and_one_that_stays_need_not_be_added_again()
    {
        using var phone = new Browser(_port);
        await phone.AddAsync(Code);
        await StopAsync();
        await StartAsync();
        Assert.That((await phone.GetAsync("/api/servers")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await StopAsync();
        _settings.Phones.Clear();
        await StartAsync();
        Assert.That((await phone.GetAsync("/api/servers")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(await phone.SignInAsync(), Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That(await File.ReadAllTextAsync(Path.Combine(_folder.Path, "phones.json")), Is.EqualTo("[]"));
    }

    [Test]
    public async Task Strangers_have_few_attempts()
    {
        using var phone = new Browser(_port);
        var answers = new List<HttpStatusCode>();
        for (var i = 0; i < 35; i++) answers.Add((await phone.PostAsync("/api/phone/ask")).StatusCode);
        Assert.That(answers, Does.Contain(HttpStatusCode.TooManyRequests));
    }

    [Test]
    public void The_example_of_the_standard_is_encrypted_as_it_says()
    {
        // RFC 8291, section 5.
        static byte[] Decode(string text) => Base64Url.DecodeFromChars(text);
        var own = Decode("BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8");
        using var key = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = { X = own[1..33], Y = own[33..] }, D = Decode("yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw") });
        var address = new PushAddress("", "BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4", "BTBZMqHH6r4Tts7J_aSIgg");
        Assert.That(Base64Url.EncodeToString(WebPush.Encrypt(address, "When I grow up, I want to be a watermelon"u8.ToArray(), key, Decode("DGv6ra1nlYgDCS1FRnbzlw"))),
            Is.EqualTo("DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_yl95bQpu6cVPTpK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN"));
    }

    [TestCase("https://fcm.googleapis.com/fcm/send/abc", true)]
    [TestCase("https://web.push.apple.com/abc", true)]
    [TestCase("http://fcm.googleapis.com/fcm/send/abc", false)]
    [TestCase("https://fcm.googleapis.com:8443/abc", false)]
    [TestCase("https://192.168.1.1/abc", false)]
    [TestCase("https://fcm.googleapis.com.evil.example/abc", false)]
    [TestCase("https://evilpush.apple.com/abc", false)]
    public void Messages_only_go_to_the_makers_of_browsers(string url, bool isAllowed) =>
        Assert.That(WebPush.IsValid(new PushAddress(url, "BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4", "BTBZMqHH6r4Tts7J_aSIgg")), Is.EqualTo(isAllowed));

    [Test]
    public void The_locked_screen_shows_no_address_and_no_log()
    {
        var text = PhoneAlerts.Compose(new Alert("Password guessing from 203.0.113.7 and 2001:db8::5", "sshd: Failed password for root", "warning", "i7"), "home");
        Assert.That(text.Title, Is.EqualTo("home: Password guessing from an address and an address"));
        Assert.That(text.Body, Does.Not.Contain("sshd"));
        Assert.That(text.Url, Is.EqualTo("/#local/problems/local/i7"));
        Assert.That(PhoneAlerts.Compose(new Alert("web1: nightly review at 03:00", "", "ok", ""), "home").Title, Is.EqualTo("web1: nightly review at 03:00"));
    }

    [Test]
    public void The_command_shows_the_code_and_keeps_only_its_hash()
    {
        var path = Path.Combine(_folder.Path, "quibbon.json");
        using var output = new StringWriter();
        Assert.That(TrustCommand.AddPhone(path, _settings, "my-phone", _clock, output), Is.Zero);
        var code = output.ToString().Split("#add/")[1][..32];
        var file = File.ReadAllText(TrustCommand.FileFor(path));
        Assert.That(file, Does.Contain(PhoneBook.HashOf(code)).And.Not.Contain(code));
        Assert.That(TrustCommand.AddPhone(path, _settings, "my-phone", _clock, output), Is.Not.Zero);
        Assert.That(file, Does.Not.Contain("account"), "older versions would refuse it");
        using var accounts = new AccountBook(Path.Combine(_folder.Path, "accounts.json"), _clock);
        var anna = accounts.Add("anna", Role.Operator).Account;
        Assert.That(TrustCommand.AddPhone(path, _settings, "second", _clock, output, "nobody", accounts), Is.Not.Zero);
        Assert.That(TrustCommand.AddPhone(path, _settings, "second", _clock, output, "Anna", accounts), Is.Zero);
        Assert.That(File.ReadAllText(TrustCommand.FileFor(path)), Does.Contain(anna.Id));
        Assert.That(TrustCommand.RemoveDevice(path, "my-phone"), Is.Zero);
        Assert.That(File.ReadAllText(TrustCommand.FileFor(path)), Does.Not.Contain("my-phone"));
    }

    [Test]
    public void The_address_for_phones_needs_a_name_and_a_port_of_its_own()
    {
        Assert.That(SettingsCheck.Problems(_settings), Is.Empty);
        foreach (var url in new[] { "http://sre.example.test:5443", "https://192.168.1.5:5443", "https://sre.example.test:5443/app", "https://sre.example.test:5088", "https://sre.example.test:5089" })
        {
            _settings.Phone.Url = url;
            Assert.That(SettingsCheck.Problems(_settings), Has.Count.EqualTo(1), url);
        }
    }

    [TestCase("127.0.0.1", true)]
    [TestCase("::ffff:192.168.1.20", true)]
    [TestCase("fe80::1", true)]
    [TestCase("8.8.8.8", false)]
    [TestCase("::ffff:8.8.8.8", false)]
    [TestCase("2606:4700:4700::1111", false)]
    public void Only_phones_in_the_network_of_the_hub_get_an_answer_unless_the_settings_open_it(string address, bool isNear)
    {
        Assert.That(PhoneApp.MayCall(IPAddress.Parse(address), _settings.Phone), Is.EqualTo(isNear));
        _settings.Phone.Public = true;
        Assert.That(PhoneApp.MayCall(IPAddress.Parse(address), _settings.Phone), Is.True);
    }

    [Test]
    public async Task One_network_cannot_take_all_connections()
    {
        var limit = new CallerLimit(_clock, open: 2, perMinute: 3);
        var (end, served) = (new TaskCompletionSource(), 0);
        Task Call(string from, bool stays) => limit.ServeAsync(IPAddress.Parse(from), () =>
        {
            served++;
            return stays ? end.Task : Task.CompletedTask;
        });

        var open = new[] { Call("2001:db8::1", true), Call("2001:db8::2", true) };
        await Call("2001:db8::3", false);
        Assert.That(served, Is.EqualTo(2), "a third one at the same time");
        await Call("2001:db8:0:1::1", false);
        Assert.That(served, Is.EqualTo(3), "another network");

        end.SetResult();
        await Task.WhenAll(open);
        for (var i = 0; i < 3; i++) await Call("2001:db8::1", false);
        Assert.That(served, Is.EqualTo(4), "more than three in a minute");

        _clock.Now += TimeSpan.FromMinutes(1);
        await Call("192.0.2.1", false);
        Assert.That((served, limit.Known), Is.EqualTo((5, 1)), "it forgets who is gone");
        await Call("2001:db8::1", false);
        Assert.That(served, Is.EqualTo(6));
    }

    [Test]
    public async Task The_networks_of_one_customer_have_a_limit_together()
    {
        var limit = new CallerLimit(_clock, open: 2, perMinute: 100);
        var (end, served) = (new TaskCompletionSource(), 0);
        Task Call(string from) => limit.ServeAsync(IPAddress.Parse(from), () =>
        {
            served++;
            return end.Task;
        });

        var open = Enumerable.Range(0, 100).Select(i => Call($"2001:db8:1:{i:x}::1")).ToList();
        Assert.That(served, Is.EqualTo(8));
        open.Add(Call("2001:db8:2::1"));
        Assert.That(served, Is.EqualTo(9), "another customer");
        open.AddRange(Enumerable.Range(1, 100).Select(i => Call($"192.0.2.{i}")));
        Assert.That(served, Is.EqualTo(109), "with IPv4, an address is a customer");
        end.SetResult();
        await Task.WhenAll(open);
        _ = Call("2001:db8:1::1");
        Assert.That(served, Is.EqualTo(110), "they are gone again");
    }

    [Test]
    public async Task A_failed_connection_counts_no_longer()
    {
        var limit = new CallerLimit(_clock, open: 1);
        Assert.ThrowsAsync<IOException>(() => limit.ServeAsync(IPAddress.Loopback, () => throw new IOException()));
        var served = false;
        await limit.ServeAsync(IPAddress.Loopback, () =>
        {
            served = true;
            return Task.CompletedTask;
        });
        Assert.That(served, Is.True);
    }

    [TestCase("192.0.2.1")]
    [TestCase("evil.example")]
    public void Who_does_not_know_the_name_does_not_see_the_certificate(string name)
    {
        using var client = new TcpClient();
        client.Connect(IPAddress.Loopback, _port);
        var seen = false;
        using var tls = new SslStream(client.GetStream(), false, (_, _, _, _) => seen = true);
        Assert.That(() => tls.AuthenticateAsClient(name), Throws.InstanceOf<IOException>().Or.InstanceOf<System.Security.Authentication.AuthenticationException>());
        Assert.That(seen, Is.False);
    }

    [Test]
    public async Task You_hear_of_a_new_phone()
    {
        using var phone = new Browser(_port);
        await phone.AddAsync(Code);
        Assert.That(_announcer.Texts.Single(), Does.Contain("the phone pixel was added, from 127.0.0.1").And.Contain("quibbon remove-device pixel"));
        await phone.SignInAsync();
        Assert.That(_announcer.Texts, Has.Count.EqualTo(1), "signing in at home is no news");
    }

    [Test]
    public async Task A_sign_in_ends_after_a_week_even_if_it_is_used()
    {
        using var phone = new Browser(_port);
        await phone.AddAsync(Code);
        _clock.Now += TimeSpan.FromDays(5);
        Assert.That((await phone.GetAsync("/api/servers")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        _clock.Now += TimeSpan.FromDays(3);
        Assert.That((await phone.GetAsync("/api/servers")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task You_hear_of_a_certificate_that_is_not_renewed()
    {
        var watch = new PhoneCertificateWatch(_settings.Phone, new CertificateSettings { Days = 14 }, _clock);
        Assert.That((await watch.ReadAsync(default)).Findings, Is.Empty);
        _clock.Now += TimeSpan.FromDays(25);
        Assert.That((await watch.ReadAsync(default)).Findings.Single().Title, Is.EqualTo("The certificate of the app for phones expires soon"));
        File.Delete(_settings.Phone.Certificate);
        Assert.ThrowsAsync<ProcessFailedException>(() => watch.ReadAsync(default));
    }
}
