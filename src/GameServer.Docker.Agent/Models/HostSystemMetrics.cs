namespace GameServer.Docker.Agent.Models;

/// <summary>
/// Host system utilization metrics collected by a Docker Node Agent.
/// </summary>
public sealed class HostSystemMetrics
{
    public DateTime CollectedAtUtc { get; set; } = DateTime.UtcNow;
    public string HostName { get; set; } = string.Empty;
    public string OsDescription { get; set; } = string.Empty;
    public string? KernelVersion { get; set; }
    public string Architecture { get; set; } = string.Empty;
    public string AgentVersion { get; set; } = string.Empty;
    public string? DockerVersion { get; set; }

    public int ProcessorCount { get; set; }
    public double CpuUsagePercent { get; set; }
    public double? LoadAverage1m { get; set; }
    public double? LoadAverage5m { get; set; }
    public double? LoadAverage15m { get; set; }

    public long TotalMemoryBytes { get; set; }
    public long UsedMemoryBytes { get; set; }
    public long AvailableMemoryBytes { get; set; }
    public double MemoryUsagePercent { get; set; }

    public long? UptimeSeconds { get; set; }

    public int? TotalContainers { get; set; }
    public int? RunningContainers { get; set; }
    public int? PausedContainers { get; set; }
    public int? StoppedContainers { get; set; }
    public int? ImagesCount { get; set; }

    public List<HostDriveMetrics> Drives { get; set; } = [];
}

/// <summary>
/// Disk / filesystem capacity and utilization snapshot for a host mount or drive.
/// </summary>
public sealed class HostDriveMetrics
{
    public string Name { get; set; } = string.Empty;
    public string VolumeLabel { get; set; } = string.Empty;
    public string FileSystem { get; set; } = string.Empty;
    public long TotalBytes { get; set; }
    public long UsedBytes { get; set; }
    public long AvailableFreeBytes { get; set; }
    public double UsedPercent { get; set; }
}
