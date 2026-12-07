using GameServer.API.Configurations;
using GameServer.API.Interfaces;
using GameServer.Docker.Constants;

namespace GameServer.API.Services.V2;

/// <summary>
/// Evaluates port availability against configured <see cref="PortAllocation"/> rules,
/// published Docker Swarm service ports, and active Traefik Windows NLB routes.
/// </summary>
public sealed class SwarmPortAvailabilityService(
    IServiceOperations serviceOperations,
    PortAllocation portAllocation,
    ITraefikWindowsNlbService traefikWindowsNlbService,
    ILogger<SwarmPortAvailabilityService> logger,
    NetworkOptions? networkOptions = null) : ISwarmPortAvailabilityService
{
    public async Task<IReadOnlyList<SwarmPortAvailabilityResult>> CheckPortsAsync(
        IEnumerable<SwarmPortCheckRequest> ports,
        string? excludeServerId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ports);
        cancellationToken.ThrowIfCancellationRequested();

        var requestList = ports.ToList();
        if (requestList.Count == 0)
        {
            return [];
        }

        var swarmOccupied = await GetSwarmServicePortKeysAsync(excludeServerId, cancellationToken).ConfigureAwait(false);
        var windowsNlbOccupied = traefikWindowsNlbService.GetActiveNlbPortKeys(excludeServerId);

        var results = new List<SwarmPortAvailabilityResult>(requestList.Count);
        foreach (var item in requestList)
        {
            var protocol = NormalizeProtocol(item.Protocol);
            var key = $"{item.Port}/{protocol}";

            var isInRange = item.Port >= portAllocation.StartPort && item.Port <= portAllocation.EndPort;
            var isReserved = portAllocation.IsPortReserved(item.Port);
            var isInUseOnSwarm = swarmOccupied.Contains(key);
            var isInUseByWindowsNlb = windowsNlbOccupied.Contains(key);

            string? reason = null;
            if (!isInRange)
            {
                reason = $"Port {item.Port}/{protocol} is outside the configured Docker Swarm allocation range ({portAllocation.StartPort}-{portAllocation.EndPort}).";
            }
            else if (isReserved)
            {
                reason = $"Port {item.Port}/{protocol} is in the reserved ports range.";
            }
            else if (isInUseOnSwarm)
            {
                reason = $"Port {item.Port}/{protocol} is already published by a Docker Swarm service.";
            }
            else if (isInUseByWindowsNlb)
            {
                reason = $"Port {item.Port}/{protocol} is already forwarded by another Windows Agent NLB route.";
            }

            results.Add(new SwarmPortAvailabilityResult(
                Port: item.Port,
                Protocol: protocol,
                IsAvailable: reason is null,
                IsInRange: isInRange,
                IsReserved: isReserved,
                IsInUseOnSwarm: isInUseOnSwarm,
                IsInUseByWindowsNlb: isInUseByWindowsNlb,
                Reason: reason));
        }

        return results;
    }

    public async Task<HashSet<string>> GetOccupiedSwarmPortKeysAsync(
        string? excludeServerId = null,
        CancellationToken cancellationToken = default)
    {
        var occupied = await GetSwarmServicePortKeysAsync(excludeServerId, cancellationToken).ConfigureAwait(false);
        foreach (var nlbKey in traefikWindowsNlbService.GetActiveNlbPortKeys(excludeServerId))
        {
            occupied.Add(nlbKey);
        }

        return occupied;
    }

    private async Task<HashSet<string>> GetSwarmServicePortKeysAsync(
        string? excludeServerId,
        CancellationToken cancellationToken)
    {
        var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var services = await serviceOperations.ListServicesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            if (services is null)
            {
                return occupied;
            }

            var traefikServiceName = networkOptions?.TraefikServiceName;
            IReadOnlySet<string>? excludedServerOwnNlbPorts = null;
            IReadOnlySet<string>? otherServersNlbPorts = null;

            if (!string.IsNullOrWhiteSpace(excludeServerId) && !string.IsNullOrWhiteSpace(traefikServiceName))
            {
                excludedServerOwnNlbPorts = traefikWindowsNlbService.GetServerNlbPortKeys(excludeServerId);
                otherServersNlbPorts = traefikWindowsNlbService.GetActiveNlbPortKeys(excludeServerId);
            }

            foreach (var service in services)
            {
                string? serviceServerId = null;
                if (service.Spec?.Labels is not null)
                {
                    if (service.Spec.Labels.TryGetValue(ServiceLabels.ServerId, out var labelId))
                    {
                        serviceServerId = labelId;
                    }
                    else if (service.Spec.Labels.TryGetValue(SwarmWindowsProxyNlbService.ProxyServerIdLabelKey, out var proxyServerId))
                    {
                        serviceServerId = proxyServerId;
                    }
                }

                if (!string.IsNullOrWhiteSpace(excludeServerId) &&
                    string.Equals(serviceServerId, excludeServerId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var isTraefikService = !string.IsNullOrWhiteSpace(traefikServiceName) &&
                    string.Equals(service.Spec?.Name, traefikServiceName, StringComparison.OrdinalIgnoreCase);

                foreach (var endpointPort in service.Endpoint?.Ports ?? [])
                {
                    if (endpointPort.PublishedPort > 0)
                    {
                        var portKey = $"{endpointPort.PublishedPort}/{NormalizeProtocol(endpointPort.Protocol)}";

                        // Do not treat the Traefik entrypoint owned exclusively by excludeServerId as a self-conflict.
                        if (isTraefikService &&
                            excludedServerOwnNlbPorts is not null &&
                            excludedServerOwnNlbPorts.Contains(portKey) &&
                            (otherServersNlbPorts is null || !otherServersNlbPorts.Contains(portKey)))
                        {
                            continue;
                        }

                        occupied.Add(portKey);
                    }
                }
            }
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "Could not query Docker Swarm services for occupied ports; falling back to configured port range and active NLB routes");
        }

        return occupied;
    }

    private static string NormalizeProtocol(string? protocol) =>
        string.Equals(protocol, "udp", StringComparison.OrdinalIgnoreCase) ? "udp" : "tcp";
}
