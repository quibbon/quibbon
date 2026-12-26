using System.IO.Compression;
using System.Net.Sockets;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Guardkeep.Platform;
using Guardkeep.Watches;

namespace Guardkeep.ApplicationTests;

/// <summary>Restores real dumps, good and bad ones, in the same way as the helper does.</summary>
public class RestoreTestTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private string _folder = null!, _data = null!;
    private DockerClient _docker = null!;
    private Settings _settings = null!;
    private readonly List<object> _audit = [];

    [OneTimeSetUp]
    public void NeedsDocker()
    {
        if (TestcontainersSettings.OS.DockerEndpointAuthConfig is null) Assert.Ignore("These tests need Docker.");
        // Docker must see the same files. Where it runs elsewhere, that is so only next to its socket.
        var socket = Environment.GetEnvironmentVariable("DOCKER_HOST") is { Length: > 0 } host ? new Uri(host).AbsolutePath : "/var/run/docker.sock";
        if (!File.Exists(socket)) Assert.Ignore("These tests need the socket of Docker.");
        _docker = new DockerClient(new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = async (_, cancellation) =>
            {
                var connection = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await connection.ConnectAsync(new UnixDomainSocketEndPoint(socket), cancellation);
                return new NetworkStream(connection, ownsSocket: true);
            },
        }) { BaseAddress = new Uri("http://docker/"), Timeout = Timeout.InfiniteTimeSpan });
        _folder = Path.Combine(socket == "/var/run/docker.sock" ? Path.GetTempPath() : Path.GetDirectoryName(socket)!, $"dumps-{Guid.NewGuid():N}");
        _data = Path.Combine(Path.GetTempPath(), $"restores-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_folder);
        Directory.CreateDirectory(_data);
    }

    [OneTimeTearDown]
    public void RemoveFolders()
    {
        if (_folder is not null) Directory.Delete(_folder, recursive: true);
        if (_data is not null) Directory.Delete(_data, recursive: true);
    }

    private async Task<RestoreResult> TestAsync(string kit, string image, string file, byte[] content)
    {
        var path = Path.Combine(_folder, file);
        await File.WriteAllBytesAsync(path, content);
        // As a careful administrator leaves it: only the owner may read it.
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.SetLastWriteTimeUtc(path, Now.UtcDateTime.AddHours(-1));
        var backup = new BackupSettings { Name = file, Path = _folder, Files = [file], Test = new RestoreTestSettings { Kit = kit, Image = image } };
        _settings = new Settings();
        _settings.Monitor.Backups.Add(backup);
        var tests = new RestoreTests(_settings, _docker, TimeProvider.System, Path.Combine(_data, "restores.json"), (_, what) => _audit.Add(what));
        await tests.RunDueAsync(CancellationToken.None);
        var result = tests.Of(backup).Single();
        TestContext.Out.WriteLine($"{image}, {file}: {result.State}: {result.Text}");
        Assert.That(await _docker.LabelledAsync(RestoreTests.Label, CancellationToken.None), Is.Empty, "The container must be gone.");
        return result;
    }

    private static byte[] Gzip(byte[] content)
    {
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Fastest)) gzip.Write(content);
        return packed.ToArray();
    }

    private static async Task<byte[]> DumpAsync(IContainer database, string command)
    {
        var made = await database.ExecAsync(["sh", "-c", $"{command} > /tmp/dump"]);
        Assert.That(made.ExitCode, Is.Zero, made.Stderr);
        return await database.ReadFileAsync("/tmp/dump");
    }

    private static async Task FillAsync(IContainer database, string client, string sql)
    {
        for (var i = 0; ; i++)
        {
            var result = await database.ExecAsync(["sh", "-c", $"{client} <<'END'\n{sql}\nEND"]);
            if (result.ExitCode == 0) return;
            if (i > 90) Assert.Fail(result.Stderr);
            await Task.Delay(1000);
        }
    }

    [TestCase("postgres:18-alpine")]
    [TestCase("postgres:14")]
    public async Task Dumps_of_PostgreSQL(string image)
    {
        await using var database = new ContainerBuilder(image).WithEnvironment("POSTGRES_PASSWORD", "only-for-this-test").Build();
        await database.StartAsync();
        const string Client = "psql -X -q -v ON_ERROR_STOP=1 -h 127.0.0.1 -U postgres";
        await FillAsync(database, $"export PGPASSWORD=only-for-this-test; {Client}", """
            create role shop_user login;
            create database shop owner shop_user;
            \connect shop
            create extension citext;
            create table orders (id int primary key, mail citext); create table "Odd name" (n int); create table nothing (n int);
            insert into orders select g, 'secret-' || g || '@example.com' from generate_series(1, 1000) g; insert into "Odd name" values (1), (2);
            alter table orders owner to shop_user; grant select on "Odd name" to shop_user;
            """);
        var plain = await DumpAsync(database, "pg_dump -U postgres shop");
        var custom = await DumpAsync(database, "pg_dump -U postgres -Fc shop");
        var tar = await DumpAsync(database, "pg_dump -U postgres -Ft shop");
        var all = await DumpAsync(database, "pg_dumpall -U postgres");
        var text = Encoding.UTF8.GetString(plain);

        foreach (var (file, content) in new[] { ("plain.sql", plain), ("plain.sql.gz", Gzip(plain)), ("custom.dump", custom), ("tar.dump", tar), ("all.sql", all) })
        {
            var good = await TestAsync("postgres", image, file, content);
            Assert.That(good, Has.Property("State").EqualTo(RestoreState.Restored).And.Property("Tables").EqualTo(3).And.Property("Rows").EqualTo(1002), $"{file}: {good.Text}");
        }

        var packed = Gzip(plain);
        await ExpectBadAsync("cut.sql", plain[..(plain.Length / 2)], "before its end");
        await ExpectBadAsync("cut.sql.gz", packed[..(packed.Length / 2)], "damaged");
        await ExpectBadAsync("cut.dump", custom[..(custom.Length / 2)], "could not load");
        await ExpectBadAsync("wrong.sql", Encoding.UTF8.GetBytes(text.Replace("CREATE TABLE public.orders", "CREATE TABLE public.other", StringComparison.Ordinal)), "42P01, in line");
        await ExpectBadAsync("empty.sql", await DumpAsync(database, "pg_dump -U postgres postgres"), "no table");

        async Task ExpectBadAsync(string file, byte[] content, string why)
        {
            var bad = await TestAsync("postgres", image, file, content);
            Assert.That(bad, Has.Property("State").EqualTo(RestoreState.Bad).And.Property("Text").Contains(why), file);
            Assert.That(bad.Text, Does.Not.Contain("secret"));
        }
    }

    [TestCase("mysql", "mysql:9")]
    [TestCase("mysql", "mysql:8.0")]
    [TestCase("mariadb", "mariadb:12")]
    [TestCase("mariadb", "mariadb:10.6")]
    public async Task Dumps_of_MySQL_and_MariaDB(string kit, string image)
    {
        await using var database = new ContainerBuilder(image).WithEnvironment("MYSQL_ALLOW_EMPTY_PASSWORD", "1").Build();
        await database.StartAsync();
        await FillAsync(database, $"{kit} -h127.0.0.1 -uroot", """
            create database shop; use shop;
            create table orders (id int primary key auto_increment, mail varchar(100)); create table nothing (n int);
            insert into orders (mail) values ('secret-1@example.com'), ('secret-2@example.com'), ('secret-3@example.com');
            create view mails as select mail from orders;
            """);
        var dump = kit == "mysql" ? "mysqldump" : "mariadb-dump";
        var one = await DumpAsync(database, $"{dump} -h127.0.0.1 -uroot shop");
        var all = await DumpAsync(database, $"{dump} -h127.0.0.1 -uroot --all-databases");

        foreach (var (file, content) in new[] { ("one.sql", one), ("one.sql.gz", Gzip(one)), ("all.sql", all) })
        {
            var good = await TestAsync(kit, image, $"{kit}-{file}", content);
            Assert.That(good, Has.Property("State").EqualTo(RestoreState.Restored).And.Property("Tables").EqualTo(2).And.Property("Rows").EqualTo(3), $"{file}: {good.Text}");
        }

        var cut = await TestAsync(kit, image, $"{kit}-cut.sql", one[..(one.Length / 2)]);
        Assert.That(cut, Has.Property("State").EqualTo(RestoreState.Bad).And.Property("Text").Contains("before its end"));
        var wrong = await TestAsync(kit, image, $"{kit}-wrong.sql", Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(one).Replace("CREATE TABLE `orders`", "CREATE TABLE `other`", StringComparison.Ordinal)));
        Assert.That(wrong, Has.Property("State").EqualTo(RestoreState.Bad).And.Property("Text").Contains("1146, in line"));
        Assert.That(wrong.Text, Does.Not.Contain("secret"));
    }

    [Test]
    public async Task An_image_that_is_not_here_is_no_problem_of_the_backup()
    {
        var result = await TestAsync("postgres", "postgres:not-here", "a.sql", "x"u8.ToArray());
        Assert.That(result, Has.Property("State").EqualTo(RestoreState.NotTested).And.Property("Text").Contains("docker pull postgres:not-here"));
    }
}
