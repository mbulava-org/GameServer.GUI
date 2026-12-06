using GameServer.API.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GameServer.API.Controllers.V2;

[ApiController]
[Route("api/v2/agents/ports")]
[Authorize]
public sealed class AgentPortsController(ISwarmPortAvailabilityService swarmPortAvailabilityService) : ControllerBase
{
    public sealed record SwarmPortBatchCheckRequest(
        List<SwarmPortCheckRequest> Ports,
        string? ExcludeServerId = null);

    /// <summary>
    /// Checks whether the requested ports/protocols are available on the Docker Swarm cluster
    /// (including PortAllocation bounds, reserved ranges, Swarm published ports, and Windows NLB routes).
    /// </summary>
    [HttpPost("swarm-check")]
    public async Task<ActionResult<IReadOnlyList<SwarmPortAvailabilityResult>>> CheckSwarmPortsAsync(
        [FromBody] SwarmPortBatchCheckRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null || request.Ports is null || request.Ports.Count == 0)
        {
            return BadRequest(new { error = "At least one port must be specified." });
        }

        var results = await swarmPortAvailabilityService
            .CheckPortsAsync(request.Ports, request.ExcludeServerId, cancellationToken)
            .ConfigureAwait(false);

        return Ok(results);
    }
}
