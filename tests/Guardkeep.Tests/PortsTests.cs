using Guardkeep.Platform;
using Guardkeep.Probes;

namespace Guardkeep.Tests;

public class PortsTests
{
    [Test]
    public void The_program_behind_a_port_is_named()
    {
        const string ss = """
            LISTEN 0 5   0.0.0.0:443    0.0.0.0:* users:(("python3",pid=2714,fd=3))
            LISTEN 0 511 0.0.0.0:80     0.0.0.0:* users:(("nginx",pid=12,fd=6),("nginx",pid=11,fd=6))
            LISTEN 0 511 [::]:80        [::]:*    users:(("nginx",pid=12,fd=7),("nginx",pid=11,fd=7))
            LISTEN 0 128 127.0.0.1:6010 0.0.0.0:*
            """;

        Assert.That(PortsProbe.Describe(PortsProbe.ParseSs(ss), pid => pid == 2714 ? "service old-shop" : ""), Is.EqualTo(new[]
        {
            "port 80 on all addresses: nginx (pid 11)", "port 443 on all addresses: python3 (pid 2714) of the service old-shop", "port 6010 on 127.0.0.1: program not known",
        }));
    }

    [Test]
    public void Windows_tells_it_in_any_language()
    {
        var pid = Environment.ProcessId;
        var netstat = $"\r\nAktive Verbindungen\r\n\r\n  Proto  Lokale Adresse  Remoteadresse  Status  PID\r\n  TCP    0.0.0.0:443  0.0.0.0:0  ABHÖREN  {pid}\r\n  TCP    [::]:443  [::]:0  ABHÖREN  {pid}\r\n  TCP    10.0.0.1:50000  10.0.0.2:443  HERGESTELLT  {pid}\r\n  UDP    0.0.0.0:53  *:*  {pid}\r\n";

        Assert.That(PortsProbe.Describe(PortsProbe.ParseNetstat(netstat), _ => ""), Has.Count.EqualTo(1).And.One.StartsWith("port 443 on all addresses: ").And.One.EndsWith($"(pid {pid})"));
    }

    [Test]
    public async Task Without_the_tool_the_ports_are_still_listed()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var text = await new PortsProbe(new FakeRunner((_, _) => throw new ProcessFailedException("no such program"))).RunAsync(Arguments.Check([], new Dictionary<string, string>()), default);

        Assert.That(text, Does.StartWith("Listening: ").And.Contain($"127.0.0.1:{port}").And.Contain("\nConnections: "));
    }
}
