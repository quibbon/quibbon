using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Quibbon.Metrics;

public sealed record DiskUsage(string Name, long TotalBytes, long FreeBytes)
{
    public double UsedPercent => TotalBytes == 0 ? 0 : 100.0 * (TotalBytes - FreeBytes) / TotalBytes;
}

/// <summary>The machine at one moment. The CPU and network values cover the time since the previous reading.</summary>
public sealed record MachineMetrics(double CpuPercent, long MemoryTotalBytes, long MemoryAvailableBytes, IReadOnlyList<DiskUsage> Disks, double NetworkInBytesPerSecond, double NetworkOutBytesPerSecond)
{
    public double MemoryPercent => MemoryTotalBytes == 0 ? 0 : 100.0 * (MemoryTotalBytes - MemoryAvailableBytes) / MemoryTotalBytes;
}

public interface IMetricsReader
{
    MachineMetrics Read();
}

public sealed class MetricsReader(TimeProvider clock) : IMetricsReader
{
    private (ulong Idle, ulong Total) _cpu = ReadCpu();
    private (long In, long Out) _network = ReadNetwork();
    private long _at = clock.GetTimestamp();

    public MachineMetrics Read()
    {
        var cpu = ReadCpu();
        var network = ReadNetwork();
        var now = clock.GetTimestamp();

        var total = cpu.Total - _cpu.Total;
        var percent = total == 0 ? 0 : 100.0 * (total - Math.Min(total, cpu.Idle - _cpu.Idle)) / total;
        var seconds = Math.Max(0.001, clock.GetElapsedTime(_at, now).TotalSeconds);
        var (memoryTotal, memoryAvailable) = ReadMemory();
        var result = new MachineMetrics(percent, memoryTotal, memoryAvailable, ReadDisks(),
            Math.Max(0, network.In - _network.In) / seconds, Math.Max(0, network.Out - _network.Out) / seconds);

        (_cpu, _network, _at) = (cpu, network, now);
        return result;
    }

    private static (ulong Idle, ulong Total) ReadCpu() =>
        OperatingSystem.IsWindows() ? WindowsNative.Cpu() : ParseProcStat(File.ReadLines("/proc/stat").First());

    internal static (long Total, long Available) ReadMemory() =>
        OperatingSystem.IsWindows() ? WindowsNative.Memory() : ParseMemInfo(File.ReadLines("/proc/meminfo"));

    internal static (ulong Idle, ulong Total) ParseProcStat(string line)
    {
        // cpu user nice system idle iowait irq softirq steal guest guest_nice; the guest values are already part of user and nice.
        var values = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8).Select(v => ulong.Parse(v, CultureInfo.InvariantCulture)).ToArray();
        return (values[3] + values[4], values.Aggregate(0UL, (sum, v) => sum + v));
    }

    internal static (long Total, long Available) ParseMemInfo(IEnumerable<string> lines)
    {
        long total = 0, available = 0;
        foreach (var line in lines)
        {
            var parts = line.Split([':', ' '], StringSplitOptions.RemoveEmptyEntries);
            if (parts[0] == "MemTotal") total = long.Parse(parts[1], CultureInfo.InvariantCulture) * 1024;
            else if (parts[0] == "MemAvailable") available = long.Parse(parts[1], CultureInfo.InvariantCulture) * 1024;
        }

        return (total, available);
    }

    private static (long In, long Out) ReadNetwork()
    {
        long received = 0, sent = 0;
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback || adapter.OperationalStatus != OperationalStatus.Up) continue;
            // Windows lists filter drivers as extra adapters with the same counters; only ones with an address are real.
            if (adapter.GetIPProperties().UnicastAddresses.Count == 0) continue;
            var statistics = adapter.GetIPStatistics();
            received += statistics.BytesReceived;
            sent += statistics.BytesSent;
        }

        return (received, sent);
    }

    private static List<DiskUsage> ReadDisks()
    {
        var disks = new List<DiskUsage>();
        var mounts = OperatingSystem.IsWindows() ? [] : ParseMountInfo(File.ReadLines("/proc/self/mountinfo"));
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                // On Linux .NET calls a FAT disk removable and an NTFS disk a network drive, so there the device behind it decides. Real network
                // drives are left out, because reading one whose server is away can hang.
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) && !mounts.GetValueOrDefault(drive.Name).IsDevice) continue;
                if (!drive.IsReady || drive.TotalSize == 0) continue;
                if (!OperatingSystem.IsWindows() && !IsRealLinuxDisk(drive)) continue;
                disks.Add(new DiskUsage(drive.Name, drive.TotalSize, drive.AvailableFreeSpace));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // A drive that disappeared or may not be read is not one to watch.
            }
        }

        // Bind mounts, containers and the service's own sandbox show one disk many times; the shortest path is the one people know. The
        // numbers alone do not tell, because something may be written between two readings.
        return disks.GroupBy(d => mounts.GetValueOrDefault(d.Name).Number ?? d.Name).Select(g => g.MinBy(d => d.Name.Length)!)
            .GroupBy(d => (d.TotalBytes, d.FreeBytes)).Select(g => g.MinBy(d => d.Name.Length)!).OrderBy(d => d.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>The device number behind each mount point, and whether it is a device of this machine.</summary>
    internal static Dictionary<string, (string Number, bool IsDevice)> ParseMountInfo(IEnumerable<string> lines)
    {
        // 36 35 98:0 /mnt1 /mnt2 rw,noatime master:1 - ext3 /dev/root rw
        var mounts = new Dictionary<string, (string, bool)>();
        foreach (var parts in lines.Select(l => l.Split(' ')).Where(p => p.Length > 4))
        {
            var end = Array.IndexOf(parts, "-");
            var source = end >= 0 && parts.Length > end + 2 ? parts[end + 2] : "";
            // A space in the name is written as \040.
            mounts[parts[4].Replace("\\040", " ", StringComparison.Ordinal)] = (parts[2], source.StartsWith("/dev/", StringComparison.Ordinal) && source != "/dev/fuse");
        }

        return mounts;
    }

    private static bool IsRealLinuxDisk(DriveInfo drive) =>
        drive.DriveFormat is not ("squashfs" or "tmpfs" or "devtmpfs" or "proc" or "sysfs" or "cgroup2fs" or "efivarfs" or "iso9660")
        && !drive.Name.StartsWith("/snap/", StringComparison.Ordinal) && !drive.Name.StartsWith("/proc", StringComparison.Ordinal)
        && !drive.Name.StartsWith("/sys", StringComparison.Ordinal) && !drive.Name.StartsWith("/dev", StringComparison.Ordinal) && Directory.Exists(drive.Name);
}

[SupportedOSPlatform("windows")]
internal static partial class WindowsNative
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint Load;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out long idle, out long kernel, out long user);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatus status);

    /// <summary>Kernel time includes idle time.</summary>
    public static (ulong Idle, ulong Total) Cpu() =>
        GetSystemTimes(out var idle, out var kernel, out var user) ? ((ulong)idle, (ulong)(kernel + user)) : (0, 0);

    /// <summary>What Windows may promise to programs, page file included, and what it has promised.</summary>
    public static (long Limit, long Used) Committed()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref status) ? ((long)status.TotalPageFile, (long)(status.TotalPageFile - status.AvailablePageFile)) : (0, 0);
    }

    public static (long Total, long Available) Memory()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref status) ? ((long)status.TotalPhysical, (long)status.AvailablePhysical) : (0, 0);
    }
}
