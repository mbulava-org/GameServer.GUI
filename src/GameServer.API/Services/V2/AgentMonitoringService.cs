using System.Net.Http.Json;
using System.Text.Json;
using GameServer.API.Dtos.V2;
using GameServer.API.Interfaces;
using GameServer.API.Models;
using GameServer.API.Repositories.V2;
using GameServerModel = GameServer.API.Models.V2.GameServer;

namespace GameServer.API.Services.V2;

/// <summary>
/// Aggregates registered Docker and Windows agents with live and cached host utilization metrics.
/// </summary>
public sealed class AgentMonitoringService(
    IAgentRegistry agentRegistry,
    IUdpAgentRegistry udpAgentRegistry,
    IGameServerRepository gameServerRepository,
    IHttpClientFactory httpClientFactory,
    ILogger<AgentMonitoringService> logger) : IAgentMonitoringService
{
    private static readonly TimeSpan LivePollTimeout = TimeSpan.FromSeconds(4);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<AgentsOverviewDto> GetAgentsOverviewAsync(
        bool refreshLiveMetrics = true,
        CancellationToken cancellationToken = default)
    {
        var allEndpoints = CollectUniqueAgents();
        var healthyNodeIds = agentRegistry.GetHealthyAgents()
            .Select(a => a.NodeId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var serverLookup = await LoadServerLookupAsync().ConfigureAwait(false);

        var nodeTasks = allEndpoints.Select(endpoint =>
            BuildNodeSummaryAsync(endpoint, healthyNodeIds, serverLookup, refreshLiveMetrics, cancellationToken));

        var summaries = (await Task.WhenAll(nodeTasks).ConfigureAwait(false))
            .OrderByDescending(a => a.IsHealthy)
            .ThenBy(a => a.HostType, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.NodeName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return BuildOverview(summaries);
    }

    public async Task<AgentNodeSummaryDto?> GetAgentDetailsAsync(
        string nodeId,
        bool refreshLiveMetrics = true,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            return null;
        }

        var endpoint = CollectUniqueAgents()
            .FirstOrDefault(a => string.Equals(a.NodeId, nodeId, StringComparison.OrdinalIgnoreCase));

        if (endpoint is null)
        {
            return null;
        }

        var healthyNodeIds = agentRegistry.GetHealthyAgents()
            .Select(a => a.NodeId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var serverLookup = await LoadServerLookupAsync().ConfigureAwait(false);
        return await BuildNodeSummaryAsync(endpoint, healthyNodeIds, serverLookup, refreshLiveMetrics, cancellationToken)
            .ConfigureAwait(false);
    }

    private List<NodeAgentEndpoint> CollectUniqueAgents()
    {
        var byNodeId = new Dictionary<string, NodeAgentEndpoint>(StringComparer.OrdinalIgnoreCase);

        foreach (var agent in agentRegistry.GetAllAgents())
        {
            if (!string.IsNullOrWhiteSpace(agent.NodeId))
            {
                byNodeId[agent.NodeId] = agent;
            }
        }

        foreach (var udpAgent in udpAgentRegistry.GetAllAgents())
        {
            if (!string.IsNullOrWhiteSpace(udpAgent.NodeId) && !byNodeId.ContainsKey(udpAgent.NodeId))
            {
                byNodeId[udpAgent.NodeId] = udpAgent;
            }
        }

        return byNodeId.Values.ToList();
    }

    private async Task<Dictionary<string, GameServerModel>> LoadServerLookupAsync()
    {
        try
        {
            var servers = await gameServerRepository.GetAllAsync(includeDeleted: false).ConfigureAwait(false);
            return servers
                .Where(s => !string.IsNullOrWhiteSpace(s.ServerId))
                .GroupBy(s => s.ServerId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not load V2 game servers while building agent overview.");
            return new Dictionary<string, GameServerModel>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private async Task<AgentNodeSummaryDto> BuildNodeSummaryAsync(
        NodeAgentEndpoint endpoint,
        HashSet<string> healthyNodeIds,
        Dictionary<string, GameServerModel> serverLookup,
        bool refreshLiveMetrics,
        CancellationToken cancellationToken)
    {
        var isRegisteredHealthy = healthyNodeIds.Contains(endpoint.NodeId) ||
                                  (string.IsNullOrEmpty(endpoint.ConnectionId) && endpoint.IsHealthy);

        var metrics = endpoint.LatestMetrics;
        var metricsUpdatedAt = endpoint.MetricsUpdatedAt;
        string? metricsError = null;

        if (refreshLiveMetrics && !string.IsNullOrWhiteSpace(endpoint.InternalUrl))
        {
            var (liveMetrics, pollError) = await PollAgentMetricsAsync(endpoint, cancellationToken).ConfigureAwait(false);
            if (liveMetrics is not null)
            {
                metrics = liveMetrics;
                metricsUpdatedAt = liveMetrics.CollectedAtUtc == default ? DateTime.UtcNow : liveMetrics.CollectedAtUtc;
                agentRegistry.RecordAgentMetrics(endpoint.NodeId, liveMetrics);
            }
            else if (!string.IsNullOrWhiteSpace(pollError))
            {
                metricsError = pollError;
            }
        }

        var healthStatus = ResolveHealthStatus(endpoint, isRegisteredHealthy);
        var managedServers = BuildManagedServers(endpoint, serverLookup);
        var history = agentRegistry.GetAgentMetricsHistory(endpoint.NodeId)
            .Select(h => new AgentMetricSampleDto
            {
                TimestampUtc = h.TimestampUtc,
                CpuUsagePercent = h.CpuUsagePercent,
                MemoryUsagePercent = h.MemoryUsagePercent,
                UsedMemoryBytes = h.UsedMemoryBytes,
                TotalMemoryBytes = h.TotalMemoryBytes,
                LoadAverage1m = h.LoadAverage1m
            })
            .ToList();

        return new AgentNodeSummaryDto
        {
            NodeId = endpoint.NodeId,
            NodeName = string.IsNullOrWhiteSpace(endpoint.NodeName) ? endpoint.NodeId : endpoint.NodeName,
            HostType = string.IsNullOrWhiteSpace(endpoint.HostType) ? "docker" : endpoint.HostType.ToLowerInvariant(),
            IsManagerNode = endpoint.IsManagerNode,
            IsHealthy = isRegisteredHealthy,
            HealthStatus = healthStatus,
            InternalUrl = endpoint.InternalUrl,
            AgentVersion = metrics?.AgentVersion is { Length: > 0 } mv ? mv : endpoint.AgentVersion,
            DiscoveredAtUtc = endpoint.DiscoveredAt,
            LastHeartbeatUtc = endpoint.LastHeartbeat,
            MetricsUpdatedAtUtc = metricsUpdatedAt,
            MetricsError = metricsError,
            Capabilities = endpoint.Capabilities.ToList(),
            NodeLabels = new Dictionary<string, string>(endpoint.NodeLabels, StringComparer.OrdinalIgnoreCase),
            Metrics = metrics is null ? null : MapMetricsDto(metrics),
            ManagedServers = managedServers,
            History = history
        };
    }

    private async Task<(AgentSystemMetrics? Metrics, string? Error)> PollAgentMetricsAsync(
        NodeAgentEndpoint endpoint,
        CancellationToken cancellationToken)
    {
        var isWindows = string.Equals(endpoint.HostType, "windows", StringComparison.OrdinalIgnoreCase);
        var relativePath = isWindows ? "api/system/metrics" : "system/metrics";
        var requestUrl = $"{endpoint.InternalUrl.TrimEnd('/')}/{relativePath}";

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(LivePollTimeout);

            var client = httpClientFactory.CreateClient();
            using var response = await client.GetAsync(requestUrl, timeoutCts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return (null, $"Agent returned HTTP {(int)response.StatusCode} from /{relativePath}");
            }

            var payload = await response.Content
                .ReadFromJsonAsync<AgentSystemMetrics>(JsonOptions, timeoutCts.Token)
                .ConfigureAwait(false);

            return payload is not null
                ? (payload, null)
                : (null, "Agent returned an empty metrics payload.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogDebug("Timed out polling live metrics from agent {NodeName} ({Url})", endpoint.NodeName, requestUrl);
            return (null, "Timed out polling live metrics from agent.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Failed polling live metrics from agent {NodeName} ({Url})", endpoint.NodeName, requestUrl);
            return (null, $"Could not reach agent metrics endpoint: {ex.Message}");
        }
    }

    private static string ResolveHealthStatus(NodeAgentEndpoint endpoint, bool isHealthy)
    {
        if (isHealthy)
        {
            return "Healthy";
        }

        if (!endpoint.IsHealthy)
        {
            return "Unhealthy";
        }

        return "Stale";
    }

    private static List<AgentManagedServerDto> BuildManagedServers(
        NodeAgentEndpoint endpoint,
        Dictionary<string, GameServerModel> serverLookup)
    {
        var results = new List<AgentManagedServerDto>();
        foreach (var serverId in endpoint.ManagedServerIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (serverLookup.TryGetValue(serverId, out var server))
            {
                results.Add(new AgentManagedServerDto
                {
                    ServerId = server.ServerId,
                    Name = string.IsNullOrWhiteSpace(server.Name) ? server.ServerId : server.Name,
                    Status = string.IsNullOrWhiteSpace(server.Status) ? "Running" : server.Status
                });
            }
            else
            {
                results.Add(new AgentManagedServerDto
                {
                    ServerId = serverId,
                    Name = serverId,
                    Status = "Running"
                });
            }
        }

        return results.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static AgentSystemMetricsDto MapMetricsDto(AgentSystemMetrics metrics)
    {
        return new AgentSystemMetricsDto
        {
            CollectedAtUtc = metrics.CollectedAtUtc,
            HostName = metrics.HostName,
            OsDescription = metrics.OsDescription,
            KernelVersion = metrics.KernelVersion,
            Architecture = metrics.Architecture,
            AgentVersion = metrics.AgentVersion,
            DockerVersion = metrics.DockerVersion,
            ProcessorCount = metrics.ProcessorCount,
            CpuUsagePercent = metrics.CpuUsagePercent,
            LoadAverage1m = metrics.LoadAverage1m,
            LoadAverage5m = metrics.LoadAverage5m,
            LoadAverage15m = metrics.LoadAverage15m,
            TotalMemoryBytes = metrics.TotalMemoryBytes,
            UsedMemoryBytes = metrics.UsedMemoryBytes,
            AvailableMemoryBytes = metrics.AvailableMemoryBytes,
            MemoryUsagePercent = metrics.MemoryUsagePercent,
            UptimeSeconds = metrics.UptimeSeconds,
            TotalContainers = metrics.TotalContainers,
            RunningContainers = metrics.RunningContainers,
            PausedContainers = metrics.PausedContainers,
            StoppedContainers = metrics.StoppedContainers,
            ImagesCount = metrics.ImagesCount,
            RunningManagedServers = metrics.RunningManagedServers,
            TotalManagedServers = metrics.TotalManagedServers,
            Drives = metrics.Drives.Select(d => new AgentDriveMetricsDto
            {
                Name = d.Name,
                VolumeLabel = d.VolumeLabel,
                FileSystem = d.FileSystem,
                TotalBytes = d.TotalBytes,
                UsedBytes = d.UsedBytes,
                AvailableFreeBytes = d.AvailableFreeBytes,
                UsedPercent = d.UsedPercent
            }).ToList()
        };
    }

    private static AgentsOverviewDto BuildOverview(List<AgentNodeSummaryDto> agents)
    {
        var reportingMetrics = agents.Where(a => a.Metrics is not null).Select(a => a.Metrics!).ToList();

        var totalProcessors = reportingMetrics.Sum(m => m.ProcessorCount);
        double? avgCpu = reportingMetrics.Count > 0
            ? Math.Round(reportingMetrics.Average(m => m.CpuUsagePercent), 1)
            : null;

        var totalMem = reportingMetrics.Sum(m => Math.Max(0, m.TotalMemoryBytes));
        var usedMem = reportingMetrics.Sum(m => Math.Max(0, m.UsedMemoryBytes));
        double? aggMemPercent = totalMem > 0
            ? Math.Round((double)usedMem / totalMem * 100.0, 1)
            : null;

        var allDrives = reportingMetrics.SelectMany(m => m.Drives).ToList();
        var totalStorage = allDrives.Sum(d => Math.Max(0, d.TotalBytes));
        var usedStorage = allDrives.Sum(d => Math.Max(0, d.UsedBytes));
        double? aggStoragePercent = totalStorage > 0
            ? Math.Round((double)usedStorage / totalStorage * 100.0, 1)
            : null;

        var totalManagedServers = agents
            .SelectMany(a => a.ManagedServers.Select(s => s.ServerId))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        return new AgentsOverviewDto
        {
            GeneratedAtUtc = DateTime.UtcNow,
            TotalAgents = agents.Count,
            HealthyAgents = agents.Count(a => a.IsHealthy),
            UnhealthyAgents = agents.Count(a => !a.IsHealthy),
            DockerAgents = agents.Count(a => !string.Equals(a.HostType, "windows", StringComparison.OrdinalIgnoreCase)),
            WindowsAgents = agents.Count(a => string.Equals(a.HostType, "windows", StringComparison.OrdinalIgnoreCase)),
            TotalProcessors = totalProcessors,
            AverageCpuUsagePercent = avgCpu,
            TotalMemoryBytes = totalMem,
            UsedMemoryBytes = usedMem,
            AggregateMemoryUsagePercent = aggMemPercent,
            TotalStorageBytes = totalStorage,
            UsedStorageBytes = usedStorage,
            AggregateStorageUsagePercent = aggStoragePercent,
            TotalManagedServers = totalManagedServers,
            Agents = agents
        };
    }
}
