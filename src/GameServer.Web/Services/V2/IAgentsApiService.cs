using GameServer.Web.Models.V2;

namespace GameServer.Web.Services.V2;

public interface IAgentsApiService
{
    Task<AgentsOverview> GetOverviewAsync(bool refresh = true, CancellationToken cancellationToken = default);

    Task<AgentNodeSummary?> GetAgentAsync(string nodeId, bool refresh = true, CancellationToken cancellationToken = default);
}
