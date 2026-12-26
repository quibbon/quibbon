using Guardkeep.Fleet;

namespace Guardkeep.Tests;

/// <summary>Otherwise the firewall of Windows asks whether others may call the tests, once for every folder they run from. On Linux the
/// ports open as on a real server.</summary>
[SetUpFixture]
public sealed class OnlyThisComputer
{
    [OneTimeSetUp]
    public void SetUp() => LinkPort.OnlyThisComputer = OperatingSystem.IsWindows();
}
