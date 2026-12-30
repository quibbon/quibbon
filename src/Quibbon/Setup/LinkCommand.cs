using System.Text.Json;
using System.Text.RegularExpressions;

namespace Quibbon.Setup;

/// <summary>
/// Adds this server to those of its owner, with the link in the command from the approval page. It tells the page for clients only the id of this server and those
/// of the passkeys that it trusts, which are no secrets. Whom this server trusts is not decided here.
/// </summary>
public static partial class LinkCommand
{
    private sealed record Answer(string? Name, string? Message);

    /// <param name="link">Such as <c>https://app.example.com/#server/CODE</c>.</param>
    /// <param name="owners">The ids of the passkeys that this server trusts. The page adds it only to the client that one of them belongs to.</param>
    /// <returns>The exit code.</returns>
    public static async Task<int> RunAsync(string link, string id, IReadOnlyList<string> owners, HttpClient http, TextWriter output, TextWriter errors, CancellationToken cancellation)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var page) || page.Scheme != Uri.UriSchemeHttps || Code().Match(page.Fragment) is not { Success: true } code)
        {
            await errors.WriteLineAsync("This is not the link of a command from the approval page.");
            return 2;
        }

        var origin = page.GetLeftPart(UriPartial.Authority);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{origin}/api/client/server") { Content = JsonContent.Create(new { code = code.Groups[1].Value, id, owners }) };
            // The page takes nothing that another website could send.
            request.Headers.Add("Origin", origin);
            using var response = await http.SendAsync(request, cancellation);
            var answer = response.Content.Headers.ContentType?.MediaType == "application/json" ? await response.Content.ReadFromJsonAsync<Answer>(cancellation) : null;
            if (response.IsSuccessStatusCode)
            {
                await output.WriteLineAsync($"This server is added as {Text.OneLine(answer?.Name ?? "", 60)}. It calls {page.Host} itself, so no port has to be open. Go back to the page now.");
                return 0;
            }

            await errors.WriteLineAsync($"This server was not added. {(answer?.Message is { Length: > 0 } why ? Text.OneLine(why, 300) : $"{page.Host} answered with {(int)response.StatusCode}. Try again in a minute.")}");
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException && !cancellation.IsCancellationRequested)
        {
            await errors.WriteLineAsync($"This server was not added, because {page.Host} could not be reached: {Text.OneLine(e.Message, 300)} Run the same command again.");
        }

        return 2;
    }

    [GeneratedRegex(@"\A#server/([0-9a-f]{32})\z")]
    private static partial Regex Code();
}
