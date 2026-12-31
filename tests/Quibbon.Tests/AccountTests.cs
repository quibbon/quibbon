using Quibbon.Accounts;
using Quibbon.Fleet;

namespace Quibbon.Tests;

public class AccountTests
{
    private const string Good = "seven green bicycles", Other = "eight small teapots";

    private readonly FakeClock _clock = new();
    private TempFolder _folder = null!;
    private AccountBook _book = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = new TempFolder();
        _clock.Now = new DateTimeOffset(2026, 12, 27, 8, 0, 0, TimeSpan.Zero);
        _book = Open();
    }

    [TearDown]
    public void TearDown()
    {
        _book.Dispose();
        _folder.Dispose();
    }

    private string FilePath => Path.Combine(_folder.Path, "accounts.json");

    private AccountBook Open() => new(FilePath, _clock);

    private Task<Account?> CheckAsync(string name, string password, Action<Account>? locked = null) => _book.CheckAsync(name, password, locked, default);

    private async Task<Account> JoinAsync(string name, Role role) => (await _book.JoinAsync(_book.Add(name, role).Code, Good, default))!;

    [Test]
    public async Task A_person_chooses_a_password_with_a_code_that_works_once()
    {
        var (added, code) = _book.Add(" Anna ", Role.Operator);
        Assert.That((added.Name, _book.Invited(code)?.Id), Is.EqualTo(("anna", added.Id)));
        Assert.That(await CheckAsync("anna", ""), Is.Null, "without a password there is no way in");
        foreach (var bad in new[] { "short", "aaaaaaaaaaaaaaaa", "annaanna1234", new string('x', 201) }) Assert.ThrowsAsync<RejectedException>(() => _book.JoinAsync(code, bad, default), bad);
        Assert.That(await _book.JoinAsync(new string('0', 32), Good, default), Is.Null);

        Assert.That((await _book.JoinAsync(code, Good, default))?.Role, Is.EqualTo(Role.Operator));
        Assert.That(await _book.JoinAsync(code, Other, default), Is.Null, "a second time");
        Assert.That(((await CheckAsync("ANNA", Good))?.Id, await CheckAsync("anna", Other), await CheckAsync("nobody", Good)), Is.EqualTo((added.Id, (Account?)null, (Account?)null)));

        var file = await File.ReadAllTextAsync(FilePath);
        Assert.That(file, Does.Not.Contain(Good).And.Not.Contain(code));
        using var again = Open();
        Assert.That((await again.CheckAsync("anna", Good, null, default))?.Role, Is.EqualTo(Role.Operator), "after a restart");
        if (!OperatingSystem.IsWindows()) Assert.That(File.GetUnixFileMode(FilePath), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
    }

    [Test]
    public async Task A_code_ends_after_three_days()
    {
        var code = _book.Add("anna", Role.Viewer).Code;
        _clock.Now += TimeSpan.FromDays(3);
        Assert.That((_book.Invited(code), await _book.JoinAsync(code, Good, default)), Is.EqualTo(((Account?)null, (Account?)null)));
    }

    [TestCase("dashboard")]
    [TestCase("Telegram")]
    [TestCase("a b")]
    [TestCase("anna (Telegram)")]
    [TestCase("")]
    [TestCase("-x")]
    public void A_name_cannot_pass_for_something_else(string name) => Assert.Throws<RejectedException>(() => _book.Add(name, Role.Viewer));

    [Test]
    public void There_is_one_account_for_a_name_and_only_the_known_roles()
    {
        _book.Add("anna", Role.Viewer);
        Assert.Throws<RejectedException>(() => _book.Add("Anna", Role.Administrator));
        Assert.Throws<RejectedException>(() => _book.Add("ben", (Role)7));
        Assert.Throws<RejectedException>(() => _book.SetRole(_book.FindByName("anna")!.Id, (Role)7));
        Assert.That(((Role)7).Covers(Role.Viewer), Is.False);
    }

    [Test]
    public async Task Guessing_has_to_wait_and_is_told_once()
    {
        var anna = await JoinAsync("anna", Role.Operator);
        await JoinAsync("ben", Role.Operator);
        var told = new List<string>();
        for (var i = 0; i < 5; i++) Assert.That(await CheckAsync("anna", Other, a => told.Add(a.Name)), Is.Null);
        Assert.That(told, Is.EqualTo(new[] { "anna" }));
        Assert.That(await CheckAsync("anna", Good), Is.Null, "even the right one waits");
        Assert.That(await CheckAsync("ben", Good), Is.Not.Null, "others do not");

        _clock.Now += TimeSpan.FromSeconds(61);
        Assert.That(await CheckAsync("anna", Other, a => told.Add(a.Name)), Is.Null);
        _clock.Now += TimeSpan.FromSeconds(61);
        Assert.That(await CheckAsync("anna", Good), Is.Null, "longer after each further one");
        _clock.Now += TimeSpan.FromMinutes(1);
        Assert.That((await CheckAsync("anna", Good))?.Id, Is.EqualTo(anna.Id));
        Assert.That(told, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task A_new_password_ends_the_old_one_and_its_sign_ins()
    {
        var anna = await JoinAsync("anna", Role.Operator);
        Assert.That(await _book.ChangePasswordAsync(anna, Other, Other, null, default), Is.Null);
        var changed = await _book.ChangePasswordAsync(anna, Good, Other, null, default);
        Assert.That(changed!.Stamp, Is.Not.EqualTo(anna.Stamp));
        Assert.That((await CheckAsync("anna", Good), (await CheckAsync("anna", Other))?.Id), Is.EqualTo(((Account?)null, anna.Id)));

        var (reset, code) = _book.Invite(anna.Id)!.Value;
        Assert.That((await CheckAsync("anna", Other), reset.Stamp == changed.Stamp), Is.EqualTo(((Account?)null, false)));
        Assert.That(await _book.JoinAsync(code, Good, default), Is.Not.Null);

        // Whoever gets the name later is somebody else.
        _book.Remove(anna.Id);
        Assert.That(_book.Add("anna", Role.Viewer).Account.Id, Is.Not.EqualTo(anna.Id));
        Assert.That(_book.Find(anna.Id), Is.Null);
    }

    [Test]
    public void A_broken_file_is_kept_and_noticed()
    {
        Assert.That(_book.IsLost, Is.False);
        File.WriteAllText(FilePath, "{ broken");
        using var again = Open();
        Assert.That((again.IsLost, again.All.Count, File.Exists(FilePath + ".unreadable")), Is.EqualTo((true, 0, true)));
    }

    /// <summary>Whoever adds an operation decides here who may use it. Until then it is for administrators.</summary>
    [Test]
    public void Every_operation_has_the_role_that_was_decided()
    {
        string With(Role role) => string.Join(' ', Enum.GetValues<ServerOperation>().Where(o => Rights.For(o) == role).Select(o => o.ToString()).Order(StringComparer.Ordinal));
        Assert.That(With(Role.Viewer), Is.EqualTo("AttackDay Incident Incidents SearchMemory State Summary Timeline Trends Week"));
        Assert.That(With(Role.Operator), Is.EqualTo("AddNote Approve Ask BlockAttacker BlockRange Decline Hide Ignore RunAutomation Say TestBackup TestHardening Unblock Undo"));
        Assert.That(Rights.For((ServerOperation)9999), Is.EqualTo(Role.Administrator));
        Assert.That((Rights.ForApproving("restart_service"), Rights.ForApproving("run_command")), Is.EqualTo((Role.Operator, Role.Administrator)));
    }
}
