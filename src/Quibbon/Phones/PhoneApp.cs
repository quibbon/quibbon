using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Quibbon.Accounts;
using Quibbon.Actions;
using Quibbon.Fleet;
using Quibbon.Incidents;

namespace Quibbon.Phones;

/// <summary>
/// The dashboard for phones, on an https address of its own. It has no token: a phone gets in with its passkey, after an administrator
/// added it. As far as the role of its account lets it, it can look, ask the AI, and approve or decline what the harness proposes, each with the passkey. Everything else that the
/// dashboard can do does not exist here.
/// </summary>
public sealed class PhoneApp(Settings settings, PhoneBook book, WebPush push, string dataPath, IServiceProvider main, TimeProvider clock, ILogger<PhoneApp> logger) : IHostedService, IAsyncDisposable
{
    private const int MaxBody = 64 * 1024;
    private const string PhoneId = "phone";
    // One person needs far less of each. Several can share an address, for example in a mobile network.
    private const int StrangerRequests = 30, Requests = 600;

    private sealed record Code(string? Value);

    private sealed record Answered(string? Code, string? Ticket, string? Credential);

    private sealed record Confirm(string? Kind);

    private sealed record Test(string? Endpoint);

    private readonly Uri _url = new(settings.Phone.Url);
    private readonly PhoneKeys _keys = new(book, new Uri(settings.Phone.Url), clock);
    private readonly PhoneCertificate _certificate = new(settings.Phone, logger);
    private readonly CallerLimit _callers = new(clock);
    private WebApplication? _app;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _app = Create();
        try
        {
            await _app.StartAsync(cancellationToken);
            logger.LogInformation("Phones open the dashboard at {Url}, {From}", _url, settings.Phone.Public ? "also from the internet" : "from the network of this server");
            _certificate.Get();
        }
        catch (Exception e) when (e is IOException or SocketException)
        {
            // The rest of Quibbon goes on without it.
            logger.LogError("Phones cannot open the dashboard, because port {Port} cannot be used: {Error}", _url.Port, e.Message);
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_app is not null) await _app.StopAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
        _keys.Dispose();
    }

    private WebApplication Create()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.Logging.AddFilter("Microsoft", LogLevel.Error);
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.AddServerHeader = false;
            o.Limits.MaxRequestBodySize = MaxBody;
            o.Limits.MaxConcurrentConnections = 1000;
            o.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            o.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(1);
            if (LinkPort.OnlyThisComputer) o.Listen(IPAddress.Loopback, _url.Port, Answer);
            else o.ListenAnyIP(_url.Port, Answer);

            void Answer(ListenOptions l)
            {
                // Before anything is read.
                l.Use(next => connection => connection.RemoteEndPoint is IPEndPoint { Address: var address } && MayCall(address, settings.Phone) ? _callers.ServeAsync(address, () => next(connection)) : Task.CompletedTask);
                l.UseHttps(new TlsHandshakeCallbackOptions
                {
                    HandshakeTimeout = TimeSpan.FromSeconds(5),
                    // Who does not know the name learns nothing here, not even the certificate. Scanners try addresses.
                    OnConnection = call => string.Equals(call.ClientHelloInfo.ServerName, _url.IdnHost, StringComparison.OrdinalIgnoreCase) && _certificate.Get() is { } certificate
                        ? ValueTask.FromResult(new SslServerAuthenticationOptions { ServerCertificateContext = certificate })
                        : throw new AuthenticationException("There is no certificate for this name."),
                });
            }
        });

        var services = builder.Services;
        // What the shared requests need. They stay the property of the main program.
        if (main.GetService<ClientBook>() is { } clients) services.AddSingleton(clients);
        services.AddSingleton(settings).AddSingleton(main.GetRequiredService<LocalServer>());
        if (main.GetService<Hub>() is { } hub)
            services.AddSingleton(hub).AddSingleton(main.GetRequiredService<FleetLead>()).AddSingleton(main.GetRequiredService<Rollout>()).AddSingleton(main.GetRequiredService<HubSettings>()).AddSingleton(main.GetRequiredService<Identity>());
        services.AddDataProtection().SetApplicationName("quibbon-phone").PersistKeysToFileSystem(Directory.CreateDirectory(Path.Combine(dataPath, "phone-keys")));
        services.AddSingleton(clock);
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
        {
            o.Cookie.Name = "__Host-quibbon-phone";
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.SameSite = SameSiteMode.Strict;
            // Not longer because it is used: a stolen one ends too.
            o.ExpireTimeSpan = TimeSpan.FromDays(7);
            o.SlidingExpiration = false;
            o.Events.OnRedirectToLogin = context =>
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            };
            o.Events.OnValidatePrincipal = context =>
            {
                // A phone that was removed is out at once, whatever its cookie says.
                if (context.Principal?.FindFirstValue(PhoneId) is not { } id || !book.IsAdded(id) || PrincipalOf(id) is not { } current) context.RejectPrincipal();
                // The role is that of its account now, not when it signed in.
                else context.ReplacePrincipal(current);
                return Task.CompletedTask;
            };
        });
        services.AddAuthorization();
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, IPAddress>(context => PerMinute(context, Requests));
            o.AddPolicy("strangers", context => PerMinute(context, StrangerRequests));

            static RateLimitPartition<IPAddress> PerMinute(HttpContext context, int requests) => RateLimitPartition.GetFixedWindowLimiter(LinkPort.Network(context.Connection.RemoteIpAddress ?? IPAddress.None), _ => new FixedWindowRateLimiterOptions { PermitLimit = requests, Window = TimeSpan.FromMinutes(1) });
        });

        var app = builder.Build();
        app.UseRateLimiter();
        app.Use(async (context, next) =>
        {
            // Under another name, or from another website, there is nothing.
            var origin = _url.GetLeftPart(UriPartial.Authority);
            if (!string.Equals($"https://{context.Request.Host}", origin, StringComparison.OrdinalIgnoreCase)) context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
            else if (!HttpMethods.IsGet(context.Request.Method) && context.Request.Headers.Origin != origin) context.Response.StatusCode = StatusCodes.Status403Forbidden;
            else
            {
                Dashboard.AddSafetyHeaders(context.Response);
                context.Response.Headers.ContentSecurityPolicy += "; manifest-src 'self'; worker-src 'self'";
                context.Response.Headers.StrictTransportSecurity = "max-age=31536000";
                await next();
            }
        });
        app.UseAuthentication();
        app.UseAuthorization();

        Dashboard.MapFile(app, "/", "index.html", "text/html; charset=utf-8", page => page
            .Replace("</head>", "<link rel=\"manifest\" href=\"/manifest.json\"><meta name=\"theme-color\" content=\"#0b6b57\"></head>", StringComparison.Ordinal)
            .Replace("<body>", "<body class=\"phone\">", StringComparison.Ordinal));
        Dashboard.MapFile(app, "/app.js", "app.js", "text/javascript; charset=utf-8");
        Dashboard.MapFile(app, "/worker.js", "worker.js", "text/javascript; charset=utf-8");
        Dashboard.MapLook(app);
        app.MapGet("/manifest.json", () => TypedResults.Json(new
        {
            id = "/", name = Dashboard.Product, short_name = Dashboard.Product, start_url = "/", scope = "/", display = "standalone", background_color = "#0f1513", theme_color = "#0b6b57",
            icons = new[] { new { src = "/icon.svg", sizes = "any", type = "image/svg+xml", purpose = "any" } },
        }, contentType: "application/manifest+json"));

        if (main.GetService<StatusPages>() is { } pages) StatusPages.Map(app, pages);
        MapSignIn(app.MapGroup("/api/phone").RequireRateLimiting("strangers"));
        var api = app.MapGroup("/api").RequireAuthorization().CheckRights();
        api.MapPost("/logout", async (HttpContext context) => await context.SignOutAsync()).Needs(Role.Viewer).ForClients();
        api.MapGet("/servers", (HttpContext context, IServiceProvider services) => Dashboard.ServersOf(services, Of(context).Name, context)).ForClients();
        var server = api.MapGroup("/servers/{server}");
        Dashboard.MapReading(server);
        MapDecisions(server);
        MapMessages(api);
        return app;
    }

    /// <summary>Unless the settings say so, phones only get in from the network of the hub, also if somebody opens the port on the router, or the hub has
    /// a public IPv6 address.</summary>
    internal static bool MayCall(IPAddress caller, PhoneAccess phone) => phone.Public || !OutsideNetwork.IsPublic(caller);

    private static string AddressOf(HttpContext context) => context.Connection.RemoteIpAddress is { IsIPv4MappedToIPv6: true } mapped ? mapped.MapToIPv4().ToString() : context.Connection.RemoteIpAddress?.ToString() ?? "";

    private Phone Of(HttpContext context) => book.Find(context.User.FindFirstValue(PhoneId)!)!;

    private void MapSignIn(RouteGroupBuilder api)
    {
        api.MapPost("/invited", async Task<IResult> (Code code, HttpContext context) =>
            book.Invited(code.Value ?? "") is { } phone ? TypedResults.Ok(await _keys.AskForNewAsync(phone, context)) : TypedResults.NotFound());
        api.MapPost("/add", async Task<IResult> (Answered answer, HttpContext context) =>
        {
            if (book.Invited(answer.Code ?? "") is not { } phone || !await _keys.AddAsync(phone, answer.Ticket ?? "", answer.Credential ?? "", context)) return TypedResults.NotFound();
            logger.LogWarning("The phone {Phone} was added from {Address}", phone.Name, AddressOf(context));
            Tell("🟠", $"the phone {phone.Name} was added, from {AddressOf(context)}\n\nIf that was not you, run on that server: sudo quibbon remove-device {phone.Name}");
            return await SignInAsync(context, phone);
        });
        // With HttpContext alone, ASP.NET would take this for a handler that writes its answer itself.
        api.MapPost("/ask", async (HttpContext context, IServiceProvider _) => TypedResults.Ok(await _keys.AskAsync("sign in", null, context)));
        api.MapPost("/sign-in", async Task<IResult> (Answered answer, HttpContext context) =>
            await _keys.CheckAsync("sign in", answer.Ticket ?? "", answer.Credential ?? "", context) is { } phone ? await SignedInAsync(context, phone) : TypedResults.Unauthorized());
    }

    private Task<IResult> SignedInAsync(HttpContext context, Phone phone)
    {
        if (context.Connection.RemoteIpAddress is { } address && OutsideNetwork.IsPublic(address))
            Tell("🟢", $"the phone {phone.Name} signed in from the internet, from {AddressOf(context)}\n\nIf that was not you, run on that server: sudo quibbon remove-device {phone.Name}");
        return SignInAsync(context, phone);
    }

    /// <summary>To every channel, so that somebody else on the phone cannot hide it.</summary>
    private void Tell(string circle, string text)
    {
        foreach (var announcer in main.GetServices<IAnnouncer>()) announcer.Announce($"{circle} {Environment.MachineName.ToLowerInvariant()}: {text}");
    }

    private async Task<IResult> SignInAsync(HttpContext context, Phone phone)
    {
        if (PrincipalOf(phone.Id) is not { } user) return TypedResults.Unauthorized();
        await context.SignInAsync(user, new AuthenticationProperties { IsPersistent = true });
        logger.LogInformation("The phone {Phone} signed in from {Address}", phone.Name, AddressOf(context));
        return TypedResults.NoContent();
    }

    /// <summary>The audit logs of the servers name who approved something.</summary>
    private ClaimsPrincipal? PrincipalOf(string id) => book.Look(id) is var (phone, role, by, account)
        ? new(new ClaimsIdentity([new Claim(ClaimTypes.Name, by), new Claim(ClaimTypes.Role, role.ToString()), new Claim(PhoneId, phone.Id), .. account is null ? [] : Reach.ClaimsOf(account)], CookieAuthenticationDefaults.AuthenticationScheme)) : null;

    private void MapDecisions(RouteGroupBuilder server)
    {
        const string Path = "/incidents/{id}/proposals/{proposal}";
        // First the question, which is only good for this one proposal, then the answer with the signature.
        server.MapPost(Path + "/confirm", async Task<IResult> (string server, string id, string proposal, Confirm wanted, HttpContext context, IServiceProvider services) =>
        {
            if (wanted.Kind is not ("approve" or "decline")) return TypedResults.BadRequest();
            if (await ActionOfAsync(services, context.User, server, id, proposal, context.RequestAborted) is not { } action) return TypedResults.Conflict();
            return action == AnyCommandAction.ActionName && wanted.Kind == "approve" ? Forbidden()
                : TypedResults.Ok(await _keys.AskAsync(Purpose(wanted.Kind, server, id, proposal, context), Of(context), context));
        }).Needs(Role.Operator);
        MapDecision("approve", ServerOperation.Approve);
        MapDecision("decline", ServerOperation.Decline);

        void MapDecision(string kind, ServerOperation operation) => server.MapPost($"{Path}/{kind}", async Task<IResult> (string server, string id, string proposal, Answered answer, HttpContext context, IServiceProvider services, IHostApplicationLifetime lifetime) =>
        {
            if (Reach.Find(services, context.User, server) is not { } target) return TypedResults.NotFound();
            if (await _keys.CheckAsync(Purpose(kind, server, id, proposal, context), answer.Ticket ?? "", answer.Credential ?? "", context) is not { } phone || phone.Id != Of(context).Id) return TypedResults.Forbid();
            if (kind == "approve" && await ActionOfAsync(services, context.User, server, id, proposal, context.RequestAborted) is null or AnyCommandAction.ActionName) return Forbidden();
            return Dashboard.Answer(await target.CallAsync(new ServerRequest(operation, id) { Proposal = proposal, By = context.User.Identity!.Name! }, lifetime.ApplicationStopping));
        }).Needs(Rights.For(operation));
    }

    private static string Purpose(string kind, string server, string id, string proposal, HttpContext context) => JsonSerializer.Serialize(new[] { kind, server, id, proposal, context.User.FindFirstValue(PhoneId)! });

    private static IResult Forbidden() => TypedResults.Json(new { message = "A command that the AI wrote cannot be approved on a phone. Read it on a computer first." }, statusCode: StatusCodes.Status403Forbidden);

    /// <summary>The action of a proposal that waits, or null.</summary>
    private static async Task<string?> ActionOfAsync(IServiceProvider services, ClaimsPrincipal user, string server, string id, string proposal, CancellationToken cancellation) =>
        Reach.Find(services, user, server) is { } target ? await Dashboard.ActionOfAsync(target, id, proposal, cancellation) : null;

    private void MapMessages(RouteGroupBuilder api)
    {
        api.MapGet("/push", (HttpContext context) => TypedResults.Ok(new { push.PublicKey, On = book.Receivers.Any(r => r.Phone.Id == Of(context).Id) }));
        api.MapPost("/push", IResult (PushAddress address, HttpContext context) =>
        {
            if (address is not { Endpoint: not null, P256dh: not null, Auth: not null } || !WebPush.IsValid(address)) return TypedResults.BadRequest(new { message = "This browser uses a message service that Quibbon does not know." });
            book.SetPush(Of(context).Id, address);
            return TypedResults.NoContent();
        }).Needs(Role.Viewer);
        api.MapPost("/push/off", (HttpContext context, Test _) =>
        {
            book.SetPush(Of(context).Id, null);
            return TypedResults.NoContent();
        }).Needs(Role.Viewer);
        api.MapPost("/push/test", async Task<IResult> (HttpContext context, Test _) =>
        {
            if (book.Receivers.FirstOrDefault(r => r.Phone.Id == Of(context).Id) is not { Address: { } address }) return TypedResults.Conflict(new { message = "Messages are off." });
            try
            {
                var text = JsonSerializer.Serialize(new PhoneAlerts.PushText("This is a test", "Alerts arrive on this phone.", "/", "test"), IncidentStore.Json);
                return await push.SendAsync(address, text, true, context.RequestAborted) ? TypedResults.NoContent() : TypedResults.Conflict(new { message = "The phone takes no messages any more. Switch them off and on again." });
            }
            catch (IOException e)
            {
                return TypedResults.Conflict(new { message = $"The test was not sent. {e.Message}" });
            }
        }).Needs(Role.Viewer);
    }
}

/// <summary>The certificate of the address for phones. A tool such as certbot renews the files, and the new ones are used without a restart.</summary>
public sealed class PhoneCertificate(PhoneAccess settings, ILogger logger)
{
    private static readonly TimeSpan BetweenLooks = TimeSpan.FromMinutes(1);
    private readonly Lock _lock = new();
    private SslStreamCertificateContext? _current;
    private (DateTime, DateTime) _files;
    private long _looked;
    private string _problem = "";

    /// <returns>Null when there is none that can be used.</returns>
    public SslStreamCertificateContext? Get()
    {
        lock (_lock)
        {
            if (_looked != 0 && TimeProvider.System.GetElapsedTime(_looked) < BetweenLooks) return _current;
            _looked = TimeProvider.System.GetTimestamp();
            try
            {
                var files = (File.GetLastWriteTimeUtc(settings.Certificate), File.GetLastWriteTimeUtc(settings.Key));
                if (_current is not null && files == _files) return _current;
                (_current, _files, _problem) = (Read(settings), files, "");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
            {
                // The old one is better than none. It says so once, not for every caller.
                if (_problem != e.Message) logger.LogError("The certificate for phones cannot be read: {Error}", e.Message);
                _problem = e.Message;
            }

            return _current;
        }
    }

    /// <exception cref="CryptographicException">The files do not fit together, or are no PEM files.</exception>
    internal static SslStreamCertificateContext Read(PhoneAccess settings)
    {
        using var read = X509Certificate2.CreateFromPemFile(settings.Certificate, settings.Key);
        // Windows cannot use a key for TLS that is only in memory.
        var own = X509CertificateLoader.LoadPkcs12(read.Export(X509ContentType.Pkcs12), null);
        var all = new X509Certificate2Collection();
        all.ImportFromPemFile(settings.Certificate);
        return SslStreamCertificateContext.Create(own, all, offline: true);
    }
}
