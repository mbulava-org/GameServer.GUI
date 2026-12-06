using GameServer.API.Dtos.V2;

namespace GameServer.API.Interfaces;

/// <summary>
/// Aggregates agent registration state, live host system utilization metrics, and hosted game servers.
/// </summary>
public interface IAgentMonitoringService
{
    Task<AgentsOverviewDto> GetAgentsOverviewAsync(bool refreshLiveMetrics = true, CancellationToken cancellationToken = default);

    Task<AgentNodeSummaryDto?> GetAgentDetailsAsync(string nodeId, bool refreshLiveMetrics = true, CancellationToken cancellationToken = default);
}
