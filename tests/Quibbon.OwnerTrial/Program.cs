using System.Buffers.Text;
using System.Collections.Concurrent;
using Quibbon.Owners;

// A trial of the approval page with real devices, on this computer only: one address plays the hub and the server of a customer, the other one is the
// approval page. It can also play a hub that somebody took over. It changes nothing.
//   dotnet run --project tests/Quibbon.OwnerTrial [port of the hub] [port of the approval page]
var (hubPort, pagePort) = (args.Length > 0 ? args[0] : "5601", args.Length > 1 ? args[1] : "5602");
var (hub, page) = ($"http://localhost:{hubPort}", $"http://localhost:{pagePort}");

var builder = WebApplication.CreateSlimBuilder();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var app = builder.Build();
app.Urls.Add(hub);
app.Urls.Add(page);

var owners = new ConcurrentDictionary<string, OwnerKey>();
var check = new OwnerCheck(new Uri(page), "localhost", () => [.. owners.Values], TimeProvider.System);
Statement Real(string number, string choice) => new(new string('a', 64), "shop", number, "incident-1/proposal-1", choice, "Restart the service nginx.");

app.Use(async (context, next) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (context.Request.Host.Port?.ToString(System.Globalization.CultureInfo.InvariantCulture) != pagePort)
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
        await context.Response.WriteAsync($"export const settings = {{ domain: 'localhost', app: '{hub}' }};");
        return;
    }

    await SendAsync(context, $"approve/{name}");
});
app.MapGet("/", context => SendAsync(context, "app.html"));
app.MapGet("/page", () => page);
// In place of the command that root runs on the server.
app.MapPost("/trust", (Line line) => OwnerKey.Parse(line.Value) is { } owner ? Results.Ok(owners[owner.Id] = owner) : Results.BadRequest());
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
