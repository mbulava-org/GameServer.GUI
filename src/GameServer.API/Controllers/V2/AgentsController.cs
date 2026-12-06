using GameServer.API.Dtos.V2;
using GameServer.API.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GameServer.API.Controllers.V2;

/// <summary>
/// Exposes registered Docker and Windows agent nodes along with host system utilization metrics.
/// </summary>
[ApiController]
[Route("api/v2/agents")]
[Authorize(Roles = "Admin,GameManager")]
public sealed class AgentsController(IAgentMonitoringService agentMonitoringService) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(200, Type = typeof(AgentsOverviewDto))]
    public async Task<ActionResult<AgentsOverviewDto>> GetOverviewAsync(
        [FromQuery] bool refresh = true,
        CancellationToken cancellationToken = default)
    {
        var overview = await agentMonitoringService
            .GetAgentsOverviewAsync(refresh, cancellationToken)
            .ConfigureAwait(false);

        return Ok(overview);
    }

    [HttpGet("{nodeId}")]
    [ProducesResponseType(200, Type = typeof(AgentNodeSummaryDto))]
    [ProducesResponseType(404)]
    public async Task<ActionResult<AgentNodeSummaryDto>> GetAgentAsync(
        string nodeId,
        [FromQuery] bool refresh = true,
        CancellationToken cancellationToken = default)
    {
        var details = await agentMonitoringService
            .GetAgentDetailsAsync(nodeId, refresh, cancellationToken)
            .ConfigureAwait(false);

        if (details is null)
        {
            return NotFound();
        }

        return Ok(details);
    }
}
