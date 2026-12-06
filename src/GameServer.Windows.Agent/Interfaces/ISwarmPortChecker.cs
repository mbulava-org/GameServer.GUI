namespace GameServer.Windows.Agent.Interfaces;

public sealed class SwarmPortCheckItem
{
    public int Port { get; set; }
    public string Protocol { get; set; } = "tcp";
}

public sealed class SwarmPortCheckResult
{
    public int Port { get; set; }
    public string Protocol { get; set; } = "tcp";
    public bool IsAvailable { get; set; }
    public bool IsInRange { get; set; }
    public bool IsReserved { get; set; }
    public bool IsInUseOnSwarm { get; set; }
    public bool IsInUseByWindowsNlb { get; set; }
    public string? Reason { get; set; }
}

/// <summary>
/// Queries the Primary API (over the SignalR registration hub) to determine whether
/// ports are available on the Docker Swarm cluster and NLB.
/// </summary>
public interface ISwarmPortChecker
{
    Task<IReadOnlyList<SwarmPortCheckResult>> CheckSwarmPortsAsync(
        IEnumerable<SwarmPortCheckItem> ports,
        string? excludeServerId = null,
        CancellationToken cancellationToken = default);
}
