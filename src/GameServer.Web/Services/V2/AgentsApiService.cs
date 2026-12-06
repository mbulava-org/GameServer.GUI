using GameServer.API.Client;
using GameServer.Web.Models.V2;

namespace GameServer.Web.Services.V2;

public sealed class AgentsApiService(
    IHttpClientFactory httpClientFactory,
    Configurations.GameServerDockerApi apiOptions,
    Services.Auth.JwtAuthenticationStateProvider? authStateProvider = null,
    IAgentsApi? agentsApi = null) : IAgentsApiService
{
    public async Task<AgentsOverview> GetOverviewAsync(bool refresh = true, CancellationToken cancellationToken = default)
    {
        var api = await ResolveClientAsync().ConfigureAwait(false);
        var dto = await api.GetOverviewAsync(refresh, cancellationToken).ConfigureAwait(false);
        return MapOverview(dto);
    }

    public async Task<AgentNodeSummary?> GetAgentAsync(string nodeId, bool refresh = true, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);

        var api = await ResolveClientAsync().ConfigureAwait(false);
        try
        {
            var dto = await api.GetAgentAsync(nodeId, refresh, cancellationToken).ConfigureAwait(false);
            return MapNode(dto);
        }
        catch (AgentsApiException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
    }

    private async Task<IAgentsApi> ResolveClientAsync()
    {
        if (agentsApi is not null)
        {
            return agentsApi;
        }

        var baseUri = apiOptions.BaseUri;
        if (string.IsNullOrWhiteSpace(baseUri))
        {
            throw new InvalidOperationException("GameServerDockerApi:BaseUri must be configured.");
        }

        var client = httpClientFactory.CreateClient("GameServerApi");
        if (!baseUri.EndsWith('/'))
        {
            baseUri += "/";
        }

        client.BaseAddress = new Uri(baseUri);

        if (authStateProvider is not null)
        {
            var token = await authStateProvider.GetTokenAsync().ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(token))
            {
                client.DefaultRequestHeaders.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            }
        }

        return new AgentsApi(client);
    }

    private static AgentsOverview MapOverview(AgentsOverviewDto? dto)
    {
        if (dto is null)
        {
            return new AgentsOverview();
        }

        return new AgentsOverview
        {
            GeneratedAtUtc = dto.GeneratedAtUtc.UtcDateTime,
            TotalAgents = dto.TotalAgents,
            HealthyAgents = dto.HealthyAgents,
            UnhealthyAgents = dto.UnhealthyAgents,
            DockerAgents = dto.DockerAgents,
            WindowsAgents = dto.WindowsAgents,
            TotalProcessors = dto.TotalProcessors,
            AverageCpuUsagePercent = dto.AverageCpuUsagePercent,
            TotalMemoryBytes = dto.TotalMemoryBytes,
            UsedMemoryBytes = dto.UsedMemoryBytes,
            AggregateMemoryUsagePercent = dto.AggregateMemoryUsagePercent,
            TotalStorageBytes = dto.TotalStorageBytes,
            UsedStorageBytes = dto.UsedStorageBytes,
            AggregateStorageUsagePercent = dto.AggregateStorageUsagePercent,
            TotalManagedServers = dto.TotalManagedServers,
            Agents = dto.Agents?.Select(MapNode).ToList() ?? []
        };
    }

    private static AgentNodeSummary MapNode(AgentNodeSummaryDto dto)
    {
        return new AgentNodeSummary
        {
            NodeId = dto.NodeId ?? string.Empty,
            NodeName = dto.NodeName ?? string.Empty,
            HostType = dto.HostType ?? "docker",
            IsManagerNode = dto.IsManagerNode,
            IsHealthy = dto.IsHealthy,
            HealthStatus = dto.HealthStatus ?? "Unknown",
            InternalUrl = dto.InternalUrl ?? string.Empty,
            AgentVersion = dto.AgentVersion,
            DiscoveredAtUtc = dto.DiscoveredAtUtc.UtcDateTime,
            LastHeartbeatUtc = dto.LastHeartbeatUtc.UtcDateTime,
            MetricsUpdatedAtUtc = dto.MetricsUpdatedAtUtc?.UtcDateTime,
            MetricsError = dto.MetricsError,
            Capabilities = dto.Capabilities?.ToList() ?? [],
            NodeLabels = dto.NodeLabels is not null
                ? new Dictionary<string, string>(dto.NodeLabels, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            Metrics = dto.Metrics is null ? null : MapMetrics(dto.Metrics),
            ManagedServers = dto.ManagedServers?.Select(s => new AgentManagedServer
            {
                ServerId = s.ServerId ?? string.Empty,
                Name = s.Name ?? string.Empty,
                Status = s.Status ?? string.Empty
            }).ToList() ?? [],
            History = dto.History?.Select(h => new AgentMetricSample
            {
                TimestampUtc = h.TimestampUtc.UtcDateTime,
                CpuUsagePercent = h.CpuUsagePercent,
                MemoryUsagePercent = h.MemoryUsagePercent,
                UsedMemoryBytes = h.UsedMemoryBytes,
                TotalMemoryBytes = h.TotalMemoryBytes,
                LoadAverage1m = h.LoadAverage1m
            }).ToList() ?? []
        };
    }

    private static AgentSystemMetrics MapMetrics(AgentSystemMetricsDto dto)
    {
        return new AgentSystemMetrics
        {
            CollectedAtUtc = dto.CollectedAtUtc.UtcDateTime,
            HostName = dto.HostName ?? string.Empty,
            OsDescription = dto.OsDescription ?? string.Empty,
            KernelVersion = dto.KernelVersion,
            Architecture = dto.Architecture ?? string.Empty,
            AgentVersion = dto.AgentVersion ?? string.Empty,
            DockerVersion = dto.DockerVersion,
            ProcessorCount = dto.ProcessorCount,
            CpuUsagePercent = dto.CpuUsagePercent,
            LoadAverage1m = dto.LoadAverage1m,
            LoadAverage5m = dto.LoadAverage5m,
            LoadAverage15m = dto.LoadAverage15m,
            TotalMemoryBytes = dto.TotalMemoryBytes,
            UsedMemoryBytes = dto.UsedMemoryBytes,
            AvailableMemoryBytes = dto.AvailableMemoryBytes,
            MemoryUsagePercent = dto.MemoryUsagePercent,
            UptimeSeconds = dto.UptimeSeconds,
            TotalContainers = dto.TotalContainers,
            RunningContainers = dto.RunningContainers,
            PausedContainers = dto.PausedContainers,
            StoppedContainers = dto.StoppedContainers,
            ImagesCount = dto.ImagesCount,
            RunningManagedServers = dto.RunningManagedServers,
            TotalManagedServers = dto.TotalManagedServers,
            Drives = dto.Drives?.Select(d => new AgentDriveMetrics
            {
                Name = d.Name ?? string.Empty,
                VolumeLabel = d.VolumeLabel ?? string.Empty,
                FileSystem = d.FileSystem ?? string.Empty,
                TotalBytes = d.TotalBytes,
                UsedBytes = d.UsedBytes,
                AvailableFreeBytes = d.AvailableFreeBytes,
                UsedPercent = d.UsedPercent
            }).ToList() ?? []
        };
    }
}
