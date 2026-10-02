using GameServerModel = GameServer.API.Models.V2.GameServer;
using GameServerSettingModel = GameServer.API.Models.V2.GameServerSetting;
using GameServerVolumeModel = GameServer.API.Models.V2.GameServerVolume;
using Microsoft.EntityFrameworkCore;
using DataV2 = GameServer.API.Data.V2;

namespace GameServer.API.Repositories.V2;

public class GameServerRepository(DataV2.GameServerV2DbContext context, ILogger<GameServerRepository> logger)
    : IGameServerRepository
{
    public async Task<List<GameServerModel>> GetAllAsync(bool includeDeleted = false)
    {
        var query = QueryServers();
        if (!includeDeleted)
        {
            query = query.Where(x => !x.IsDeleted);
        }

        var entities = await query.OrderBy(x => x.Name).ToListAsync();
        return entities.Select(MapToModel).ToList();
    }

    public async Task<GameServerModel?> GetByIdAsync(int id)
    {
        var entity = await QueryServers().FirstOrDefaultAsync(x => x.Id == id);
        return entity is null ? null : MapToModel(entity);
    }

    public async Task<GameServerModel?> GetByServerIdAsync(string serverId)
    {
        var entity = await QueryServers().FirstOrDefaultAsync(x => x.ServerId == serverId);
        return entity is null ? null : MapToModel(entity);
    }

    public async Task<GameServerModel> CreateAsync(GameServerModel server)
    {
        Validate(server);

        var entity = new DataV2.GameServerEntity
        {
            ServerId = server.ServerId,
            Name = server.Name,
            Description = server.Description,
            GameTypeRevisionId = server.GameTypeRevisionId,
            ServiceName = server.ServiceName,
            Status = server.Status,
            CreatedByUserId = server.CreatedByUserId,
            CreatedAt = server.CreatedAt == default ? DateTime.UtcNow : server.CreatedAt,
            UpdatedAt = server.UpdatedAt == default ? DateTime.UtcNow : server.UpdatedAt,
            LastDeployedAt = server.LastDeployedAt,
            LastSeenAt = server.LastSeenAt,
            IsDeleted = server.IsDeleted,
            Settings = server.Settings.Select(x => new DataV2.GameServerSettingEntity
            {
                SettingKey = x.SettingKey,
                Value = x.Value,
                AccessPolicy = string.IsNullOrWhiteSpace(x.AccessPolicy) ? "Group" : x.AccessPolicy,
                AllowedUserIdsJson = x.AllowedUserIds is not null && x.AllowedUserIds.Count > 0
                    ? System.Text.Json.JsonSerializer.Serialize(x.AllowedUserIds)
                    : null
            }).ToList(),
            Volumes = server.Volumes.Select(MapVolumeToEntity).ToList(),
            Ports = server.Ports.Select(x => new DataV2.GameServerPortEntity
            {
                ContainerPort = x.ContainerPort,
                Protocol = x.Protocol,
                PublishedPort = x.PublishedPort
            }).ToList()
        };

        context.GameServers.Add(entity);
        await context.SaveChangesAsync();

        logger.LogInformation("Created V2 GameServer {ServerId}", server.ServerId);
        return await GetByIdAsync(entity.Id) ?? throw new InvalidOperationException("Failed to reload created V2 GameServer");
    }

    public async Task<GameServerModel> UpdateAsync(GameServerModel server)
    {
        Validate(server);

        var entity = await context.GameServers
            .Include(x => x.CreatedByUser)
            .Include(x => x.Settings)
            .Include(x => x.Ports)
            .Include(x => x.Volumes)
            .FirstOrDefaultAsync(x => x.Id == server.Id || x.ServerId == server.ServerId);

        if (entity is null)
        {
            throw new KeyNotFoundException($"V2 GameServer '{server.ServerId}' was not found");
        }

        entity.Name = server.Name;
        entity.Description = server.Description;
        entity.GameTypeRevisionId = server.GameTypeRevisionId;
        entity.ServiceName = server.ServiceName;
        entity.Status = server.Status;
        entity.LastDeployedAt = server.LastDeployedAt;
        entity.LastSeenAt = server.LastSeenAt;
        entity.IsDeleted = server.IsDeleted;

        // Reconcile Settings in-place to prevent unique index (GameServerId, SettingKey) collision
        var incomingSettingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var setting in server.Settings)
        {
            incomingSettingKeys.Add(setting.SettingKey);
            var existingSetting = entity.Settings.FirstOrDefault(s =>
                string.Equals(s.SettingKey, setting.SettingKey, StringComparison.OrdinalIgnoreCase));

            if (existingSetting is not null)
            {
                existingSetting.Value = setting.Value;
                if (!string.IsNullOrWhiteSpace(setting.AccessPolicy))
                {
                    existingSetting.AccessPolicy = setting.AccessPolicy;
                }
                if (setting.AllowedUserIds is not null)
                {
                    existingSetting.AllowedUserIdsJson = setting.AllowedUserIds.Count > 0
                        ? System.Text.Json.JsonSerializer.Serialize(setting.AllowedUserIds)
                        : null;
                }
            }
            else
            {
                entity.Settings.Add(new DataV2.GameServerSettingEntity
                {
                    GameServerId = entity.Id,
                    SettingKey = setting.SettingKey,
                    Value = setting.Value,
                    AccessPolicy = string.IsNullOrWhiteSpace(setting.AccessPolicy) ? "Group" : setting.AccessPolicy,
                    AllowedUserIdsJson = setting.AllowedUserIds is not null && setting.AllowedUserIds.Count > 0
                        ? System.Text.Json.JsonSerializer.Serialize(setting.AllowedUserIds)
                        : null
                });
            }
        }

        var settingsToRemove = entity.Settings
            .Where(s => !incomingSettingKeys.Contains(s.SettingKey))
            .ToList();
        foreach (var setting in settingsToRemove)
        {
            entity.Settings.Remove(setting);
        }

        // Reconcile Ports in-place
        var incomingPortKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var port in server.Ports)
        {
            var portKey = $"{port.ContainerPort}/{port.Protocol}";
            incomingPortKeys.Add(portKey);
            var existingPort = entity.Ports.FirstOrDefault(p =>
                p.ContainerPort == port.ContainerPort &&
                string.Equals(p.Protocol, port.Protocol, StringComparison.OrdinalIgnoreCase));

            if (existingPort is not null)
            {
                existingPort.PublishedPort = port.PublishedPort;
            }
            else
            {
                entity.Ports.Add(new DataV2.GameServerPortEntity
                {
                    GameServerId = entity.Id,
                    ContainerPort = port.ContainerPort,
                    Protocol = port.Protocol,
                    PublishedPort = port.PublishedPort
                });
            }
        }

        var portsToRemove = entity.Ports
            .Where(p => !incomingPortKeys.Contains($"{p.ContainerPort}/{p.Protocol}"))
            .ToList();
        foreach (var port in portsToRemove)
        {
            entity.Ports.Remove(port);
        }

        // Reconcile Volumes in-place
        foreach (var incoming in server.Volumes)
        {
            var existingVolume = entity.Volumes.FirstOrDefault(v =>
                string.Equals(v.ContainerPath, incoming.ContainerPath, StringComparison.OrdinalIgnoreCase));

            if (existingVolume is null)
            {
                entity.Volumes.Add(MapVolumeToEntity(incoming, entity.Id));
            }
            else
            {
                existingVolume.Usage = incoming.Usage;
                existingVolume.VolumeName = incoming.VolumeName;
                existingVolume.MountType = incoming.MountType;
                existingVolume.ReadOnly = incoming.ReadOnly;
                existingVolume.TargetType = string.IsNullOrWhiteSpace(incoming.TargetType) ? "Auto" : incoming.TargetType;
                existingVolume.DriverOptionsJson = incoming.DriverOptionsJson;
                existingVolume.IsProvisioned = incoming.IsProvisioned;
            }
        }

        await context.SaveChangesAsync();

        logger.LogInformation("Updated V2 GameServer {ServerId}", entity.ServerId);
        return await GetByIdAsync(entity.Id) ?? throw new InvalidOperationException("Failed to reload updated V2 GameServer");
    }

    public async Task UpdateStatusAsync(string serverId, string status)
    {
        var entity = await context.GameServers.FirstOrDefaultAsync(x => x.ServerId == serverId);
        if (entity is null)
        {
            throw new KeyNotFoundException($"V2 GameServer '{serverId}' was not found");
        }

        entity.Status = status;
        await context.SaveChangesAsync();
        logger.LogInformation("Updated status of V2 GameServer {ServerId} to {Status}", serverId, status);
    }

    public async Task DeleteAsync(string serverId, bool softDelete = true)
    {
        var entity = await context.GameServers.FirstOrDefaultAsync(x => x.ServerId == serverId);
        if (entity is null)
        {
            return;
        }

        if (softDelete)
        {
            entity.IsDeleted = true;
        }
        else
        {
            context.GameServers.Remove(entity);
        }

        await context.SaveChangesAsync();
        logger.LogInformation("Deleted V2 GameServer {ServerId} (softDelete: {SoftDelete})", serverId, softDelete);
    }

    private IQueryable<DataV2.GameServerEntity> QueryServers()
    {
        return context.GameServers
            .Include(x => x.CreatedByUser)
            .Include(x => x.Settings)
            .Include(x => x.Volumes)
            .Include(x => x.Ports)
            .AsSplitQuery()
            .AsQueryable();
    }

    private static DataV2.GameServerVolumeEntity MapVolumeToEntity(GameServerVolumeModel model, int gameServerId = 0)
    {
        return new DataV2.GameServerVolumeEntity
        {
            GameServerId = gameServerId,
            Usage = model.Usage,
            ContainerPath = model.ContainerPath,
            VolumeName = model.VolumeName,
            MountType = model.MountType.ToString().ToLowerInvariant(),
            ReadOnly = model.ReadOnly,
            TargetType = string.IsNullOrWhiteSpace(model.TargetType) ? "Auto" : model.TargetType,
            DriverOptionsJson = model.DriverOptionsJson,
            IsProvisioned = model.IsProvisioned,
            CreatedAt = model.CreatedAt == default ? DateTime.UtcNow : model.CreatedAt
        };
    }

    private static GameServerVolumeModel MapVolumeToModel(DataV2.GameServerVolumeEntity entity)
    {
        return new GameServerVolumeModel
        {
            Id = entity.Id,
            GameServerId = entity.GameServerId,
            Usage = entity.Usage,
            ContainerPath = entity.ContainerPath,
            VolumeName = entity.VolumeName,
            MountType = entity.MountType,
            ReadOnly = entity.ReadOnly,
            TargetType = string.IsNullOrWhiteSpace(entity.TargetType) ? "Auto" : entity.TargetType,
            DriverOptionsJson = entity.DriverOptionsJson,
            IsProvisioned = entity.IsProvisioned,
            CreatedAt = entity.CreatedAt
        };
    }

    private static void Validate(GameServerModel server)
    {
        if (string.IsNullOrWhiteSpace(server.ServerId))
        {
            throw new InvalidOperationException("ServerId is required");
        }

        if (string.IsNullOrWhiteSpace(server.Name))
        {
            throw new InvalidOperationException("Name is required");
        }

        if (server.GameTypeRevisionId <= 0)
        {
            throw new InvalidOperationException("GameTypeRevisionId is required");
        }

        if (string.IsNullOrWhiteSpace(server.ServiceName))
        {
            throw new InvalidOperationException("ServiceName is required");
        }
    }

    private static GameServerModel MapToModel(DataV2.GameServerEntity entity)
    {
        return new GameServerModel
        {
            Id = entity.Id,
            ServerId = entity.ServerId,
            Name = entity.Name,
            Description = entity.Description,
            GameTypeRevisionId = entity.GameTypeRevisionId,
            ServiceName = entity.ServiceName,
            Status = entity.Status,
            CreatedByUserId = entity.CreatedByUserId,
            CreatedByUsername = entity.CreatedByUser?.Username,
            CreatedAt = entity.CreatedAt,
            UpdatedAt = entity.UpdatedAt,
            LastDeployedAt = entity.LastDeployedAt,
            LastSeenAt = entity.LastSeenAt,
            IsDeleted = entity.IsDeleted,
            Settings = entity.Settings.OrderBy(x => x.SettingKey).Select(x => new GameServerSettingModel
            {
                Id = x.Id,
                SettingKey = x.SettingKey,
                Value = x.Value,
                AccessPolicy = x.AccessPolicy ?? "Group",
                AllowedUserIds = DeserializeUserIds(x.AllowedUserIdsJson)
            }).ToList(),
            Volumes = entity.Volumes.OrderBy(x => x.CreatedAt).Select(MapVolumeToModel).ToList(),
            Ports = entity.Ports.OrderBy(x => x.ContainerPort).Select(x => new GameServer.API.Models.V2.GameServerPort
            {
                Id = x.Id,
                ContainerPort = x.ContainerPort,
                Protocol = x.Protocol,
                PublishedPort = x.PublishedPort
            }).ToList()
        };
    }

    private static List<int> DeserializeUserIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<int>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }
}
