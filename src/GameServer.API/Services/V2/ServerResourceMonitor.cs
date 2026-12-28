using Docker.DotNet.Models;
using GameServer.API.Interfaces;
using GameServer.API.Models;
using GameServer.API.Repositories.V2;

namespace GameServer.API.Services.V2;

/// <summary>
/// V2-compatible resource monitor that aggregates Docker Swarm service state
/// with real-time container statistics from Node Agents.
/// </summary>
public sealed class ServerResourceMonitor : IServerResourceMonitor
{
    private readonly IServiceOperations _serviceOperations;
    private readonly INodeAgentDiscovery _nodeAgentDiscovery;
    private readonly GameServerQueryService _gameServerQueryService;
    private readonly ILogger<ServerResourceMonitor> _logger;
    private readonly IGameTypeRepository? _gameTypeRepository;

    public ServerResourceMonitor(
        IServiceOperations serviceOperations,
        INodeAgentDiscovery nodeAgentDiscovery,
        GameServerQueryService gameServerQueryService,
        ILogger<ServerResourceMonitor> logger,
        IGameTypeRepository? gameTypeRepository = null)
    {
        _serviceOperations = serviceOperations;
        _nodeAgentDiscovery = nodeAgentDiscovery;
        _gameServerQueryService = gameServerQueryService;
        _logger = logger;
        _gameTypeRepository = gameTypeRepository;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ServerResourceUsage> StreamResourceUsageAsync(
        string serverId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        var server = await _gameServerQueryService.GetByServerIdAsync(serverId, cancellationToken).ConfigureAwait(false);
        if (server == null)
        {
            _logger.LogWarning("Cannot stream resources: server {ServerId} not found in V2 repository", serverId);
            yield break;
        }

        var serviceName = server.ServiceName;
        var isWindowsServer = await IsWindowsGameTypeAsync(server.GameTypeRevisionId).ConfigureAwait(false);

        while (!cancellationToken.IsCancellationRequested)
        {
            var usage = await GetSnapshotInternalAsync(serverId, serviceName, isWindowsServer, cancellationToken).ConfigureAwait(false);
            if (usage != null)
            {
                yield return usage;
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }
        }
    }

    /// <inheritdoc />
    public async Task<ServerResourceUsage?> GetSnapshotAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        var server = await _gameServerQueryService.GetByServerIdAsync(serverId, cancellationToken).ConfigureAwait(false);
        if (server == null)
        {
            _logger.LogWarning("Cannot get resource snapshot: server {ServerId} not found in V2 repository", serverId);
            return null;
        }

        var isWindowsServer = await IsWindowsGameTypeAsync(server.GameTypeRevisionId).ConfigureAwait(false);
        return await GetSnapshotInternalAsync(serverId, server.ServiceName, isWindowsServer, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> IsWindowsGameTypeAsync(int gameTypeRevisionId)
    {
        if (_gameTypeRepository is null)
        {
            return false;
        }

        try
        {
            var gameTypes = await _gameTypeRepository.GetAllAsync(includeInactive: true).ConfigureAwait(false);
            var owner = gameTypes.FirstOrDefault(gt => gt.Revisions.Any(r => r.Id == gameTypeRevisionId));
            return string.Equals(owner?.Type, "windows", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private async Task<ServerResourceUsage?> GetSnapshotInternalAsync(
        string serverId,
        string serviceName,
        bool isWindowsServer,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var agent = await _nodeAgentDiscovery.GetAgentForServerAsync(serverId).ConfigureAwait(false);
            if (agent != null && string.Equals(agent.HostType, "windows", StringComparison.OrdinalIgnoreCase))
            {
                var winUsage = await GetWindowsServerSnapshotAsync(agent, serverId, cancellationToken).ConfigureAwait(false);
                if (winUsage != null)
                {
                    return winUsage;
                }
            }

            if (isWindowsServer)
            {
                // Server is a Windows game server; do not query Docker Swarm services.
                // Check registered Windows agents in case the server started/stopped between heartbeats.
                var allAgents = await _nodeAgentDiscovery.DiscoverAgentsAsync().ConfigureAwait(false);
                foreach (var winAgent in allAgents.Where(a => string.Equals(a.HostType, "windows", StringComparison.OrdinalIgnoreCase)))
                {
                    if (agent != null && string.Equals(winAgent.InternalUrl, agent.InternalUrl, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var winUsage = await GetWindowsServerSnapshotAsync(winAgent, serverId, cancellationToken).ConfigureAwait(false);
                    if (winUsage != null)
                    {
                        return winUsage;
                    }
                }

                // Not active on any Windows agent -> report Stopped so status syncs accurately.
                return new ServerResourceUsage
                {
                    ServerId = serverId,
                    ServiceId = serverId,
                    Timestamp = DateTime.UtcNow,
                    DesiredReplicas = 0,
                    RunningReplicas = 0,
                    TaskCount = 0,
                    LatestTaskState = "Stopped"
                };
            }

            var services = await _serviceOperations.ListServicesAsync(
                serviceName: serviceName,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            var service = services.FirstOrDefault();
            if (service == null)
            {
                if (agent != null)
                {
                    var fallbackUsage = await GetWindowsServerSnapshotAsync(agent, serverId, cancellationToken).ConfigureAwait(false);
                    if (fallbackUsage != null)
                    {
                        return fallbackUsage;
                    }
                }

                _logger.LogDebug("Service {ServiceName} for server {ServerId} not found", serviceName, serverId);
                return null;
            }

            var tasks = await _serviceOperations.ListTasksAsync(
                new TasksListParameters
                {
                    Filters = new Dictionary<string, IDictionary<string, bool>>
                    {
                        ["service"] = new Dictionary<string, bool> { [service.ID] = true },
                        ["desired-state"] = new Dictionary<string, bool> { ["running"] = true }
                    }
                },
                cancellationToken).ConfigureAwait(false);

            var preparingTasks = tasks.Count(t => t.Status?.State is TaskState.Preparing or TaskState.Allocated or TaskState.Assigned or TaskState.Accepted or TaskState.New);
            var startingTasks = tasks.Count(t => t.Status?.State is TaskState.Starting or TaskState.Ready);
            var pendingTasks = tasks.Count(t => t.Status?.State is TaskState.Pending);
            var runningTasks = tasks.Where(t => t.Status?.State == TaskState.Running).ToList();
            var failedTasks = tasks.Count(t => t.Status?.State is TaskState.Failed or TaskState.Rejected or TaskState.Orphaned);
            var runningContainerIds = runningTasks
                .Select(t => t.Status?.ContainerStatus?.ContainerID)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!)
                .ToList();

            var activeTasks = tasks
                .Where(t => t.Status?.State is TaskState.Running or TaskState.Starting or TaskState.Ready or TaskState.Preparing)
                .OrderByDescending(t => t.Status?.State == TaskState.Running)
                .ThenByDescending(t => t.Status?.State is TaskState.Starting or TaskState.Ready)
                .ThenByDescending(t => t.UpdatedAt ?? t.CreatedAt)
                .ToList();

            var activeContainerIds = activeTasks
                .Select(t => t.Status?.ContainerStatus?.ContainerID)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id!)
                .Distinct()
                .ToList();

            var targetContainerIds = activeContainerIds.Count > 0 ? activeContainerIds : runningContainerIds;

            var latestTask = tasks.OrderByDescending(t => t.UpdatedAt ?? t.CreatedAt).FirstOrDefault();

            var desiredReplicas = (int)(service.Spec?.Mode?.Replicated?.Replicas ?? 0);
            var recentRestartTaskCount = 0;
            if (desiredReplicas > 0)
            {
                var allServiceTasks = await _serviceOperations.ListTasksAsync(
                    new TasksListParameters
                    {
                        Filters = new Dictionary<string, IDictionary<string, bool>>
                        {
                            ["service"] = new Dictionary<string, bool> { [service.ID] = true }
                        }
                    },
                    cancellationToken).ConfigureAwait(false);

                recentRestartTaskCount = CountRecentRestartTasks(
                    allServiceTasks,
                    service.CreatedAt,
                    DateTime.UtcNow,
                    RestartLoopWindow);
            }

            var usage = new ServerResourceUsage
            {
                ServerId = serverId,
                ServiceId = service.ID,
                Timestamp = DateTime.UtcNow,
                ServiceCreatedAt = service.CreatedAt,
                ServiceUpdatedAt = service.UpdatedAt,
                ServiceVersion = service.Version?.Index ?? 0,
                DesiredReplicas = desiredReplicas,
                RunningReplicas = runningTasks.Count,
                PreparingTasks = preparingTasks,
                StartingTasks = startingTasks,
                PendingTasks = pendingTasks,
                FailedTasks = failedTasks,
                RecentRestartTaskCount = recentRestartTaskCount,
                TaskCount = tasks.Count,
                TaskIds = tasks.Select(t => t.ID ?? string.Empty).ToList(),
                ContainerIds = targetContainerIds,
                LatestTaskState = latestTask?.Status?.State.ToString(),
                LatestTaskMessage = latestTask?.Status?.Message,
                LatestTaskError = latestTask?.Status?.Err,
                ServiceCpuLimitPerReplica = service.Spec?.TaskTemplate?.Resources?.Limits?.NanoCPUs is long limitNanos && limitNanos > 0
                    ? (ulong)limitNanos
                    : null,
                ServiceCpuReservationPerReplica = service.Spec?.TaskTemplate?.Resources?.Reservations?.NanoCPUs is long reservationNanos && reservationNanos > 0
                    ? (ulong)reservationNanos
                    : null,
                ServiceMemoryLimitPerReplica = service.Spec?.TaskTemplate?.Resources?.Limits?.MemoryBytes,
                ServiceMemoryReservationPerReplica = service.Spec?.TaskTemplate?.Resources?.Reservations?.MemoryBytes
            };

            await TryAttachRealTimeStatsAsync(usage, targetContainerIds, cancellationToken).ConfigureAwait(false);

            return usage;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("manager agent", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("Manager agent not currently available for resource snapshot of server {ServerId}: {Message}", serverId, ex.Message);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error getting resource snapshot for server {ServerId}", serverId);
            return null;
        }
    }

    private static readonly TimeSpan RestartLoopWindow = TimeSpan.FromMinutes(20);

    internal static int CountRecentRestartTasks(
        IEnumerable<TaskResponse>? allTasks,
        DateTime? serviceCreatedAt,
        DateTime utcNow,
        TimeSpan window)
    {
        if (allTasks is null)
        {
            return 0;
        }

        var windowStart = utcNow - window;
        var effectiveCutoff = serviceCreatedAt.HasValue && serviceCreatedAt.Value > windowStart
            ? serviceCreatedAt.Value
            : windowStart;

        return allTasks.Count(t =>
        {
            var isRestartOrFailure = t.Status?.State is TaskState.Failed
                or TaskState.Rejected
                or TaskState.Orphaned
                or TaskState.Shutdown
                or TaskState.Complete;

            if (!isRestartOrFailure)
            {
                return false;
            }

            var taskTimestamp = t.UpdatedAt ?? t.CreatedAt;
            return taskTimestamp.HasValue && taskTimestamp.Value >= effectiveCutoff;
        });
    }

    private async Task TryAttachRealTimeStatsAsync(
        ServerResourceUsage usage,
        IReadOnlyList<string> runningContainerIds,
        CancellationToken cancellationToken)
    {
        if (runningContainerIds.Count == 0)
        {
            return;
        }

        // Prefer the first running container's real-time stats for the snapshot.
        foreach (var containerId in runningContainerIds)
        {
            try
            {
                var stats = await _nodeAgentDiscovery.GetContainerStatsAsync(containerId).ConfigureAwait(false);
                if (stats != null)
                {
                    usage.RealTimeStats = stats;
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to get real-time stats for container {ContainerId} on server {ServerId}",
                    containerId, usage.ServerId);
            }
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        // Fallback: try streaming the most recent container for a single sample.
        var lastContainerId = runningContainerIds[^1];
        try
        {
            await foreach (var streamedStats in _nodeAgentDiscovery.StreamContainerStatsAsync(lastContainerId, cancellationToken).ConfigureAwait(false))
            {
                usage.RealTimeStats = streamedStats;
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when no data is available or cancellation is requested.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to stream real-time stats for container {ContainerId} on server {ServerId}",
                lastContainerId, usage.ServerId);
        }
    }

    private static async Task<ServerResourceUsage?> GetWindowsServerSnapshotAsync(
        NodeAgentEndpoint agent,
        string serverId,
        CancellationToken cancellationToken)
    {
        try
        {
            using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var url = $"{agent.InternalUrl.TrimEnd('/')}/api/servers/{Uri.EscapeDataString(serverId)}/stats";
            var response = await httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseWindowsStatsSnapshot(serverId, json);
        }
        catch
        {
            return null;
        }
    }

    internal static ServerResourceUsage ParseWindowsStatsSnapshot(string serverId, string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;

        var timestamp = root.TryGetProperty("timestamp", out var tsProp) && tsProp.TryGetDateTime(out var dt)
            ? dt
            : DateTime.UtcNow;
        var cpuPercent = root.TryGetProperty("cpuPercent", out var cpuProp) ? cpuProp.GetDouble() : 0;
        var memBytes = root.TryGetProperty("memoryWorkingSetBytes", out var memProp) ? memProp.GetInt64() : 0;
        var blockReadBytes = root.TryGetProperty("blockReadBytes", out var brProp) ? brProp.GetInt64() : 0;
        var blockWriteBytes = root.TryGetProperty("blockWriteBytes", out var bwProp) ? bwProp.GetInt64() : 0;
        var networkRxBytes = root.TryGetProperty("networkRxBytes", out var rxProp) ? rxProp.GetInt64() : 0;
        var networkTxBytes = root.TryGetProperty("networkTxBytes", out var txProp) ? txProp.GetInt64() : 0;
        var processCount = root.TryGetProperty("processCount", out var procProp) ? procProp.GetInt32() : 0;
        var threadCount = root.TryGetProperty("threadCount", out var pidsProp) ? pidsProp.GetInt32() : 0;
        var hasProcessId = root.TryGetProperty("processId", out var pidProp)
            && pidProp.ValueKind == System.Text.Json.JsonValueKind.Number
            && pidProp.TryGetInt32(out var pidVal)
            && pidVal > 0;

        string? statusString = null;
        if (root.TryGetProperty("status", out var statusProp))
        {
            statusString = statusProp.ValueKind switch
            {
                System.Text.Json.JsonValueKind.String => statusProp.GetString(),
                System.Text.Json.JsonValueKind.Number when statusProp.TryGetInt32(out var code) => code switch
                {
                    0 => "Stopped",
                    1 => "Starting",
                    2 => "Running",
                    3 => "Stopping",
                    4 => "Crashed",
                    _ => "Stopped"
                },
                _ => null
            };
        }

        bool isRunning;
        if (root.TryGetProperty("isRunning", out var isRunningProp) && isRunningProp.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
        {
            isRunning = isRunningProp.GetBoolean();
        }
        else if (!string.IsNullOrWhiteSpace(statusString))
        {
            isRunning = string.Equals(statusString, "Running", StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            // Backwards compatibility for older Windows Agent versions without status/isRunning fields.
            isRunning = hasProcessId || processCount > 0;
        }

        if (!isRunning)
        {
            return new ServerResourceUsage
            {
                ServerId = serverId,
                ServiceId = serverId,
                Timestamp = timestamp,
                DesiredReplicas = 0,
                RunningReplicas = 0,
                TaskCount = 0,
                LatestTaskState = statusString ?? "Stopped",
                RealTimeStats = null
            };
        }

        var pids = (ulong)Math.Max(0, processCount > 0 ? processCount : threadCount);

        return new ServerResourceUsage
        {
            ServerId = serverId,
            ServiceId = serverId,
            Timestamp = timestamp,
            DesiredReplicas = 1,
            RunningReplicas = 1,
            TaskCount = Math.Max(1, processCount),
            LatestTaskState = "Running",
            RealTimeStats = new ContainerStats
            {
                ContainerId = serverId,
                Timestamp = timestamp,
                CpuUsagePercent = cpuPercent,
                MemoryUsageBytes = (ulong)Math.Max(0, memBytes),
                BlockReadBytes = Math.Max(0, blockReadBytes),
                BlockWriteBytes = Math.Max(0, blockWriteBytes),
                NetworkRxBytes = Math.Max(0, networkRxBytes),
                NetworkTxBytes = Math.Max(0, networkTxBytes),
                Pids = pids
            }
        };
    }
}
