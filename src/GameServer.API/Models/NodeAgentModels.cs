namespace GameServer.API.Models
{
    /// <summary>
    /// Represents a node agent endpoint for container-level operations
    /// </summary>
    public class NodeAgentEndpoint
    {
        public string NodeId { get; set; } = string.Empty;
        public string NodeName { get; set; } = string.Empty;
        public string TaskId { get; set; } = string.Empty;
        public string ContainerId { get; set; } = string.Empty;
        public string InternalUrl { get; set; } = string.Empty;
        public DateTime DiscoveredAt { get; set; } = DateTime.UtcNow;
        public bool IsHealthy { get; set; } = true;

        /// <summary>
        /// SignalR connection ID when agent is connected via registration
        /// </summary>
        public string? ConnectionId { get; set; }

        /// <summary>
        /// Last time a heartbeat was received from this agent
        /// </summary>
        public DateTime LastHeartbeat { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// Host type of the agent ("docker" or "windows")
        /// </summary>
        public string HostType { get; set; } = "docker";

        /// <summary>
        /// Capabilities advertised by the agent
        /// </summary>
        public List<string> Capabilities { get; set; } = new();

        /// <summary>
        /// Whether this agent is running on a Docker Swarm manager node
        /// </summary>
        public bool IsManagerNode { get; set; }

        /// <summary>
        /// Labels assigned to the Docker Swarm node running this agent
        /// </summary>
        public Dictionary<string, string> NodeLabels { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Agent software version reported during registration or metrics polling.
        /// </summary>
        public string? AgentVersion { get; set; }

        /// <summary>
        /// Latest host system utilization snapshot reported by this agent.
        /// </summary>
        public AgentSystemMetrics? LatestMetrics { get; set; }

        /// <summary>
        /// UTC timestamp when LatestMetrics was last updated.
        /// </summary>
        public DateTime? MetricsUpdatedAt { get; set; }

        /// <summary>
        /// Managed game server IDs currently reported as active on this agent node.
        /// </summary>
        public List<string> ManagedServerIds { get; set; } = new();
    }

    /// <summary>
    /// Information sent by agent during initial registration
    /// </summary>
    public class AgentRegistrationInfo
    {
        public string NodeId { get; set; } = string.Empty;
        public string NodeName { get; set; } = string.Empty;
        public string InternalUrl { get; set; } = string.Empty;
        public List<string> Capabilities { get; set; } = new();
        public DateTime RegisteredAt { get; set; } = DateTime.UtcNow;

        /// <summary>
        /// Host type of the agent ("docker" or "windows")
        /// </summary>
        public string HostType { get; set; } = "docker";

        /// <summary>
        /// Whether this agent is running on a Docker Swarm manager node
        /// Only manager nodes can perform service-level operations
        /// </summary>
        public bool IsManagerNode { get; set; }

        /// <summary>
        /// Labels assigned to the Docker Swarm node running this agent
        /// </summary>
        public Dictionary<string, string> NodeLabels { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Software version of the registering agent.
        /// </summary>
        public string? AgentVersion { get; set; }
    }

    /// <summary>
    /// Heartbeat information sent periodically by agents
    /// </summary>
    public class AgentHeartbeatInfo
    {
        public string NodeId { get; set; } = string.Empty;
        public List<string>? ContainerIds { get; set; }
        public List<string>? ServerIds { get; set; }
        public string Health { get; set; } = "healthy";
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
        public AgentSystemMetrics? SystemMetrics { get; set; }
    }

    /// <summary>
    /// Host-level system utilization snapshot reported by a Docker or Windows agent.
    /// </summary>
    public class AgentSystemMetrics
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

        public int? RunningManagedServers { get; set; }
        public int? TotalManagedServers { get; set; }

        public List<AgentDriveMetrics> Drives { get; set; } = new();
    }

    /// <summary>
    /// Disk / filesystem capacity and usage reported by an agent node.
    /// </summary>
    public class AgentDriveMetrics
    {
        public string Name { get; set; } = string.Empty;
        public string VolumeLabel { get; set; } = string.Empty;
        public string FileSystem { get; set; } = string.Empty;
        public long TotalBytes { get; set; }
        public long UsedBytes { get; set; }
        public long AvailableFreeBytes { get; set; }
        public double UsedPercent { get; set; }
    }

    /// <summary>
    /// Compact point-in-time host utilization sample retained in memory for trend charts.
    /// </summary>
    public sealed class AgentSystemMetricSample
    {
        public DateTime TimestampUtc { get; set; }
        public double CpuUsagePercent { get; set; }
        public double MemoryUsagePercent { get; set; }
        public long UsedMemoryBytes { get; set; }
        public long TotalMemoryBytes { get; set; }
        public double? LoadAverage1m { get; set; }
    }

    /// <summary>
    /// Managed container identity details reported by an agent.
    /// </summary>
    public class AgentManagedContainerInfo
    {
        public string ContainerId { get; set; } = string.Empty;
        public string ServerId { get; set; } = string.Empty;
        public string ManagedLabelValue { get; set; } = string.Empty;
    }

    /// <summary>
    /// Snapshot of managed containers currently running on an agent node.
    /// </summary>
    public class AgentManagedContainerSnapshot
    {
        public string NodeId { get; set; } = string.Empty;
        public List<AgentManagedContainerInfo> Containers { get; set; } = new();
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// Real-time container statistics from node agent
    /// </summary>
    public class ContainerStats
    {
        public string ContainerId { get; set; } = string.Empty;
        public DateTime Timestamp { get; set; }
        
        // CPU
        public double CpuUsagePercent { get; set; }
        public ulong CpuTotalUsage { get; set; }
        public ulong CpuSystemUsage { get; set; }
        public uint OnlineCpus { get; set; }
        
        // Memory
        public ulong MemoryUsageBytes { get; set; }
        public ulong MemoryLimitBytes { get; set; }
        public double MemoryUsagePercent { get; set; }
        public ulong MemoryMaxUsageBytes { get; set; }
        
        // Network
        public long NetworkRxBytes { get; set; }
        public long NetworkTxBytes { get; set; }
        
        // Block I/O
        public long BlockReadBytes { get; set; }
        public long BlockWriteBytes { get; set; }
        
        // Processes
        public ulong Pids { get; set; }
    }
}
