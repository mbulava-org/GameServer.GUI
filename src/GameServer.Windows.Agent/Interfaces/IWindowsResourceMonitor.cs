using System.Runtime.InteropServices;

namespace GameServer.Windows.Agent.Interfaces;

public class HostResourceSnapshot
{
    public string HostName { get; set; } = Environment.MachineName;
    public string OsVersion { get; set; } = Environment.OSVersion.ToString();
    public string OsDescription { get; set; } = RuntimeInformation.OSDescription;
    public string Architecture { get; set; } = RuntimeInformation.OSArchitecture.ToString();
    public string AgentVersion { get; set; } = string.Empty;
    public int ProcessorCount { get; set; } = Environment.ProcessorCount;
    public long TotalMemoryBytes { get; set; }
    public long FreeMemoryBytes { get; set; }
    public long UsedMemoryBytes => Math.Max(0, TotalMemoryBytes - FreeMemoryBytes);
    public double MemoryUsagePercent => TotalMemoryBytes > 0
        ? Math.Round(((double)(TotalMemoryBytes - FreeMemoryBytes) / TotalMemoryBytes) * 100, 1)
        : 0;
    public double HostCpuPercent { get; set; }
    public long UptimeSeconds { get; set; } = Environment.TickCount64 / 1000;
    public List<DriveResourceSnapshot> Drives { get; set; } = [];
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}

public class DriveResourceSnapshot
{
    public string Name { get; set; } = string.Empty;
    public string VolumeLabel { get; set; } = string.Empty;
    public string FileSystem { get; set; } = string.Empty;
    public long TotalBytes { get; set; }
    public long AvailableFreeBytes { get; set; }
    public long UsedBytes => Math.Max(0, TotalBytes - AvailableFreeBytes);
    public double FreePercent => TotalBytes > 0
        ? Math.Round(((double)AvailableFreeBytes / TotalBytes) * 100, 1)
        : 0;
    public double UsedPercent => TotalBytes > 0
        ? Math.Round(((double)UsedBytes / TotalBytes) * 100, 1)
        : 0;
}

public interface IWindowsResourceMonitor
{
    HostResourceSnapshot GetHostSnapshot();
}
