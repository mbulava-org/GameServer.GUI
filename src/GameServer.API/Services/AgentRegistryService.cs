using GameServer.Docker.Constants;
using GameServer.API.Interfaces;
using GameServer.API.Models;
using Microsoft.Extensions.Configuration;
using System.Collections.Concurrent;

namespace GameServer.API.Services
{
    /// <summary>
    /// In-memory registry for agent connections and container mappings.
    /// Agents register themselves via SignalR and send periodic heartbeats.
    /// This eliminates the need to query Docker Swarm for container-to-node mappings.
    /// </summary>
    public class AgentRegistryService : IAgentRegistry
    {
        private readonly TimeSpan _heartbeatTimeout;
        private readonly ILogger<AgentRegistryService> _logger;

        private const int MaxMetricHistorySamples = 60;

        // connectionId → NodeAgentEndpoint
        private readonly ConcurrentDictionary<string, NodeAgentEndpoint> _agentsByConnection = new();

        // nodeId → connectionId (for quick lookup by node)
        private readonly ConcurrentDictionary<string, string> _connectionByNode = new();

        // containerId → connectionId (for quick container-to-agent lookup)
        private readonly ConcurrentDictionary<string, string> _containerToConnection = new();

        // nodeId → recent metric samples (ring-bounded under per-queue lock)
        private readonly ConcurrentDictionary<string, Queue<AgentSystemMetricSample>> _metricsHistoryByNode = new(StringComparer.OrdinalIgnoreCase);

        public AgentRegistryService(ILogger<AgentRegistryService> logger, IConfiguration? configuration = null)
        {
            _logger = logger;
            _heartbeatTimeout = ResolveHeartbeatTimeout(configuration);
        }

        public void RegisterAgent(AgentRegistrationInfo info, string connectionId)
        {
            var endpoint = new NodeAgentEndpoint
            {
                NodeId = info.NodeId,
                NodeName = info.NodeName,
                InternalUrl = info.InternalUrl,
                DiscoveredAt = info.RegisteredAt,
                LastHeartbeat = DateTime.UtcNow,
                IsHealthy = true,
                ConnectionId = connectionId,
                TaskId = string.Empty, // Not used in registration-based system
                ContainerId = string.Empty, // Agent's own container ID not needed
                IsManagerNode = info.IsManagerNode,
                HostType = string.IsNullOrWhiteSpace(info.HostType) ? "docker" : info.HostType.Trim().ToLowerInvariant(),
                Capabilities = info.Capabilities != null ? new List<string>(info.Capabilities) : new List<string>(),
                NodeLabels = info.NodeLabels ?? new(StringComparer.OrdinalIgnoreCase),
                AgentVersion = string.IsNullOrWhiteSpace(info.AgentVersion) ? null : info.AgentVersion.Trim()
            };

            _agentsByConnection[connectionId] = endpoint;
            _connectionByNode[info.NodeId] = connectionId;

            _logger.LogInformation(
                "Agent registered: Node={NodeName} ({NodeId}), ConnectionId={ConnectionId}, Url={Url}, HostType={HostType}, Capabilities={Capabilities}, Manager={IsManager}",
                info.NodeName,
                info.NodeId,
                connectionId,
                info.InternalUrl,
                endpoint.HostType,
                string.Join(", ", endpoint.Capabilities),
                info.IsManagerNode);
        }

        public void UpdateAgentHeartbeat(string connectionId, string health)
        {
            if (!_agentsByConnection.TryGetValue(connectionId, out var agent))
            {
                _logger.LogWarning("Received heartbeat from unknown agent: ConnectionId={ConnectionId}", connectionId);
                return;
            }

            // Update last heartbeat time
            agent.LastHeartbeat = DateTime.UtcNow;
            agent.IsHealthy = string.Equals(health, "healthy", StringComparison.OrdinalIgnoreCase);

            _logger.LogDebug(
                "Agent heartbeat: Node={NodeName} ({NodeId}), Health={Health}",
                agent.NodeName,
                agent.NodeId,
                health);
        }

        public void UpdateAgentHeartbeat(string connectionId, AgentHeartbeatInfo heartbeat)
        {
            ArgumentNullException.ThrowIfNull(heartbeat);

            if (!_agentsByConnection.TryGetValue(connectionId, out var agent))
            {
                _logger.LogWarning("Received heartbeat from unknown agent: ConnectionId={ConnectionId}", connectionId);
                return;
            }

            // Update last heartbeat time
            agent.LastHeartbeat = DateTime.UtcNow;
            agent.IsHealthy = string.Equals(heartbeat.Health, "healthy", StringComparison.OrdinalIgnoreCase);

            if (heartbeat.SystemMetrics is not null)
            {
                ApplyAgentMetrics(agent, heartbeat.SystemMetrics);
            }

            // Only replace target mappings when the heartbeat explicitly carries ContainerIds or ServerIds
            // (e.g. Windows Agent or legacy callers). Docker agents report managed containers via UpdateManagedContainers.
            if (heartbeat.ContainerIds is not null || heartbeat.ServerIds is not null)
            {
                var targetIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (heartbeat.ContainerIds != null)
                {
                    foreach (var id in heartbeat.ContainerIds.Where(s => !string.IsNullOrWhiteSpace(s)))
                    {
                        targetIds.Add(id);
                    }
                }

                if (heartbeat.ServerIds != null)
                {
                    foreach (var id in heartbeat.ServerIds.Where(s => !string.IsNullOrWhiteSpace(s)))
                    {
                        targetIds.Add(id);
                    }
                }

                ReplaceAgentTargets(connectionId, targetIds);
                agent.ManagedServerIds = targetIds.OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToList();

                _logger.LogDebug(
                    "Agent heartbeat: Node={NodeName} ({NodeId}), Health={Health}, Targets={TargetCount}",
                    agent.NodeName,
                    agent.NodeId,
                    heartbeat.Health,
                    targetIds.Count);
                return;
            }

            _logger.LogDebug(
                "Agent heartbeat: Node={NodeName} ({NodeId}), Health={Health}",
                agent.NodeName,
                agent.NodeId,
                heartbeat.Health);
        }

        public void UpdateManagedContainers(string connectionId, AgentManagedContainerSnapshot snapshot)
        {
            ArgumentNullException.ThrowIfNull(snapshot);

            if (!_agentsByConnection.TryGetValue(connectionId, out var agent))
            {
                _logger.LogWarning("Received managed-container snapshot from unknown agent: ConnectionId={ConnectionId}", connectionId);
                return;
            }

            if (!string.IsNullOrWhiteSpace(snapshot.NodeId) &&
                !string.Equals(snapshot.NodeId, agent.NodeId, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning(
                    "Ignoring managed-container snapshot with mismatched node id. ConnectionNode={ConnectionNodeId}, SnapshotNode={SnapshotNodeId}",
                    agent.NodeId,
                    snapshot.NodeId);
                return;
            }

            var validContainers = snapshot.Containers
                .Where(c =>
                    !string.IsNullOrWhiteSpace(c.ContainerId) &&
                    !string.IsNullOrWhiteSpace(c.ServerId) &&
                    string.Equals(c.ManagedLabelValue, ServiceLabels.ManagedValue, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var validContainerIds = validContainers
                .Select(c => c.ContainerId)
                .Distinct(StringComparer.Ordinal)
                .ToHashSet(StringComparer.Ordinal);

            agent.ManagedServerIds = validContainers
                .Select(c => c.ServerId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var oldContainers = _containerToConnection
                .Where(kvp => kvp.Value == connectionId)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var oldId in oldContainers)
            {
                _containerToConnection.TryRemove(oldId, out _);
            }

            foreach (var containerId in validContainerIds)
            {
                _containerToConnection[containerId] = connectionId;
            }

            _logger.LogDebug(
                "Updated managed containers for node {NodeName} ({NodeId}). Accepted={AcceptedCount}, Reported={ReportedCount}",
                agent.NodeName,
                agent.NodeId,
                validContainerIds.Count,
                snapshot.Containers.Count);
        }

        // Backward-compatible path used by tests and legacy callers that still publish container maps.
        public void UpdateAgentContainers(string connectionId, List<string> containerIds)
        {
            UpdateAgentHeartbeat(connectionId, new AgentHeartbeatInfo
            {
                ContainerIds = containerIds ?? new List<string>(),
                Health = "healthy",
                Timestamp = DateTime.UtcNow
            });
        }

        private void ReplaceAgentTargets(string connectionId, IEnumerable<string> targetIds)
        {
            var oldContainers = _containerToConnection
                .Where(kvp => kvp.Value == connectionId)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var oldId in oldContainers)
            {
                _containerToConnection.TryRemove(oldId, out _);
            }

            foreach (var id in targetIds)
            {
                _containerToConnection[id] = connectionId;
            }
        }

        public void MarkAgentDisconnected(string connectionId)
        {
            if (!_agentsByConnection.TryRemove(connectionId, out var agent))
            {
                _logger.LogDebug("Attempted to disconnect unknown agent: ConnectionId={ConnectionId}", connectionId);
                return;
            }

            // Remove node mapping
            _connectionByNode.TryRemove(agent.NodeId, out _);

            // Remove all container mappings for this agent
            var containersToRemove = _containerToConnection
                .Where(kvp => kvp.Value == connectionId)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var containerId in containersToRemove)
            {
                _containerToConnection.TryRemove(containerId, out _);
            }

            _logger.LogWarning(
                "Agent disconnected: Node={NodeName} ({NodeId}), ConnectionId={ConnectionId}, Targets={TargetCount}",
                agent.NodeName,
                agent.NodeId,
                connectionId,
                containersToRemove.Count);
        }

        public NodeAgentEndpoint? GetAgentForContainer(string containerId)
        {
            if (string.IsNullOrWhiteSpace(containerId))
            {
                return null;
            }

            if (_containerToConnection.TryGetValue(containerId, out var connectionId) &&
                _agentsByConnection.TryGetValue(connectionId, out var agent))
            {
                if (!IsAgentHealthy(agent))
                {
                    _logger.LogDebug(
                        "Mapped agent for requested container is unhealthy or stale: Node={NodeName} ({NodeId})",
                        agent.NodeName,
                        agent.NodeId);
                    return null;
                }

                _logger.LogTrace(
                    "Found agent for container {ContainerId}: Node={NodeName} ({NodeId})",
                    containerId.Substring(0, Math.Min(12, containerId.Length)),
                    agent.NodeName,
                    agent.NodeId);
                return agent;
            }

            _logger.LogDebug(
                "No agent found for container {ContainerId}. Total registered agents: {AgentCount}, Total mapped containers: {ContainerCount}",
                containerId.Substring(0, Math.Min(12, containerId.Length)),
                _agentsByConnection.Count,
                _containerToConnection.Count);
            return null;
        }

        public NodeAgentEndpoint? GetAgentForServer(string serverId)
        {
            if (string.IsNullOrWhiteSpace(serverId))
            {
                return null;
            }

            return GetAgentForContainer(serverId);
        }

        public List<NodeAgentEndpoint> GetAllAgents()
        {
            return _agentsByConnection.Values.ToList();
        }

        public List<NodeAgentEndpoint> GetHealthyAgents()
        {
            return _agentsByConnection.Values
                .Where(IsAgentHealthy)
                .ToList();
        }

        public List<NodeAgentEndpoint> GetAgentsByHostType(string hostType)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(hostType);
            return _agentsByConnection.Values
                .Where(a => string.Equals(a.HostType, hostType, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        public List<NodeAgentEndpoint> GetAgentsByCapability(string capability)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(capability);
            return _agentsByConnection.Values
                .Where(a => a.Capabilities.Contains(capability, StringComparer.OrdinalIgnoreCase))
                .ToList();
        }

        public NodeAgentEndpoint? GetAgentByNodeId(string nodeId)
        {
            if (_connectionByNode.TryGetValue(nodeId, out var connectionId) &&
                _agentsByConnection.TryGetValue(connectionId, out var agent))
            {
                return agent;
            }
            return null;
        }

        public NodeAgentEndpoint? GetAgentByConnectionId(string connectionId)
        {
            return _agentsByConnection.TryGetValue(connectionId, out var agent) ? agent : null;
        }

        public List<NodeAgentEndpoint> GetManagerAgents()
        {
            return _agentsByConnection.Values
                .Where(a => a.IsManagerNode)
                .ToList();
        }

        public NodeAgentEndpoint? GetHealthyManagerAgent()
        {
            var managerAgent = _agentsByConnection.Values
                .FirstOrDefault(a => a.IsManagerNode && IsAgentHealthy(a));

            if (managerAgent == null)
            {
                var healthyManagers = _agentsByConnection.Values
                    .Count(a => a.IsManagerNode && IsAgentHealthy(a));

                _logger.LogWarning(
                    "No healthy manager agent found. Total agents: {Total}, Manager agents: {Managers}, Healthy managers: {HealthyManagers}",
                    _agentsByConnection.Count,
                    _agentsByConnection.Values.Count(a => a.IsManagerNode),
                    healthyManagers);
            }

            return managerAgent;
        }

        public void RecordAgentMetrics(string nodeId, AgentSystemMetrics metrics)
        {
            if (string.IsNullOrWhiteSpace(nodeId) || metrics is null)
            {
                return;
            }

            var agent = GetAgentByNodeId(nodeId);
            if (agent is not null)
            {
                ApplyAgentMetrics(agent, metrics);
                return;
            }

            AppendMetricSample(nodeId, metrics);
        }

        public IReadOnlyList<AgentSystemMetricSample> GetAgentMetricsHistory(string nodeId)
        {
            if (string.IsNullOrWhiteSpace(nodeId))
            {
                return Array.Empty<AgentSystemMetricSample>();
            }

            if (!_metricsHistoryByNode.TryGetValue(nodeId, out var queue))
            {
                return Array.Empty<AgentSystemMetricSample>();
            }

            lock (queue)
            {
                return queue.ToList();
            }
        }

        private void ApplyAgentMetrics(NodeAgentEndpoint agent, AgentSystemMetrics metrics)
        {
            agent.LatestMetrics = metrics;
            agent.MetricsUpdatedAt = metrics.CollectedAtUtc == default ? DateTime.UtcNow : metrics.CollectedAtUtc;
            if (!string.IsNullOrWhiteSpace(metrics.AgentVersion))
            {
                agent.AgentVersion = metrics.AgentVersion.Trim();
            }

            AppendMetricSample(agent.NodeId, metrics);
        }

        private void AppendMetricSample(string nodeId, AgentSystemMetrics metrics)
        {
            var queue = _metricsHistoryByNode.GetOrAdd(nodeId, _ => new Queue<AgentSystemMetricSample>());
            var sampleTimestamp = metrics.CollectedAtUtc == default ? DateTime.UtcNow : metrics.CollectedAtUtc;
            var sample = new AgentSystemMetricSample
            {
                TimestampUtc = sampleTimestamp,
                CpuUsagePercent = metrics.CpuUsagePercent,
                MemoryUsagePercent = metrics.MemoryUsagePercent,
                UsedMemoryBytes = metrics.UsedMemoryBytes,
                TotalMemoryBytes = metrics.TotalMemoryBytes,
                LoadAverage1m = metrics.LoadAverage1m
            };

            lock (queue)
            {
                if (queue.Count > 0)
                {
                    var last = queue.Last();
                    if (Math.Abs((sample.TimestampUtc - last.TimestampUtc).TotalSeconds) < 1.0)
                    {
                        return;
                    }
                }

                queue.Enqueue(sample);
                while (queue.Count > MaxMetricHistorySamples)
                {
                    queue.Dequeue();
                }
            }
        }

        private bool IsAgentHealthy(NodeAgentEndpoint agent)
        {
            if (!agent.IsHealthy)
            {
                return false;
            }

            return DateTime.UtcNow - agent.LastHeartbeat <= _heartbeatTimeout;
        }

        private static TimeSpan ResolveHeartbeatTimeout(IConfiguration? configuration)
        {
            var heartbeatIntervalSeconds = configuration?.GetValue<int?>(
                $"{AgentDistributedConfigurationService.SectionName}:AgentRegistration:HeartbeatIntervalSeconds");
            var effectiveHeartbeatIntervalSeconds = Math.Max(1, heartbeatIntervalSeconds ?? 30);

            return TimeSpan.FromSeconds(Math.Max(90, effectiveHeartbeatIntervalSeconds * 2));
        }
    }
}
