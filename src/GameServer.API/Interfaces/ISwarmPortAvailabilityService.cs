namespace GameServer.API.Interfaces;

public sealed record SwarmPortCheckRequest(int Port, string Protocol = "tcp");

public sealed record SwarmPortAvailabilityResult(
    int Port,
    string Protocol,
    bool IsAvailable,
    bool IsInRange,
    bool IsReserved,
    bool IsInUseOnSwarm,
    bool IsInUseByWindowsNlb,
    string? Reason);

/// <summary>
/// Checks whether requested ports/protocols are available within the configured
/// <c>PortAllocation</c> range, Docker Swarm ingress services, and active Windows NLB routes.
/// </summary>
public interface ISwarmPortAvailabilityService
{
    Task<IReadOnlyList<SwarmPortAvailabilityResult>> CheckPortsAsync(
        IEnumerable<SwarmPortCheckRequest> ports,
        string? excludeServerId = null,
        CancellationToken cancellationToken = default);

    Task<HashSet<string>> GetOccupiedSwarmPortKeysAsync(
        string? excludeServerId = null,
        CancellationToken cancellationToken = default);
}
