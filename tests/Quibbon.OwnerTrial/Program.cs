using System.Buffers.Text;
using System.Collections.Concurrent;
using Quibbon.Owners;

// A trial of the approval page with real devices, on this computer only: one address plays the hub and the server of a customer, the other one is the
// approval page. It can also play a hub that somebody took over. It changes nothing.
//   dotnet run --project tests/Quibbon.OwnerTrial [port of the hub] [port of the approval page]
// For a phone, it needs real names with https, which a web server in front provides (Dockerfile):
//   Quibbon.OwnerTrial https://trial.example.com https://approve.example.com example.com
var isPublic = args.Length == 3;
var (hub, page) = isPublic ? (args[0], args[1]) : ($"http://localhost:{(args.Length > 0 ? args[0] : "5601")}", $"http://localhost:{(args.Length > 1 ? args[1] : "5602")}");
var (domain, pageHost) = (isPublic ? args[2] : "localhost", new Uri(page).Authority);
const int MostOwners = 50;

var builder = WebApplication.CreateSlimBuilder();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 64 * 1024);
var app = builder.Build();
foreach (var url in isPublic ? ["http://0.0.0.0:8080"] : new[] { hub, page }) app.Urls.Add(url);

var owners = new ConcurrentDictionary<string, OwnerKey>();
var check = new OwnerCheck(new Uri(page), domain, () => [.. owners.Values], TimeProvider.System);
Statement Real(string number, string choice) => new(new string('a', 64), "shop", number, "incident-1/proposal-1", choice, "Restart the service nginx.");

app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (context.Request.Host.Value != pageHost)
    {
        await next(context);
        return;
    }

    // What the web server in front of the real page has to send too.
    context.Response.Headers["Content-Security-Policy"] = "frame-ancestors 'none'";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    var name = context.Request.Path.Value is "/" or null ? "index.html" : context.Request.Path.Value[1..];
    if (name == "settings.js")
    {
        context.Response.ContentType = "text/javascript";
        await context.Response.WriteAsync($"export const settings = {{ domain: '{domain}', app: '{hub}', hub: '{(isPublic ? "" : new string('b', 64))}' }};");
        return;
    }

    await SendAsync(context, $"approve/{name}");
});
app.MapGet("/", context => SendAsync(context, "app.html"));
app.MapGet("/page", () => new { Page = page, Domain = domain });
// In place of the command that root runs on the server.
app.MapPost("/trust", (Line line) => OwnerKey.Parse(line.Value) is { } owner && owners.Count < MostOwners ? Results.Ok(owners[owner.Id] = owner) : Results.BadRequest());
app.MapGet("/fix", (string choice) => Real(check.Ask(), choice) is var real ? Results.Json(new { real.Server, real.Machine, real.Number, real.Subject, real.Choice, real.Text, Keys = owners.Keys, Challenge = Base64Url.EncodeToString(real.Challenge()) }) : null);
app.MapPost("/check", (Answer answer) =>
{
    var statement = Real(answer.Number, answer.Choice);
    var result = check.Check(statement, new OwnerSignature(answer.Id, answer.ClientData, answer.AuthenticatorData, answer.Signature));
    return result.Owner is { } owner ? $"Accepted: {owner.Name} chose to {answer.Choice} \"{statement.Text}\"" : $"Refused: {result.Problem}";
});

await app.StartAsync();
Console.WriteLine($"Open {hub}");
await app.WaitForShutdownAsync();

static async Task SendAsync(HttpContext context, string name)
{
    await using var file = typeof(Answer).Assembly.GetManifestResourceStream(name);
    if (file is null)
    {
        context.Response.StatusCode = 404;
        return;
    }

    context.Response.ContentType = Path.GetExtension(name) switch { ".js" => "text/javascript", ".css" => "text/css", _ => "text/html; charset=utf-8" };
    await file.CopyToAsync(context.Response.Body);
}

internal sealed record Line(string Value);

internal sealed record Answer(string Number, string Choice, string? Id, string? ClientData, string? AuthenticatorData, string? Signature);
