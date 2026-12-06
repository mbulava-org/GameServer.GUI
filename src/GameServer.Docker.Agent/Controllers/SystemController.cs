using GameServer.Docker.Agent.Interfaces;
using GameServer.Docker.Agent.Models;
using Microsoft.AspNetCore.Mvc;

namespace GameServer.Docker.Agent.Controllers;

/// <summary>
/// Exposes host-level system utilization metrics for the Docker Swarm node running this agent.
/// </summary>
[ApiController]
[Route("system")]
public sealed class SystemController(
    IHostSystemMetricsService metricsService,
    ILogger<SystemController> logger) : ControllerBase
{
    [HttpGet("metrics")]
    [ProducesResponseType(200, Type = typeof(HostSystemMetrics))]
    public async Task<ActionResult<HostSystemMetrics>> GetMetricsAsync(CancellationToken cancellationToken)
    {
        logger.LogDebug("Host system metrics requested");
        var metrics = await metricsService.GetMetricsAsync(cancellationToken).ConfigureAwait(false);
        return Ok(metrics);
    }
}
