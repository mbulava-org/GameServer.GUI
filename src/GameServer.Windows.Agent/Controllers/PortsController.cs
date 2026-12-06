using GameServer.Windows.Agent.Interfaces;
using Microsoft.AspNetCore.Mvc;

namespace GameServer.Windows.Agent.Controllers;

[ApiController]
[Route("api/[controller]")]
public class PortsController : ControllerBase
{
    private readonly IWindowsPortService _portService;
    private readonly ISwarmPortChecker? _swarmPortChecker;

    public PortsController(
        IWindowsPortService portService,
        ISwarmPortChecker? swarmPortChecker = null)
    {
        _portService = portService;
        _swarmPortChecker = swarmPortChecker;
    }

    /// <summary>
    /// Check whether a specific port and protocol is currently free on this host.
    /// </summary>
    [HttpGet("check")]
    public ActionResult<bool> CheckPort(
        [FromQuery] int port,
        [FromQuery] string protocol = "tcp")
    {
        return Ok(_portService.IsPortAvailable(port, protocol));
    }

    /// <summary>
    /// Check multiple ports and protocols for availability in a single batch.
    /// </summary>
    [HttpPost("check-batch")]
    public ActionResult<IReadOnlyList<HostPortUsage>> CheckBatch(
        [FromBody] List<PortCheckRequest> requests)
    {
        var tuples = requests.Select(r => (r.Port, r.Protocol ?? "tcp"));
        return Ok(_portService.CheckPortsAvailability(tuples));
    }

    /// <summary>
    /// Finds an available local port on this Windows host (used for flexible TCP NLB target mapping).
    /// </summary>
    [HttpGet("allocate")]
    public ActionResult<AllocatedPortResponse> AllocateLocalPort(
        [FromQuery] string protocol = "tcp",
        [FromQuery] int preferredPort = 0,
        [FromQuery] int startPort = 1024,
        [FromQuery] int endPort = 65535)
    {
        var normalizedProtocol = string.Equals(protocol, "udp", StringComparison.OrdinalIgnoreCase) ? "udp" : "tcp";
        var allocated = _portService.FindAvailablePort(normalizedProtocol, preferredPort, startPort, endPort);
        if (!allocated.HasValue)
        {
            return Conflict(new { error = $"No available local {normalizedProtocol} port found in range {startPort}-{endPort}." });
        }

        return Ok(new AllocatedPortResponse
        {
            Port = allocated.Value,
            Protocol = normalizedProtocol
        });
    }

    /// <summary>
    /// Checks port availability against BOTH the Docker Swarm NLB and this local Windows host.
    /// Enforces matching UDP ports (NLB == Windows) while allowing TCP target ports to map to any available local TCP port.
    /// </summary>
    [HttpPost("check-combined")]
    public async Task<ActionResult<IReadOnlyList<CombinedPortAvailabilityResult>>> CheckCombinedAsync(
        [FromBody] CombinedPortBatchCheckRequest request,
        CancellationToken cancellationToken)
    {
        if (request is null || request.Ports is null || request.Ports.Count == 0)
        {
            return BadRequest(new { error = "At least one port must be specified." });
        }

        var swarmChecks = request.Ports.Select(p => new SwarmPortCheckItem
        {
            Port = p.Port,
            Protocol = string.Equals(p.Protocol, "udp", StringComparison.OrdinalIgnoreCase) ? "udp" : "tcp"
        }).ToList();

        var swarmResults = _swarmPortChecker is not null
            ? await _swarmPortChecker.CheckSwarmPortsAsync(swarmChecks, request.ExcludeServerId, cancellationToken).ConfigureAwait(false)
            : [];
        var swarmLookup = swarmResults.ToDictionary(
            r => $"{r.Port}/{r.Protocol}",
            StringComparer.OrdinalIgnoreCase);

        var allocatedTcpPorts = new HashSet<int>();
        var results = new List<CombinedPortAvailabilityResult>(request.Ports.Count);

        foreach (var item in request.Ports)
        {
            var protocol = string.Equals(item.Protocol, "udp", StringComparison.OrdinalIgnoreCase) ? "udp" : "tcp";
            var isUdp = protocol == "udp";
            var swarmKey = $"{item.Port}/{protocol}";

            var hasSwarmResult = swarmLookup.TryGetValue(swarmKey, out var swarmResult);
            var isAvailableOnSwarm = hasSwarmResult ? swarmResult!.IsAvailable : (_swarmPortChecker is null);
            var swarmReason = hasSwarmResult ? swarmResult!.Reason : null;

            if (isUdp)
            {
                if (item.TargetPort.HasValue && item.TargetPort.Value != item.Port)
                {
                    results.Add(new CombinedPortAvailabilityResult
                    {
                        NlbPort = item.Port,
                        WindowsPort = item.TargetPort.Value,
                        Protocol = protocol,
                        IsAvailableOnSwarm = isAvailableOnSwarm,
                        IsAvailableOnWindows = false,
                        IsAvailable = false,
                        Reason = $"UDP ports must match between the NLB and Windows Agent ({item.Port} != {item.TargetPort.Value})."
                    });
                    continue;
                }

                var isAvailableOnWindows = _portService.IsPortAvailable(item.Port, "udp");
                var reason = !isAvailableOnSwarm
                    ? swarmReason ?? $"UDP port {item.Port} is not available on Docker Swarm."
                    : (!isAvailableOnWindows ? $"UDP port {item.Port} is already in use on this Windows Agent." : null);

                results.Add(new CombinedPortAvailabilityResult
                {
                    NlbPort = item.Port,
                    WindowsPort = item.Port,
                    Protocol = protocol,
                    IsAvailableOnSwarm = isAvailableOnSwarm,
                    IsAvailableOnWindows = isAvailableOnWindows,
                    IsAvailable = isAvailableOnSwarm && isAvailableOnWindows,
                    Reason = reason
                });
            }
            else
            {
                var desiredLocalPort = item.TargetPort ?? item.Port;
                int? resolvedLocalPort = null;

                if (_portService.IsPortAvailable(desiredLocalPort, "tcp") && !allocatedTcpPorts.Contains(desiredLocalPort))
                {
                    resolvedLocalPort = desiredLocalPort;
                }
                else if (request.AutoMapTcpTargetPort)
                {
                    var candidate = desiredLocalPort + 1;
                    while (candidate <= 65535)
                    {
                        var found = _portService.FindAvailablePort("tcp", candidate);
                        if (!found.HasValue)
                        {
                            break;
                        }

                        if (!allocatedTcpPorts.Contains(found.Value))
                        {
                            resolvedLocalPort = found.Value;
                            break;
                        }

                        candidate = found.Value + 1;
                    }
                }

                if (resolvedLocalPort.HasValue)
                {
                    allocatedTcpPorts.Add(resolvedLocalPort.Value);
                }

                var isAvailableOnWindows = resolvedLocalPort.HasValue;
                var reason = !isAvailableOnSwarm
                    ? swarmReason ?? $"TCP port {item.Port} is not available on Docker Swarm."
                    : (!isAvailableOnWindows ? $"TCP target port {desiredLocalPort} is not available on this Windows Agent." : null);

                results.Add(new CombinedPortAvailabilityResult
                {
                    NlbPort = item.Port,
                    WindowsPort = resolvedLocalPort ?? desiredLocalPort,
                    Protocol = protocol,
                    IsAvailableOnSwarm = isAvailableOnSwarm,
                    IsAvailableOnWindows = isAvailableOnWindows,
                    IsAvailable = isAvailableOnSwarm && isAvailableOnWindows,
                    Reason = reason
                });
            }
        }

        return Ok(results);
    }

    public class PortCheckRequest
    {
        public int Port { get; set; }
        public string? Protocol { get; set; } = "tcp";
    }

    public class CombinedPortCheckItem
    {
        public int Port { get; set; }
        public int? TargetPort { get; set; }
        public string? Protocol { get; set; } = "tcp";
    }

    public class CombinedPortBatchCheckRequest
    {
        public List<CombinedPortCheckItem> Ports { get; set; } = [];
        public string? ExcludeServerId { get; set; }
        public bool AutoMapTcpTargetPort { get; set; } = true;
    }

    public class CombinedPortAvailabilityResult
    {
        public int NlbPort { get; set; }
        public int WindowsPort { get; set; }
        public string Protocol { get; set; } = "tcp";
        public bool IsAvailableOnSwarm { get; set; }
        public bool IsAvailableOnWindows { get; set; }
        public bool IsAvailable { get; set; }
        public string? Reason { get; set; }
    }

    public class AllocatedPortResponse
    {
        public int Port { get; set; }
        public string Protocol { get; set; } = "tcp";
    }
}
