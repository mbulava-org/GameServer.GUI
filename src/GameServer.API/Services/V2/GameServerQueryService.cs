using GameServer.API.Dtos.V2;
using GameServer.API.Repositories.V2;
using GameServerModel = GameServer.API.Models.V2.GameServer;
using GameTypeModel = GameServer.API.Models.V2.GameType;
using GameTypeRevisionModel = GameServer.API.Models.V2.GameTypeRevision;

namespace GameServer.API.Services.V2;

public sealed class GameServerQueryService(
    IGameServerRepository gameServerRepository,
    IGameTypeRepository gameTypeRepository,
    IGameServerResourceCollector? resourceCollector = null,
    Interfaces.IGameServerReadinessWatcherService? readinessWatcher = null,
    IServerAuthorizationService? authorizationService = null)
{
    /// <summary>
    /// Gets the V2 GameServer list payload.
    /// </summary>
    public async Task<IReadOnlyList<GameServerListItemDto>> GetListAsync(bool includeDeleted = false, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var servers = await gameServerRepository.GetAllAsync(includeDeleted).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var gameTypes = await gameTypeRepository.GetAllAsync(includeInactive: true).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var revisionIndex = BuildRevisionIndex(gameTypes);
        return servers
            .Select(server => MapListItem(server, ResolveRevisionContext(server.GameTypeRevisionId, revisionIndex)))
            .ToList();
    }

    /// <summary>
    /// Gets the V2 GameServer detail payload for a specific server id without user claims (default access).
    /// </summary>
    public Task<GameServerDetailDto?> GetByServerIdAsync(string serverId, CancellationToken cancellationToken = default)
    {
        return GetByServerIdAsync(serverId, user: null, cancellationToken);
    }

    /// <summary>
    /// Gets the V2 GameServer detail payload for a specific server id.
    /// </summary>
    public async Task<GameServerDetailDto?> GetByServerIdAsync(string serverId, System.Security.Claims.ClaimsPrincipal? user, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        cancellationToken.ThrowIfCancellationRequested();

        var server = await gameServerRepository.GetByServerIdAsync(serverId).ConfigureAwait(false);
        if (server is null)
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();

        var gameTypes = await gameTypeRepository.GetAllAsync(includeInactive: true).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var revisionIndex = BuildRevisionIndex(gameTypes);
        return MapDetail(server, ResolveRevisionContext(server.GameTypeRevisionId, revisionIndex), user);
    }

    private static Dictionary<int, RevisionContext> BuildRevisionIndex(IEnumerable<GameTypeModel> gameTypes)
    {
        ArgumentNullException.ThrowIfNull(gameTypes);

        return gameTypes
            .SelectMany(gameType => gameType.Revisions.Select(revision => new RevisionContext(gameType, revision)))
            .ToDictionary(context => context.Revision.Id);
    }

    private static RevisionContext? ResolveRevisionContext(int revisionId, IReadOnlyDictionary<int, RevisionContext> revisionIndex)
    {
        ArgumentNullException.ThrowIfNull(revisionIndex);
        return revisionIndex.TryGetValue(revisionId, out var context) ? context : null;
    }

    private string ResolveEffectiveStatus(string serverId, string fallbackStatus)
    {
        if (string.Equals(fallbackStatus, GameServerResourceCollectorService.InitializationErrorStatus, StringComparison.OrdinalIgnoreCase))
        {
            return GameServerResourceCollectorService.InitializationErrorStatus;
        }

        var cached = resourceCollector?.GetCachedUsage(serverId);
        if (cached != null && string.Equals(cached.ServiceStatus, "Stopped", StringComparison.OrdinalIgnoreCase))
        {
            return "Stopped";
        }

        if (string.Equals(fallbackStatus, "Stopped", StringComparison.OrdinalIgnoreCase)
            && (cached == null || string.IsNullOrWhiteSpace(cached.ServiceStatus)))
        {
            return "Stopped";
        }

        if (readinessWatcher?.IsServerReady(serverId) == true)
        {
            return "Available";
        }

        if (cached == null || string.IsNullOrWhiteSpace(cached.ServiceStatus))
        {
            return fallbackStatus;
        }

        if (string.Equals(fallbackStatus, "Available", StringComparison.OrdinalIgnoreCase)
            && string.Equals(cached.ServiceStatus, "Running", StringComparison.OrdinalIgnoreCase))
        {
            return "Available";
        }

        return cached.ServiceStatus;
    }

    private GameServerListItemDto MapListItem(GameServerModel server, RevisionContext? revisionContext)
    {
        ArgumentNullException.ThrowIfNull(server);

        return new GameServerListItemDto
        {
            Id = server.Id,
            ServerId = server.ServerId,
            Name = server.Name,
            Description = server.Description,
            GameTypeRevisionId = server.GameTypeRevisionId,
            ServiceName = server.ServiceName,
            Status = ResolveEffectiveStatus(server.ServerId, server.Status),
            CreatedByUserId = server.CreatedByUserId,
            CreatedByUsername = server.CreatedByUsername,
            CreatedAt = server.CreatedAt,
            UpdatedAt = server.UpdatedAt,
            LastDeployedAt = server.LastDeployedAt,
            LastSeenAt = server.LastSeenAt,
            IsDeleted = server.IsDeleted,
            GameTypeKey = revisionContext?.GameType.Key,
            GameTypeDisplayName = revisionContext?.GameType.DisplayName,
            GameTypeThumbnailUrl = revisionContext?.GameType.ThumbnailUrl,
            RevisionVersionTag = revisionContext?.Revision.VersionTag,
            RevisionImageReference = revisionContext?.Revision.ImageReference,
            Ports = server.Ports
                .OrderBy(port => port.ContainerPort)
                .Select(port => new GameServerPortDto
                {
                    ContainerPort = port.ContainerPort,
                    Protocol = port.Protocol,
                    PublishedPort = port.PublishedPort
                })
                .ToList(),
            ResolvedPorts = MapResolvedPorts(server, revisionContext)
        };
    }

    private GameServerDetailDto MapDetail(GameServerModel server, RevisionContext? revisionContext, System.Security.Claims.ClaimsPrincipal? user = null)
    {
        ArgumentNullException.ThrowIfNull(server);

        return new GameServerDetailDto
        {
            Id = server.Id,
            ServerId = server.ServerId,
            Name = server.Name,
            Description = server.Description,
            GameTypeRevisionId = server.GameTypeRevisionId,
            ServiceName = server.ServiceName,
            Status = ResolveEffectiveStatus(server.ServerId, server.Status),
            CreatedByUserId = server.CreatedByUserId,
            CreatedByUsername = server.CreatedByUsername,
            CreatedAt = server.CreatedAt,
            UpdatedAt = server.UpdatedAt,
            LastDeployedAt = server.LastDeployedAt,
            LastSeenAt = server.LastSeenAt,
            IsDeleted = server.IsDeleted,
            GameTypeKey = revisionContext?.GameType.Key,
            GameTypeDisplayName = revisionContext?.GameType.DisplayName,
            GameTypeDescription = revisionContext?.GameType.Description,
            GameTypeThumbnailUrl = revisionContext?.GameType.ThumbnailUrl,
            RevisionVersionTag = revisionContext?.Revision.VersionTag,
            RevisionImageReference = revisionContext?.Revision.ImageReference,
            Settings = server.Settings
                .OrderBy(setting => setting.SettingKey, StringComparer.OrdinalIgnoreCase)
                .Select(setting =>
                {
                    var isPassword = revisionContext?.Revision.SettingDefinitions
                        .FirstOrDefault(d => string.Equals(d.SettingKey, setting.SettingKey, StringComparison.OrdinalIgnoreCase))
                        ?.Metadata?.DataType?.Equals("password", StringComparison.OrdinalIgnoreCase) == true;

                    var canView = true;
                    if (isPassword && authorizationService is not null)
                    {
                        canView = authorizationService.CanViewPassword(user, server.CreatedByUserId, setting.AccessPolicy, setting.AllowedUserIds);
                    }

                    return new GameServerSettingDto
                    {
                        Id = setting.Id,
                        SettingKey = setting.SettingKey,
                        Value = canView ? setting.Value : "********",
                        AccessPolicy = setting.AccessPolicy,
                        AllowedUserIds = setting.AllowedUserIds,
                        IsMasked = !canView
                    };
                })
                .ToList(),
            Ports = server.Ports
                .OrderBy(port => port.ContainerPort)
                .Select(port => new GameServerPortDto
                {
                    ContainerPort = port.ContainerPort,
                    Protocol = port.Protocol,
                    PublishedPort = port.PublishedPort
                })
                .ToList(),
            ResolvedPorts = MapResolvedPorts(server, revisionContext),
            ResolvedVolumes = ResolveDetailVolumes(server, revisionContext),
            ResolvedWebHosts = revisionContext?.Revision.WebHosts
                .OrderBy(webHost => webHost.DisplayOrder)
                .Select(webHost => new GameServerResolvedWebHostDto
                {
                    Name = webHost.Name,
                    Description = webHost.Description,
                    PathSegment = webHost.PathSegment,
                    ContainerPort = webHost.ContainerPort,
                    ContainerPortVariable = webHost.ContainerPortVariable,
                    EnabledWhen = webHost.EnabledWhen,
                    DisplayOrder = webHost.DisplayOrder
                })
                .ToList()
                ?? [],
            DockerVolumeOptions = [],
            NetworkOptions = [],
            ConfigurationRules = [],
            UiExtensionsJson = revisionContext?.Revision.UiExtensionsJson,
            UiExtensions = GameTypeUiExtensionsSerializer.Parse(revisionContext?.Revision.UiExtensionsJson)
        };
    }

    private static List<GameServerResolvedPortDto> MapResolvedPorts(GameServerModel server, RevisionContext? revisionContext)
    {
        if (revisionContext?.Revision?.Ports == null)
        {
            return [];
        }

        var savedPorts = server.Ports ?? [];

        return revisionContext.Revision.Ports
            .OrderBy(port => port.DisplayOrder)
            .Select(port =>
            {
                var savedPort = savedPorts.FirstOrDefault(p =>
                    p.ContainerPort == port.ContainerPort && string.Equals(p.Protocol, port.Protocol, StringComparison.OrdinalIgnoreCase))
                    ?? savedPorts.FirstOrDefault(p => string.Equals(p.Protocol, port.Protocol, StringComparison.OrdinalIgnoreCase));

                var publishedPort = (savedPort != null && savedPort.PublishedPort > 0) ? savedPort.PublishedPort : port.ContainerPort;

                return new GameServerResolvedPortDto
                {
                    ContainerPort = port.ContainerPort,
                    Protocol = port.Protocol,
                    PublishedPort = publishedPort,
                    AdvertisedPort = port.AdvertisedPort,
                    Description = port.Description,
                    DisplayOrder = port.DisplayOrder
                };
            })
            .ToList();
    }

    private static List<GameServerResolvedVolumeDto> ResolveDetailVolumes(GameServerModel server, RevisionContext? revisionContext)
    {
        var persisted = server.Volumes
            .OrderBy(volume => volume.CreatedAt)
            .Select(MapServerVolume)
            .ToList();

        if (revisionContext is not null &&
            string.Equals(revisionContext.GameType.Type, "windows", StringComparison.OrdinalIgnoreCase))
        {
            var hasWindowsPathVolumes = persisted.Any(v =>
                string.Equals(v.MountType, WindowsServerVolumeResolver.WindowsPathMountType, StringComparison.OrdinalIgnoreCase));

            if (!hasWindowsPathVolumes)
            {
                var effectiveSettings = WindowsServerVolumeResolver.BuildEffectiveSettings(server, revisionContext.Revision);
                return WindowsServerVolumeResolver
                    .ResolveVolumeDtos(server.ServerId, revisionContext.GameType, revisionContext.Revision, effectiveSettings)
                    .ToList();
            }
        }

        return persisted;
    }

    private static GameServerResolvedVolumeDto MapServerVolume(GameServer.API.Models.V2.GameServerVolume volume)
    {
        ArgumentNullException.ThrowIfNull(volume);

        return new GameServerResolvedVolumeDto
        {
            Usage = volume.Usage,
            VolumeName = volume.VolumeName,
            ContainerPath = volume.ContainerPath,
            MountType = volume.MountType.ToString().ToLowerInvariant(),
            ReadOnly = volume.ReadOnly,
            DriverOptionsJson = volume.DriverOptionsJson,
            IsProvisioned = volume.IsProvisioned,
            CreatedAt = volume.CreatedAt
        };
    }

    private sealed record RevisionContext(GameTypeModel GameType, GameTypeRevisionModel Revision);
}
