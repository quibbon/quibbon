using System.Net;

namespace Quibbon;

/// <summary>Keeps other websites, which are open in the same browser, away from the dashboard.</summary>
public static class OwnPagesOnly
{
    public static void Use(IApplicationBuilder app, DashboardSettings settings) => app.Use(async (context, next) =>
    {
        // These two are for others, and a key in the address is all they need.
        var isPublic = context.Request.Path.StartsWithSegments("/status") || context.Request.Path.StartsWithSegments("/job");
        if (!isPublic && !IsKnown(context.Request.Host.Host, settings))
        {
            context.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
            await context.Response.WriteAsync($"This dashboard does not answer to the name {Text.OneLine(context.Request.Host.Host, 100)}. If the name is yours, add it to dashboard.hosts in the settings of Quibbon.");
        }
        else if (!isPublic && !IsFromHere(context.Request)) context.Response.StatusCode = StatusCodes.Status403Forbidden;
        else await next();
    });

    /// <summary>
    /// Somebody can let their own domain lead to 127.0.0.1, and then their page may talk to this one. That needs a name with a dot. Names without one are
    /// what a server is called in the viewer.
    /// </summary>
    internal static bool IsKnown(string host, DashboardSettings settings) =>
        !host.Contains('.', StringComparison.Ordinal) || IPAddress.TryParse(host, out _) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
        || Uri.TryCreate(settings.Url, UriKind.Absolute, out var own) && host.Equals(own.Host, StringComparison.OrdinalIgnoreCase)
        || settings.Hosts.Contains(host, StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a page of this dashboard asks, or no page at all. The browser says so, and a page cannot change it.</summary>
    internal static bool IsFromHere(HttpRequest request)
    {
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) return true;
        // It also holds behind a proxy, which may change the name.
        if (request.Headers["Sec-Fetch-Site"].ToString() is { Length: > 0 } site) return site is "same-origin" or "none";
        if (request.Headers.Origin.ToString() is not { Length: > 0 } origin) return true;
        // The viewer opens the server "home" as home.localhost.
        return Uri.TryCreate(origin, UriKind.Absolute, out var from) && (from.Authority.Equals(request.Host.Value, StringComparison.OrdinalIgnoreCase) || from.Host.Equals($"{request.Host.Host}.localhost", StringComparison.OrdinalIgnoreCase));
    }
}
