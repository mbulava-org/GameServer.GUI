namespace GameServer.API.Interfaces;

public sealed record WindowsNlbPortForward(
    int NlbPort,
    int TargetPort,
    string Protocol);

public sealed record WindowsNlbRouteSpec(
    string ServerId,
    string ServiceName,
    string AgentHost,
    IReadOnlyList<WindowsNlbPortForward> Ports);

/// <summary>
/// Manages Traefik dynamic file-provider YAML configurations that forward NLB TCP/UDP traffic
/// from the Docker Swarm cluster to game servers hosted on Windows Agents.
/// </summary>
public interface ITraefikWindowsNlbService
{
    /// <summary>
    /// Renders the Traefik dynamic YAML document for the given Windows server route specification.
    /// </summary>
    string BuildDynamicYaml(WindowsNlbRouteSpec spec);

    /// <summary>
    /// Atomically writes or updates the Traefik dynamic YAML file for a Windows server.
    /// Returns the written file path, or <c>null</c> if NLB forwarding is disabled or unconfigured.
    /// </summary>
    Task<string?> ApplyRouteAsync(WindowsNlbRouteSpec spec, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the Traefik dynamic YAML file for a Windows server if present.
    /// </summary>
    Task RemoveRouteAsync(string serverId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the set of currently active NLB <c>"port/protocol"</c> keys reserved across dynamic
    /// Windows NLB route files (optionally excluding a specific server).
    /// </summary>
    IReadOnlySet<string> GetActiveNlbPortKeys(string? excludeServerId = null);

    /// <summary>
    /// Returns the set of NLB <c>"port/protocol"</c> keys currently defined in the dynamic route file
    /// for a specific Windows server.
    /// </summary>
    IReadOnlySet<string> GetServerNlbPortKeys(string serverId);

    /// <summary>
    /// Forces a rolling restart of the configured Traefik Swarm service via Docker Swarm.
    /// Returns <c>true</c> if the restart was triggered, or <c>false</c> if Traefik service management is not configured.
    /// </summary>
    Task<bool> RestartTraefikServiceAsync(CancellationToken cancellationToken = default);
}
