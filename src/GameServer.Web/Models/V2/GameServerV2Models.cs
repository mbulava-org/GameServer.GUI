namespace GameServer.Web.Models.V2;

public sealed record GameServerListItem
{
    public int Id { get; init; }

    public string ServerId { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string? Description { get; init; }

    public int GameTypeRevisionId { get; init; }

    public string ServiceName { get; init; } = string.Empty;

    public string Status { get; init; } = string.Empty;

    public DateTime CreatedAt { get; init; }

    public DateTime UpdatedAt { get; init; }

    public DateTime? LastDeployedAt { get; init; }

    public DateTime? LastSeenAt { get; init; }

    public bool IsDeleted { get; init; }

    public int? CreatedByUserId { get; init; }

    public string? CreatedByUsername { get; init; }

    public string? GameTypeKey { get; init; }

    public string? GameTypeDisplayName { get; init; }

    public string? GameTypeThumbnailUrl { get; init; }

    public string? RevisionVersionTag { get; init; }

    public string? RevisionImageReference { get; init; }

    public bool IsUpdateAvailable { get; init; }

    public string? ImageDigest { get; init; }

    public string? LatestImageDigest { get; init; }

    public List<GameServerResolvedPort> ResolvedPorts { get; init; } = [];

    public List<GameServerPort> Ports { get; init; } = [];

    /// <summary>
    /// Running containers for this server (when available).
    /// </summary>
    public List<GameServerContainer> Containers { get; init; } = [];
}

public sealed record ContainerImageUpdateStatus
{
    public string ServerId { get; init; } = string.Empty;

    public string ImageReference { get; init; } = string.Empty;

    public string VersionTag { get; init; } = string.Empty;

    public string? CurrentDigest { get; init; }

    public string? LatestDigest { get; init; }

    public bool IsUpdateAvailable { get; init; }

    public DateTime LastCheckedAt { get; init; } = DateTime.UtcNow;
}

public sealed record GameServerContainer
{
    public string Id { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;
}

public sealed record GameServerDetail
{
    public int Id { get; init; }

    public string ServerId { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string? Description { get; init; }

    public int GameTypeRevisionId { get; init; }

    public string ServiceName { get; init; } = string.Empty;

    public string Status { get; init; } = string.Empty;

    public DateTime CreatedAt { get; init; }

    public DateTime UpdatedAt { get; init; }

    public DateTime? LastDeployedAt { get; init; }

    public DateTime? LastSeenAt { get; init; }

    public bool IsDeleted { get; init; }

    public int? CreatedByUserId { get; init; }

    public string? CreatedByUsername { get; init; }

    public string? GameTypeKey { get; init; }

    public string? GameTypeDisplayName { get; init; }

    public string? GameTypeDescription { get; init; }

    public string? GameTypeThumbnailUrl { get; init; }

    public string? RevisionVersionTag { get; init; }

    public string? RevisionImageReference { get; init; }

    public bool IsUpdateAvailable { get; init; }

    public string? ImageDigest { get; init; }

    public string? LatestImageDigest { get; init; }

    public ContainerImageUpdateStatus? ImageUpdateStatus { get; init; }

    public List<GameServerSetting> Settings { get; init; } = [];

    public List<GameServerPort> Ports { get; init; } = [];

    public List<GameServerResolvedPort> ResolvedPorts { get; init; } = [];

    public List<GameServerResolvedVolume> ResolvedVolumes { get; init; } = [];

    public List<GameServerResolvedWebHost> ResolvedWebHosts { get; init; } = [];

    public List<GameServerConfigurationOption> DockerVolumeOptions { get; init; } = [];

    public List<GameServerConfigurationOption> NetworkOptions { get; init; } = [];

    public List<GameServerValidationIssue> ConfigurationRules { get; init; } = [];

    /// <summary>
    /// Raw JSON descriptor list from the server's active revision declaring which
    /// GUI-side Blazor extension components should be attached as tabs. The
    /// resolver still enforces the assembly whitelist before rendering.
    /// </summary>
    public string? UiExtensionsJson { get; init; }

    /// <summary>
    /// Typed view of <see cref="UiExtensionsJson"/> as parsed by the API.
    /// </summary>
    public List<GameTypeUiExtensionDescriptor> UiExtensions { get; init; } = [];

    /// <summary>
    /// Running containers for this server (when available).
    /// </summary>
    public List<GameServerContainer> Containers { get; init; } = [];
}

public sealed record GameServerSetting
{
    public int Id { get; init; }

    public string SettingKey { get; init; } = string.Empty;

    public string? Value { get; init; }

    public string? AccessPolicy { get; init; } = "Group"; // Group, Individual

    public List<int>? AllowedUserIds { get; init; } = [];

    public bool IsMasked { get; init; } = false;
}

public sealed record GameServerResolvedPort
{
    public int ContainerPort { get; init; }

    public string Protocol { get; init; } = string.Empty;

    public int PublishedPort { get; init; }

    public bool AdvertisedPort { get; init; }

    public string? Description { get; init; }

    public int DisplayOrder { get; init; }
}

public sealed record GameServerResolvedVolume
{
    public string Usage { get; init; } = string.Empty;

    public string VolumeName { get; init; } = string.Empty;

    public string ContainerPath { get; init; } = string.Empty;

    public string Source { get; init; } = string.Empty;

    public string MountType { get; init; } = "volume";

    public bool ReadOnly { get; init; }

    public string TargetType { get; init; } = "Auto";

    public string Driver { get; init; } = "local";

    public string? DriverOptionsJson { get; init; }

    public int? OwnerUid { get; init; }

    public int? OwnerGid { get; init; }

    public string? Permissions { get; init; }

    public string InitMode { get; init; } = "none";

    public string? SeedSourcePath { get; init; }

    public bool IsProvisioned { get; init; }

    public DateTime CreatedAt { get; init; }
}

public sealed record GameServerResolvedWebHost
{
    public string Name { get; init; } = string.Empty;

    public string? Description { get; init; }

    public string? PathSegment { get; init; }

    public int? ContainerPort { get; init; }

    public string? ContainerPortVariable { get; init; }

    public string? EnabledWhen { get; init; }

    public int DisplayOrder { get; init; }
}

public sealed record GameServerConfigurationOption
{
    public string Key { get; init; } = string.Empty;

    public string DisplayName { get; init; } = string.Empty;

    public string? Description { get; init; }

    public bool Required { get; init; }

    public string? Value { get; init; }
}

public sealed record GameServerValidationIssue
{
    public string Code { get; init; } = string.Empty;

    public string Message { get; init; } = string.Empty;

    public string Scope { get; init; } = string.Empty;

    public string Severity { get; init; } = string.Empty;

    public bool IsBlocking { get; init; }
}

public sealed record GameServerResourceHistoryItem
{
    public long Id { get; init; }
    public string ServerId { get; init; } = string.Empty;
    public DateTime Timestamp { get; init; }
    public double? CpuUsagePercent { get; init; }
    public long? MemoryUsageBytes { get; init; }
    public long? MemoryLimitBytes { get; init; }
    public double? MemoryUsagePercent { get; init; }
    public long? NetworkRxBytes { get; init; }
    public long? NetworkTxBytes { get; init; }
    public long? BlockReadBytes { get; init; }
    public long? BlockWriteBytes { get; init; }
    public int DesiredReplicas { get; init; }
    public int RunningReplicas { get; init; }
    public string? ContainerId { get; init; }
}

public sealed record GameServerCalculatedResourceHistory
{
    public string ServerId { get; init; } = string.Empty;
    public DateTime? ActualFromUtc { get; init; }
    public DateTime? ActualToUtc { get; init; }
    public long? EffectiveBucketWidthMs { get; init; }
    public int MaxDataPoints { get; init; }
    public string Calculation { get; init; } = "avg";
    public int RawSampleCount { get; init; }
    public bool RatesIncomplete { get; init; }
    public bool TotalsIncomplete { get; init; }
    public IReadOnlyList<GameServerCalculatedResourceHistoryPoint> Points { get; init; } = [];
}

public sealed record GameServerCalculatedResourceHistoryPoint
{
    public DateTime Timestamp { get; init; }
    public int SampleCount { get; init; }
    public double? CpuUsagePercent { get; init; }
    public long? MemoryUsageBytes { get; init; }
    public long? MemoryLimitBytes { get; init; }
    public double? MemoryUsagePercent { get; init; }
    public double? NetworkRxKBps { get; init; }
    public double? NetworkTxKBps { get; init; }
    public double? BlockReadKBps { get; init; }
    public double? BlockWriteKBps { get; init; }
    public long? NetworkRxTotalBytes { get; init; }
    public long? NetworkTxTotalBytes { get; init; }
    public long? BlockReadTotalBytes { get; init; }
    public long? BlockWriteTotalBytes { get; init; }
}

public sealed record ServerGroupAccessRow
{
    public int GroupId { get; init; }
    public string GroupName { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string AccessLevel { get; set; } = "None"; // None, View, Edit
}

public sealed record ServerGroupAccessAssignment(
    int GroupId,
    string AccessLevel);

public sealed record SetServerGroupAccessRequest(
    IReadOnlyList<ServerGroupAccessAssignment> Groups);
