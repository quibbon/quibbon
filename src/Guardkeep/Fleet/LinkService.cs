namespace Guardkeep.Fleet;

/// <summary>Whoever expects calls from certain ids.</summary>
public interface ICallee
{
    bool Expects(string id);

    /// <summary>Uses the connection until it ends.</summary>
    Task AnswerAsync(Link link, CancellationToken cancellation);
}

/// <summary>
/// The one port on which this Guardkeep waits for others: its hub, servers of this hub, and PCs that may open the dashboard. The proven id
/// decides who gets the connection, so each key opens one thing only.
/// </summary>
public sealed class LinkService(Settings settings, Identity me, IEnumerable<ICallee> callees, ILogger<LinkService> logger) : BackgroundService
{
    private readonly IReadOnlyList<ICallee> _callees = [.. callees];

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        new LinkPort(settings.Port, me, id => For(id) is not null, (link, cancellation) => For(link.PeerId)?.AnswerAsync(link, cancellation) ?? Task.CompletedTask, logger).RunAsync(stoppingToken);

    private ICallee? For(string id) => _callees.FirstOrDefault(c => c.Expects(id));
}
