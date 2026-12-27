using Guardkeep.Incidents;
using Guardkeep.Llm;

namespace Guardkeep.Tests;

public class TokenBookTests
{
    private readonly FakeClock _clock = new() { Now = new DateTimeOffset(2026, 12, 27, 12, 2, 0, TimeSpan.Zero) };
    private TempFolder _folder = null!;

    [SetUp]
    public void SetUp() => _folder = new TempFolder();

    [TearDown]
    public void TearDown() => _folder.Dispose();

    private TokenBook Open(params Incident[] earlier) => new(Path.Combine(_folder.Path, "tokens.json"), _clock, () => earlier);

    [Test]
    public void The_use_is_counted_for_each_span_and_kept()
    {
        var start = _clock.Now;
        var book = Open();
        book.Add(new TokenCount(1, 100, 10));
        _clock.Now = start.AddDays(40);
        book.Add(new TokenCount(1, 200, 20));
        _clock.Now = _clock.Now.AddDays(10);
        book.Add(new TokenCount(1, 300, 30));
        _clock.Now = _clock.Now.AddDays(3);
        book.Add(new TokenCount(1, 400, 40));
        _clock.Now = _clock.Now.AddMinutes(90);
        book.Add(new TokenCount(1, 500, 50, IsEstimated: true));
        _clock.Now = _clock.Now.AddMinutes(20);

        var totals = Open().Totals;
        Assert.That(new[] { totals.LastHour, totals.Today, totals.Week, totals.Month, totals.Total }.Select(t => t.Input), Is.EqualTo(new long[] { 500, 900, 1200, 1400, 1500 }), "after a restart");
        Assert.That((totals.Total.Answers, totals.Total.Output, totals.Total.IsEstimated, totals.Since), Is.EqualTo((5, 150L, true, start)));

        _clock.Now = _clock.Now.AddHours(3);
        Assert.That(book.Totals.LastHour.Input, Is.Zero);
    }

    [Test]
    public void It_begins_with_what_the_incidents_know_and_counts_that_once()
    {
        var old = new Incident("a", "cpu", "CPU", _clock.Now.AddDays(-2), "x") { Tokens = new TokenCount(3, 1000, 50) };
        Open(old).Add(new TokenCount(1, 10, 1));
        var totals = Open(old).Totals;
        Assert.That((totals.Total.Input, totals.Today.Input, totals.Week.Input, totals.Since), Is.EqualTo((1010L, 10L, 1010L, old.OpenedAt)));
    }
}
