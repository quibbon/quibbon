using System.Globalization;
using System.Text.RegularExpressions;
using Guardkeep.Actions;
using Guardkeep.Attacks;
using Guardkeep.Platform;

namespace Guardkeep.Watches;

/// <summary>How many requests a web server could not answer. The website itself may still look fine when only some of its pages fail.</summary>
public sealed class WebErrorsWatch(NamedPath log, WebErrorSettings settings, LogReader logs, TimeProvider clock) : IWatch
{
    private bool _isWebLog;

    public string Id => $"web-errors:{log.Name}";

    /// <summary>Most logs are not those of a web server, but one that is empty now may turn out to be.</summary>
    public TimeSpan Every => _isWebLog ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(15);

    public async Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        try
        {
            var requests = (await logs.ReadAsync(log.Path, cancellation)).Select(l => WebLog.Read(l, TimeZoneInfo.Utc)).OfType<Request>().Where(r => !r.Refused).ToList();
            _isWebLog |= requests.Count > 0;
            return _isWebLog ? Judge(requests, clock.GetUtcNow()) : new WatchReading([], []);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ProcessFailedException(e.Message);
        }
    }

    internal WatchReading Judge(IReadOnlyList<Request> all, DateTimeOffset now)
    {
        var requests = all.Where(r => (now - r.At).TotalMinutes <= settings.Minutes).ToList();
        var failed = requests.Where(r => r.Status >= 500).ToList();
        var line = string.Create(CultureInfo.InvariantCulture, $"{log.Name}: {failed.Count} of {requests.Count} requests failed in the last {settings.Minutes:0.#} minutes");
        if (failed.Count < settings.AtLeast || 100.0 * failed.Count / requests.Count <= settings.Percent) return new WatchReading([], [line]);

        // Without what follows the question mark, which may hold secrets and makes every address a different one.
        var pages = failed.GroupBy(r => (r.Status, Path: Text.OneLine(r.Path.Split('?')[0], 100))).OrderByDescending(g => g.Count()).Take(5).Select(g => $"{g.Count()} times {g.Key.Status} for {g.Key.Path}");
        return new WatchReading([new Finding("", $"{log.Name}: many requests fail", $"{line}:\n{string.Join('\n', pages)}")], [line]);
    }
}

/// <summary>
/// Finds a mistake in the configuration of a web server while it still runs with the old one. Otherwise it shows at the next restart,
/// which may be in the middle of the night.
/// </summary>
public sealed class WebConfigurationWatch(string service, ServiceReloader reloader) : IWatch
{
    public string Id => $"configuration:{ServiceNames.Plain(service)}";
    public TimeSpan Every => TimeSpan.FromMinutes(10);

    public async Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        var name = ServiceNames.Plain(service);
        var result = await reloader.TryAsync(service, cancellation);
        return result.ExitCode switch
        {
            0 => new WatchReading([], [$"Configuration of {name}: no mistakes"]),
            // The container only sounds like a web server, and does not have the program.
            126 or 127 => new WatchReading([], []),
            _ => new WatchReading([new Finding("", $"The configuration of {name} has mistakes", $"It would not start again with it. It says:\n{Text.Truncate(result.Combined, 800)}")], []),
        };
    }
}

/// <summary>One number from a page that an application publishes about itself: the status page of a web server, or values for Prometheus.</summary>
public sealed partial class ValueWatch(ValueSettings value, HttpClient http) : IWatch
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    public string Id => $"value:{value.Name}";
    public TimeSpan Every => TimeSpan.FromMinutes(1);

    [GeneratedRegex(@"^\s*[:=]?\s*(?<number>[+-]?\d+(\.\d+)?([eE][+-]?\d+)?)(?![\w.])")]
    private static partial Regex Number();

    public async Task<WatchReading> ReadAsync(CancellationToken cancellation)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(Timeout);
        try
        {
            using var answer = await http.GetAsync(value.Url, limit.Token);
            if (!answer.IsSuccessStatusCode) throw new ProcessFailedException($"{value.Url} answered with status {(int)answer.StatusCode}.");
            return Judge(await answer.Content.ReadAsStringAsync(limit.Token));
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new ProcessFailedException($"{value.Url} did not answer in time.");
        }
        catch (HttpRequestException e)
        {
            throw new ProcessFailedException($"{value.Url}: {e.Message}");
        }
    }

    /// <exception cref="ProcessFailedException">The page does not have the number.</exception>
    internal WatchReading Judge(string page)
    {
        var number = Find(page, value.Find);
        var unit = value.Unit.Length > 0 ? $" {value.Unit}" : "";
        if (value.Of.Length > 0) (number, unit) = (Find(page, value.Of) is var all && all > 0 ? 100 * number / all : 0, "%");

        var line = string.Create(CultureInfo.InvariantCulture, $"{value.Name}: {number:0.##}{unit}");
        var (isHigh, isLow) = (number > value.Above, number < value.Below);
        return new WatchReading(isHigh || isLow
            ? [new Finding("", $"{value.Name} is too {(isHigh ? "high" : "low")}", string.Create(CultureInfo.InvariantCulture, $"{line}; the limit is {(isHigh ? value.Above : value.Below):0.##}{unit}{(value.Minutes > 0 ? $" for {value.Minutes:0.#} min" : "")}."), value.Minutes)] : [], [line]);
    }

    /// <summary>The number after this text, at the start of a line. Prometheus may give one value for each label; then it is their sum.</summary>
    private static double Find(string page, string text)
    {
        var numbers = new List<double>();
        foreach (var line in page.Split('\n').Where(l => l.StartsWith(text, StringComparison.Ordinal)))
        {
            var rest = line.AsSpan(text.Length);
            if ((rest.StartsWith("{") || text.Contains('{') && !text.EndsWith('}')) && rest.LastIndexOf('}') is >= 0 and var end) rest = rest[(end + 1)..];
            // Otherwise it is the start of a longer name.
            else if (rest.Length > 0 && (char.IsAsciiLetterOrDigit(rest[0]) || rest[0] == '_') && !text.EndsWith(' ') && !text.EndsWith(':')) continue;
            if (Number().Match(rest.ToString()) is { Success: true } match) numbers.Add(double.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture));
        }

        return numbers.Count > 0 ? numbers.Sum() : throw new ProcessFailedException($"The page has no line that starts with '{text}' and goes on with a number.");
    }
}
