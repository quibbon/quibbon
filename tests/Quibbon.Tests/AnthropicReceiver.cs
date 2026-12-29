using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace Quibbon.Tests;

/// <summary>Stands in for the API of Anthropic. Nothing leaves this computer.</summary>
internal sealed class AnthropicReceiver : HttpMessageHandler
{
    public const string Good = """{"content":[{"type":"text","text":"{}"}],"stop_reason":"end_turn","usage":{"input_tokens":10,"output_tokens":2}}""";

    public ConcurrentQueue<(string Address, string Key, string Body)> Asked { get; } = new();
    public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
    public string Answer { get; set; } = Good;
    public Exception? Failure { get; set; }

    /// <summary>Looks like a key, and is none.</summary>
    public static string Key(char c) => $"sk-ant-api03-{new string(c, 40)}";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Asked.Enqueue((request.RequestUri!.ToString(), request.Headers.GetValues("x-api-key").Single(), await request.Content!.ReadAsStringAsync(cancellationToken)));
        return Failure is null ? new HttpResponseMessage(Status) { Content = new StringContent(Answer, Encoding.UTF8, "application/json") } : throw Failure;
    }
}
