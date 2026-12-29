using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Quibbon.Accounts;
using Quibbon.Fleet;

namespace Quibbon.Entrances;

/// <param name="Name">Keeps the sign-ins of one entrance from being good at another.</param>
/// <param name="Who">Who comes in here, for the log.</param>
/// <param name="KeyFolder">Below the data, for the keys that protect the sign-ins.</param>
/// <param name="SignInLasts">Not longer because it is used: a stolen one ends too.</param>
/// <param name="Requests">Of one network in a minute. Several people can share an address, for example in an office or a mobile network.</param>
/// <param name="Connections">Of one network at the same time.</param>
/// <param name="NewConnections">Of one network in a minute.</param>
public sealed record EntranceKind(string Name, string Who, string KeyFolder, TimeSpan SignInLasts, int Requests = 600, int Connections = 30, int NewConnections = 120);

/// <summary>
/// A web server of its own for people who come over a network, next to the dashboard and on an https address of its own. It has the protection that
/// such a port needs. What can be done there, and how somebody signs in, is up to each entrance.
/// </summary>
public abstract class Entrance(Settings settings, EntranceAccess access, EntranceKind kind, string dataPath, IServiceProvider main, TimeProvider clock, ILogger logger) : IHostedService, IAsyncDisposable
{
    private const int MaxBody = 64 * 1024;
    private const int StrangerRequests = 30;

    /// <summary>The limit for routes that need no sign-in.</summary>
    protected const string Strangers = "strangers";

    private readonly EntranceCertificate _certificate = new(access, kind.Who, logger);
    private readonly CallerLimit _callers = new(clock, kind.Connections, kind.NewConnections);
    private WebApplication? _app;

    protected Uri Url { get; } = new(access.Url);

    protected Settings Settings => settings;

    /// <summary>The services of the main program.</summary>
    protected IServiceProvider Main => main;

    protected ILogger Logger => logger;

    /// <summary>The routes of the running entrance.</summary>
    internal IServiceProvider Services => _app!.Services;

    /// <summary>Asked before anything is read from a connection.</summary>
    protected abstract bool Lets(IPAddress caller);

    /// <summary>Who a sign-in belongs to now, or null when it is not good any more. It is asked for each request.</summary>
    protected abstract ClaimsPrincipal? Current(ClaimsPrincipal user);

    protected abstract void Map(WebApplication app);

    /// <summary>What the browser may load besides what the dashboard needs.</summary>
    protected virtual string MorePolicy => "";

    protected virtual void AddTo(IServiceCollection services)
    {
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _app = Create();
        try
        {
            await _app.StartAsync(cancellationToken);
            logger.LogInformation("The dashboard is open for {Who} at {Url}, {From}", kind.Who, Url, Lets(IPAddress.Parse("1.1.1.1")) ? "also from the internet" : "from the network of this server");
            _certificate.Get();
        }
        catch (Exception e) when (e is IOException or SocketException)
        {
            // The rest of Quibbon goes on without it.
            logger.LogError("The dashboard is not open for {Who}, because port {Port} cannot be used: {Error}{Hint}", kind.Who, access.Port, e.Message,
                e is SocketException { SocketErrorCode: SocketError.AccessDenied } && OperatingSystem.IsLinux() ? ". Run this, so that systemd opens it: sudo quibbon restart" : "");
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_app is not null) await _app.StopAsync(cancellationToken);
    }

    public virtual async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        if (_app is not null) await _app.DisposeAsync();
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
            // On 127.0.0.1 and ::1, if there are both.
            if (access.LocalPort is { } local) o.ListenLocalhost(local, Answer);
            else if (LinkPort.OnlyThisComputer) o.Listen(IPAddress.Loopback, Url.Port, Answer);
            else if (EntrancePort.Passed(Url.Port) is { } opened) o.ListenHandle(opened, Answer);
            else o.ListenAnyIP(Url.Port, Answer);

            void Answer(ListenOptions l)
            {
                // From here on, the caller is the one the web server names. Without this setting, nobody can name one.
                if (access.LocalPort is not null) l.Use(next => async connection =>
                {
                    if (await ProxyHeader.TakeAsync(connection)) await next(connection);
                });
                // Before anything else is read.
                l.Use(next => connection => connection.RemoteEndPoint is IPEndPoint { Address: var address } && Lets(address) ? _callers.ServeAsync(address, () => next(connection)) : Task.CompletedTask);
                l.UseHttps(new TlsHandshakeCallbackOptions
                {
                    HandshakeTimeout = TimeSpan.FromSeconds(5),
                    // Who does not know the name learns nothing here, not even the certificate. Scanners try addresses.
                    OnConnection = call => string.Equals(call.ClientHelloInfo.ServerName, Url.IdnHost, StringComparison.OrdinalIgnoreCase) && _certificate.Get() is { } certificate
                        ? ValueTask.FromResult(new SslServerAuthenticationOptions { ServerCertificateContext = certificate })
                        : throw new AuthenticationException("There is no certificate for this name."),
                });
            }
        });

        var services = builder.Services;
        // What the shared requests need. They stay the property of the main program.
        if (main.GetService<ClientBook>() is { } clients) services.AddSingleton(clients);
        if (main.GetService<ClientUse>() is { } use) services.AddSingleton(use);
        if (main.GetService<ClientLog>() is { } log) services.AddSingleton(log);
        services.AddSingleton(settings).AddSingleton(main.GetRequiredService<LocalServer>());
        if (main.GetService<Hub>() is { } hub)
            services.AddSingleton(hub).AddSingleton(main.GetRequiredService<FleetLead>()).AddSingleton(main.GetRequiredService<Rollout>()).AddSingleton(main.GetRequiredService<HubSettings>()).AddSingleton(main.GetRequiredService<Identity>());
        AddTo(services);
        services.AddDataProtection().SetApplicationName(kind.Name).PersistKeysToFileSystem(Directory.CreateDirectory(Path.Combine(dataPath, kind.KeyFolder)));
        services.AddSingleton(clock);
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
        {
            o.Cookie.Name = $"__Host-{kind.Name}";
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.ExpireTimeSpan = kind.SignInLasts;
            o.SlidingExpiration = false;
            o.Events.OnRedirectToLogin = context =>
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            };
            o.Events.OnValidatePrincipal = context =>
            {
                // Who was removed is out at once, whatever the cookie says, and the role is the one of now.
                if (Current(context.Principal!) is not { } current) context.RejectPrincipal();
                else context.ReplacePrincipal(current);
                return Task.CompletedTask;
            };
        });
        services.AddAuthorization();
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, IPAddress>(context => PerMinute(context, kind.Requests));
            o.AddPolicy(Strangers, context => PerMinute(context, StrangerRequests));

            static RateLimitPartition<IPAddress> PerMinute(HttpContext context, int requests) => RateLimitPartition.GetFixedWindowLimiter(LinkPort.Network(context.Connection.RemoteIpAddress ?? IPAddress.None), _ => new FixedWindowRateLimiterOptions { PermitLimit = requests, Window = TimeSpan.FromMinutes(1) });
        });

        var app = builder.Build();
        app.UseRateLimiter();
        app.Use(async (context, next) =>
        {
            // Under another name, or from another website, there is nothing.
            var origin = Url.GetLeftPart(UriPartial.Authority);
            if (!string.Equals($"https://{context.Request.Host}", origin, StringComparison.OrdinalIgnoreCase)) context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
            else if (!HttpMethods.IsGet(context.Request.Method) && context.Request.Headers.Origin != origin) context.Response.StatusCode = StatusCodes.Status403Forbidden;
            else
            {
                Dashboard.AddSafetyHeaders(context.Response);
                context.Response.Headers.ContentSecurityPolicy += MorePolicy;
                context.Response.Headers.StrictTransportSecurity = "max-age=31536000";
                await next();
            }
        });
        app.UseAuthentication();
        app.UseAuthorization();
        Map(app);
        return app;
    }

    /// <summary>The page of the dashboard, which looks different at each entrance.</summary>
    /// <param name="name">Tells the page where it is.</param>
    protected static void MapPage(WebApplication app, string name, string head = "")
    {
        Dashboard.MapFile(app, "/", "index.html", "text/html; charset=utf-8", page => page
            .Replace("</head>", $"{head}</head>", StringComparison.Ordinal)
            .Replace("<body>", $"<body class=\"{name}\">", StringComparison.Ordinal));
        Dashboard.MapFile(app, "/app.js", "app.js", "text/javascript; charset=utf-8");
        Dashboard.MapLook(app);
    }

    /// <summary>For <see cref="MapPage"/>, when the page can be on a home screen and shows alerts while it is closed.</summary>
    protected const string InstallableHead = "<link rel=\"manifest\" href=\"/manifest.json\"><meta name=\"theme-color\" content=\"#0b6b57\">";

    /// <summary>For <see cref="MorePolicy"/>.</summary>
    protected const string InstallablePolicy = "; manifest-src 'self'; worker-src 'self'";

    protected static void MapInstallable(WebApplication app)
    {
        Dashboard.MapFile(app, "/worker.js", "worker.js", "text/javascript; charset=utf-8");
        app.MapGet("/manifest.json", () => TypedResults.Json(new
        {
            id = "/", name = Dashboard.Product, short_name = Dashboard.Product, start_url = "/", scope = "/", display = "standalone", background_color = "#0f1513", theme_color = "#0b6b57",
            icons = new[] { new { src = "/icon.svg", sizes = "any", type = "image/svg+xml", purpose = "any" } },
        }, contentType: "application/manifest+json"));
    }

    protected static ClaimsPrincipal PrincipalOf(string by, Role role, params IEnumerable<Claim> more) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, by), new Claim(ClaimTypes.Role, role.ToString()), .. more], CookieAuthenticationDefaults.AuthenticationScheme));

    protected static Task SignInAsync(HttpContext context, ClaimsPrincipal user) => context.SignInAsync(user, new AuthenticationProperties { IsPersistent = true });

    protected static string AddressOf(HttpContext context) => context.Connection.RemoteIpAddress is { IsIPv4MappedToIPv6: true } mapped ? mapped.MapToIPv4().ToString() : context.Connection.RemoteIpAddress?.ToString() ?? "";

    /// <summary>To every channel, so that somebody else who got in cannot hide it.</summary>
    protected void Tell(string circle, string text)
    {
        foreach (var announcer in main.GetServices<IAnnouncer>()) announcer.Announce($"{circle} {Environment.MachineName.ToLowerInvariant()}: {text}");
    }
}
