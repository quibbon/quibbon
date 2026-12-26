using Guardkeep.Fleet;
using Microsoft.Extensions.Logging.Abstractions;

namespace Guardkeep.Tests;

public class StatusPagesTests
{
    private readonly FakeClock _clock = new();
    private readonly Dictionary<(string, string), bool?> _sites = [];
    private TempFolder _folder = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = new TempFolder();
        _sites.Clear();
        _sites[("web1", "shop-intern")] = true;
        _sites[("web2", "mail")] = true;
    }

    [TearDown]
    public void TearDown() => _folder.Dispose();

    private StatusPages New() => new(Path.Combine(_folder.Path, "status.json"), (server, site) => _sites.GetValueOrDefault((server, site)), () => _sites.Keys, _clock, NullLogger<StatusPages>.Instance);

    private void Look(StatusPages pages, int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            pages.Look();
            _clock.Now += TimeSpan.FromMinutes(1);
        }
    }

    [Test]
    public void Visitors_see_what_the_owner_wrote_and_nothing_else()
    {
        using var pages = New();
        var id = pages.Put("", "Rossi & <b>Sons</b>", "Work tonight\n<script>x</script>", [new("web1", "shop-intern", "The shop"), new("web2", "mail", "Mail")]);
        Look(pages, 2);

        var html = pages.Write(id)!;

        Assert.That(id, Has.Length.EqualTo(32));
        Assert.That(html, Does.Contain("<h1>Rossi &amp; &lt;b&gt;Sons&lt;/b&gt;</h1>").And.Contain("&lt;script&gt;").And.Contain("Everything works").And.Contain("<b>The shop</b>").And.Contain("Worked 100% of the time in the last day"));
        Assert.That(html, Does.Not.Contain("web1").And.Not.Contain("shop-intern").And.Not.Contain("<script"));
        Assert.That((pages.Write("other"), pages.Write("")), Is.EqualTo(((string?)null, (string?)null)));
    }

    [Test]
    public void One_failed_visit_is_no_outage_but_it_counts()
    {
        using var pages = New();
        var id = pages.Put("", "Status", "", [new("web1", "shop-intern", "Shop"), new("web2", "mail", "Mail")]);
        Look(pages, 98);
        _sites[("web1", "shop-intern")] = false;
        Look(pages);
        Assert.That(pages.Write(id), Does.Contain("Everything works").And.Contain("98.98%"));
        Look(pages);
        Assert.That(pages.Write(id), Does.Contain("1 of 2 do not work").And.Contain("Does not work").And.Contain("Worked 98.00% of the time"));

        // Not known is neither good nor bad, and it does not change the numbers.
        _sites[("web1", "shop-intern")] = null;
        Look(pages, 5);
        Assert.That(pages.Write(id), Does.Contain("not known at the moment").And.Contain("Worked 98.00% of the time"));
    }

    [Test]
    public void The_days_survive_a_restart_and_end_after_thirty()
    {
        string id;
        using (var pages = New())
        {
            id = pages.Put("", "Status", "", [new("web1", "shop-intern", "Shop")]);
            for (var day = 0; day < 40; day++)
            {
                Look(pages);
                _clock.Now += TimeSpan.FromDays(1) - TimeSpan.FromMinutes(1);
            }
        }

        using var again = New();
        Assert.That(again.Write(id), Does.Contain("in the last 30 days"));
        Look(again);
        Assert.That(again.Write(id), Does.Contain("in the last 30 days").And.Contain("Everything works"));
    }

    [Test]
    public void A_page_is_changed_under_the_same_address_and_ends_when_it_is_removed()
    {
        using var pages = New();
        var id = pages.Put("", "One", "", [new("web1", "shop-intern", "Shop")]);
        // The website is gone from the server, but it can stay on the page.
        _sites.Remove(("web1", "shop-intern"));
        Assert.That(pages.Put(id, "Two", "", [new("web1", "shop-intern", "Shop"), new("web2", "mail", "Mail")]), Is.EqualTo(id));
        Assert.That(pages.Write(id), Does.Contain("<h1>Two</h1>").And.Contain("Mail"));

        Assert.That((pages.Remove(id), pages.Remove(id), pages.Write(id)), Is.EqualTo((true, false, (string?)null)));
        Assert.That(() => pages.Put(id, "Three", "", [new("web2", "mail", "Mail")]), Throws.TypeOf<RejectedException>());
    }

    [Test]
    public void What_is_missing_or_not_known_is_refused()
    {
        using var pages = New();
        Assert.That(() => pages.Put("", " ", "", [new("web2", "mail", "Mail")]), Throws.TypeOf<RejectedException>().With.Message.Contains("title"));
        Assert.That(() => pages.Put("", "One", "", []), Throws.TypeOf<RejectedException>().With.Message.Contains("Choose"));
        Assert.That(() => pages.Put("", "One", "", null), Throws.TypeOf<RejectedException>());
        Assert.That(() => pages.Put("", "One", "", [null]), Throws.TypeOf<RejectedException>());
        Assert.That(() => pages.Put("", "One", "", [new("web2", "mail", "")]), Throws.TypeOf<RejectedException>().With.Message.Contains("visitors"));
        Assert.That(() => pages.Put("", "One", "", [new("web9", "mail", "Mail")]), Throws.TypeOf<RejectedException>().With.Message.Contains("no website"));
        Assert.That(pages.Pages, Is.Empty);
    }

    [TestCase(10, 10, "100%"), TestCase(100000, 99999, "99.99%"), TestCase(3, 0, "0.00%")]
    public void It_is_only_100_percent_when_nothing_went_wrong(int checks, int up, string expected) => Assert.That(StatusPages.Percent(checks, up), Is.EqualTo(expected));
}
