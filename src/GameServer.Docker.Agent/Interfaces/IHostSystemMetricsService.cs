using GameServer.Docker.Agent.Models;

namespace GameServer.Docker.Agent.Interfaces;

/// <summary>
/// Collects host-level CPU, memory, disk, uptime, and Docker daemon utilization metrics.
/// </summary>
public interface IHostSystemMetricsService
{
    Task<HostSystemMetrics> GetMetricsAsync(CancellationToken cancellationToken = default);
}
