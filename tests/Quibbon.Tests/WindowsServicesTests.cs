using System.Xml.Linq;
using Quibbon.Platform;
using Quibbon.Setup;

namespace Quibbon.Tests;

public class WindowsServicesTests
{
    private static readonly string Windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows), Programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

    private static WindowsService Service(string name, string command, bool startsByItself = true) => new(name, name, startsByItself, command);

    [Test]
    [Platform("Win")]
    public void Databases_and_what_a_person_added_are_chosen_on_Windows()
    {
        var (chosen, others) = WindowsServices.Choose(
        [
            Service("MSSQL$SQLEXPRESS", $@"""{Programs}\Microsoft SQL Server\MSSQL16.SQLEXPRESS\MSSQL\Binn\sqlservr.exe"" -sSQLEXPRESS"),
            Service("MSSQLSERVER", $@"""{Programs}\Microsoft SQL Server\MSSQL16.MSSQLSERVER\MSSQL\Binn\sqlservr.exe"" -sMSSQLSERVER"),
            Service("postgresql-x64-17", $@"""{Programs}\PostgreSQL\17\bin\pg_ctl.exe"" runservice"),
            Service("w3svc", $@"{Windows}\system32\svchost.exe -k iissvcs"),
            Service("Shop Worker", @"D:\apps\shop\worker.exe --run"),
            Service("Shop Api", $@"""{Programs}\dotnet\dotnet.exe"" D:\apps\shop\api.dll"),
            Service("Sometimes", @"D:\apps\tool.exe", startsByItself: false),
            Service("TeamViewer", $@"""{Programs}\TeamViewer\TeamViewer_Service.exe"""),
            Service("Dhcp", $@"{Windows}\system32\svchost.exe -k LocalServiceNetworkRestricted -p"),
            Service("Unreadable", ""),
            Service("quibbon", $@"""{Programs}\quibbon\quibbon.exe"""),
        ]);

        Assert.That(chosen, Is.EqualTo(new[] { "MSSQL$SQLEXPRESS", "MSSQLSERVER", "postgresql-x64-17", "Shop Api", "Shop Worker", "w3svc" }).AsCollection);
        Assert.That(others.Select(o => (o.Name, o.IsOfSystem)), Is.EqualTo(new[] { ("Dhcp", true), ("Sometimes", false), ("TeamViewer", false), ("Unreadable", true) }));
    }

    [TestCase(@"""C:\Program Files\x\x.exe"" -s NAME", @"C:\Program Files\x\x.exe")]
    [TestCase(@"C:\Program Files\x y\x.exe /run", @"C:\Program Files\x y\x.exe")]
    [TestCase(@"\??\D:\x.exe", @"D:\x.exe")]
    [TestCase("", "")]
    public void The_program_of_a_service_is_read(string command, string program) => Assert.That(WindowsServices.ProgramOf(command), Is.EqualTo(program));

    [Test]
    [Platform("Win")]
    public void The_services_of_this_computer_are_read()
    {
        if (!OperatingSystem.IsWindows()) return;
        var running = WindowsServices.Running();
        Assert.That(running.Single(s => s.Name.Equals("EventLog", StringComparison.OrdinalIgnoreCase)).Command, Does.Contain("svchost.exe").IgnoreCase);
    }

    [Test]
    public void The_websites_of_IIS_are_found()
    {
        var iis = XDocument.Parse("""
            <configuration><system.applicationHost><sites>
              <site name="Shop" id="1"><bindings>
                <binding protocol="http" bindingInformation="*:80:www.example.com" />
                <binding protocol="https" bindingInformation="*:443:WWW.example.com" sslFlags="1" />
                <binding protocol="https" bindingInformation="[::1]:443:shop.example.com" />
                <binding protocol="http" bindingInformation="*:80:" />
                <binding protocol="net.tcp" bindingInformation="808:*" />
              </bindings></site>
            </sites></system.applicationHost></configuration>
            """);
        Assert.That(ServerScan.HostsOf(iis), Is.EqualTo(new[] { "shop.example.com", "www.example.com" }));
    }
}
