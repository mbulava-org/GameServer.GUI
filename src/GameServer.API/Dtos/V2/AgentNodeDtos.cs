namespace GameServer.API.Dtos.V2;

/// <summary>
/// Cluster-wide summary and per-agent host utilization payload for the WebGUI Agents section.
/// </summary>
public sealed record AgentsOverviewDto
{
    public DateTime GeneratedAtUtc { get; init; } = DateTime.UtcNow;
    public int TotalAgents { get; init; }
    public int HealthyAgents { get; init; }
    public int UnhealthyAgents { get; init; }
    public int DockerAgents { get; init; }
    public int WindowsAgents { get; init; }

    public int TotalProcessors { get; init; }
    public double? AverageCpuUsagePercent { get; init; }

    public long TotalMemoryBytes { get; init; }
    public long UsedMemoryBytes { get; init; }
    public double? AggregateMemoryUsagePercent { get; init; }

    public long TotalStorageBytes { get; init; }
    public long UsedStorageBytes { get; init; }
    public double? AggregateStorageUsagePercent { get; init; }

    public int TotalManagedServers { get; init; }

    public List<AgentNodeSummaryDto> Agents { get; init; } = [];
}

/// <summary>
/// Detailed status, metadata, host utilization metrics, and managed workloads for a single agent node.
/// </summary>
public sealed record AgentNodeSummaryDto
{
    public string NodeId { get; init; } = string.Empty;
    public string NodeName { get; init; } = string.Empty;
    public string HostType { get; init; } = "docker";
    public bool IsManagerNode { get; init; }
    public bool IsHealthy { get; init; }
    public string HealthStatus { get; init; } = "Unknown";
    public string InternalUrl { get; init; } = string.Empty;
    public string? AgentVersion { get; init; }
    public DateTime DiscoveredAtUtc { get; init; }
    public DateTime LastHeartbeatUtc { get; init; }
    public DateTime? MetricsUpdatedAtUtc { get; init; }
    public string? MetricsError { get; init; }

    public List<string> Capabilities { get; init; } = [];
    public Dictionary<string, string> NodeLabels { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public AgentSystemMetricsDto? Metrics { get; init; }
    public List<AgentManagedServerDto> ManagedServers { get; init; } = [];
    public List<AgentMetricSampleDto> History { get; init; } = [];
}

/// <summary>
/// Host CPU, memory, load, uptime, container/workload, and disk metrics for a node.
/// </summary>
public sealed record AgentSystemMetricsDto
{
    public DateTime CollectedAtUtc { get; init; }
    public string HostName { get; init; } = string.Empty;
    public string OsDescription { get; init; } = string.Empty;
    public string? KernelVersion { get; init; }
    public string Architecture { get; init; } = string.Empty;
    public string AgentVersion { get; init; } = string.Empty;
    public string? DockerVersion { get; init; }

    public int ProcessorCount { get; init; }
    public double CpuUsagePercent { get; init; }
    public double? LoadAverage1m { get; init; }
    public double? LoadAverage5m { get; init; }
    public double? LoadAverage15m { get; init; }

    public long TotalMemoryBytes { get; init; }
    public long UsedMemoryBytes { get; init; }
    public long AvailableMemoryBytes { get; init; }
    public double MemoryUsagePercent { get; init; }

    public long? UptimeSeconds { get; init; }

    public int? TotalContainers { get; init; }
    public int? RunningContainers { get; init; }
    public int? PausedContainers { get; init; }
    public int? StoppedContainers { get; init; }
    public int? ImagesCount { get; init; }

    public int? RunningManagedServers { get; init; }
    public int? TotalManagedServers { get; init; }

    public List<AgentDriveMetricsDto> Drives { get; init; } = [];
}

/// <summary>
/// Storage utilization for an individual drive or mount point on a node.
/// </summary>
public sealed record AgentDriveMetricsDto
{
    public string Name { get; init; } = string.Empty;
    public string VolumeLabel { get; init; } = string.Empty;
    public string FileSystem { get; init; } = string.Empty;
    public long TotalBytes { get; init; }
    public long UsedBytes { get; init; }
    public long AvailableFreeBytes { get; init; }
    public double UsedPercent { get; init; }
}

/// <summary>
/// Point-in-time CPU and memory utilization sample for trend visualization.
/// </summary>
public sealed record AgentMetricSampleDto
{
    public DateTime TimestampUtc { get; init; }
    public double CpuUsagePercent { get; init; }
    public double MemoryUsagePercent { get; init; }
    public long UsedMemoryBytes { get; init; }
    public long TotalMemoryBytes { get; init; }
    public double? LoadAverage1m { get; init; }
}

/// <summary>
/// Managed game server currently hosted on an agent node.
/// </summary>
public sealed record AgentManagedServerDto
{
    public string ServerId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
}
