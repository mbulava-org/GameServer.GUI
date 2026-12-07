using System.Text.Json.Serialization;

namespace GameServer.API.Interfaces;

/// <summary>
/// Defines operations executed against remote Windows Host Agents.
/// </summary>
public interface IWindowsAgentOperations
{
    /// <summary>
    /// Starts a game server process on the specified Windows Agent.
    /// </summary>
    Task<WindowsProcessInfo?> StartServerAsync(string agentUrl, WindowsStartServerRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops a game server process on the specified Windows Agent.
    /// </summary>
    Task<WindowsProcessInfo?> StopServerAsync(string agentUrl, string serverId, WindowsStopServerRequest? request = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Restarts a game server process on the specified Windows Agent.
    /// </summary>
    Task<WindowsProcessInfo?> RestartServerAsync(string agentUrl, string serverId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets process details and status for a game server on the specified Windows Agent.
    /// </summary>
    Task<WindowsProcessInfo?> GetServerInfoAsync(string agentUrl, string serverId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets point-in-time process metrics for a game server on the specified Windows Agent.
    /// </summary>
    Task<WindowsProcessStats?> GetServerStatsAsync(string agentUrl, string serverId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Fetch recent log lines from a Windows game server's circular buffer (including provisioning logs).
    /// </summary>
    Task<IReadOnlyList<string>?> GetServerLogsAsync(string agentUrl, string serverId, int tail = 100, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<string>?>(null);

    /// <summary>
    /// Installs or updates a Steam dedicated server app on the specified Windows Agent via SteamCMD.
    /// </summary>
    Task<WindowsSteamCmdJobResult?> InstallOrUpdateSteamAppAsync(string agentUrl, WindowsSteamAppInstallRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Installs, updates, or enables/disables BepInEx in a Windows game server's installation directory.
    /// </summary>
    Task<WindowsBepInExInstallResult?> InstallBepInExAsync(string agentUrl, WindowsBepInExInstallRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult<WindowsBepInExInstallResult?>(null);

    /// <summary>
    /// Uploads a bundled BepInEx .zip archive stream directly from GameServer.API to the Windows Agent.
    /// </summary>
    Task<WindowsBepInExInstallResult?> InstallBepInExArchiveAsync(
        string agentUrl,
        WindowsBepInExInstallRequest request,
        Stream archiveStream,
        string fileName,
        CancellationToken cancellationToken = default)
        => Task.FromResult<WindowsBepInExInstallResult?>(null);

    /// <summary>
    /// Writes or overwrites a text file inside a server's managed directory on the specified Windows Agent.
    /// </summary>
    Task<bool> WriteServerFileAsync(string agentUrl, string serverId, string subPath, string content, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes or overwrites a text file relative to an explicit Windows root directory on the specified Windows Agent.
    /// </summary>
    Task<bool> WriteServerFileAsync(string agentUrl, string serverId, string subPath, string content, string? rootPath, CancellationToken cancellationToken = default)
        => WriteServerFileAsync(agentUrl, serverId, subPath, content, cancellationToken);

    /// <summary>
    /// Checks batch port availability on the specified Windows Agent.
    /// </summary>
    Task<IReadOnlyList<WindowsPortUsage>> CheckPortsBatchAsync(string agentUrl, IEnumerable<(int Port, string Protocol)> ports, CancellationToken cancellationToken = default);

    /// <summary>
    /// Allocates an available local port on the specified Windows Agent (used for flexible TCP NLB target mapping).
    /// </summary>
    Task<int?> AllocateLocalPortAsync(string agentUrl, string protocol = "tcp", int preferredPort = 0, CancellationToken cancellationToken = default);
}

public sealed record WindowsStartServerRequest
{
    public string ServerId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string? GameTypeKey { get; init; }
    public uint? SteamAppId { get; init; }
    public string? InstallDirectory { get; init; }
    public string ExecutablePath { get; init; } = string.Empty;
    public string? Arguments { get; init; }
    public string? WorkingDirectory { get; init; }
    public Dictionary<string, string>? EnvironmentVariables { get; init; }
    public bool AutoRestart { get; init; } = true;
    public int? RconPort { get; init; }
    public string? RconPassword { get; init; }
}

public sealed record WindowsStopServerRequest
{
    public int? GracefulTimeoutSeconds { get; init; }
    public bool Force { get; init; }
}

public sealed record WindowsProcessInfo
{
    public string ServerId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;

    [JsonConverter(typeof(WindowsProcessStatusJsonConverter))]
    public string Status { get; init; } = string.Empty;

    public int? ProcessId { get; init; }
    public DateTime? StartedAt { get; init; }
    public int? ExitCode { get; init; }
    public long MemoryWorkingSetBytes { get; init; }
    public long MemoryPrivateBytes { get; init; }
    public double CpuPercent { get; init; }
    public int RestartCount { get; init; }
}

internal sealed class WindowsProcessStatusJsonConverter : JsonConverter<string>
{
    private static readonly string[] KnownStatuses = ["Stopped", "Starting", "Running", "Stopping", "Crashed", "Updating"];

    public override string Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            System.Text.Json.JsonTokenType.String => reader.GetString() ?? string.Empty,
            System.Text.Json.JsonTokenType.Number when reader.TryGetInt32(out var index) =>
                index >= 0 && index < KnownStatuses.Length ? KnownStatuses[index] : index.ToString(System.Globalization.CultureInfo.InvariantCulture),
            System.Text.Json.JsonTokenType.Null => string.Empty,
            _ => throw new System.Text.Json.JsonException($"Unexpected token {reader.TokenType} when parsing WindowsProcessInfo.Status.")
        };
    }

    public override void Write(System.Text.Json.Utf8JsonWriter writer, string value, System.Text.Json.JsonSerializerOptions options)
    {
        writer.WriteStringValue(value);
    }
}

public sealed record WindowsProcessStats
{
    public string ServerId { get; init; } = string.Empty;
    public int? ProcessId { get; init; }
    public double CpuPercent { get; init; }
    public long MemoryWorkingSetBytes { get; init; }
    public long MemoryPrivateBytes { get; init; }
    public long BlockReadBytes { get; init; }
    public long BlockWriteBytes { get; init; }
    public long NetworkRxBytes { get; init; }
    public long NetworkTxBytes { get; init; }
    public int ProcessCount { get; init; }
    public int ThreadCount { get; init; }
    public DateTime Timestamp { get; init; } = DateTime.UtcNow;
}

public sealed record WindowsSteamAppInstallRequest
{
    public uint AppId { get; init; }
    public string? ServerId { get; init; }
    public string InstallDirectory { get; init; } = string.Empty;
    public bool Validate { get; init; } = true;
    public string? Branch { get; init; }
    public string? BetaPassword { get; init; }
    public bool AnonymousLogin { get; init; } = true;
    public string? Username { get; init; }
    public string? Password { get; init; }
    public string? SteamGuardCode { get; init; }
}

public sealed record WindowsSteamCmdJobResult
{
    public string JobId { get; init; } = string.Empty;
    public uint AppId { get; init; }
    public bool Success { get; init; }
    public int ExitCode { get; init; }
    public string Message { get; init; } = string.Empty;
    public List<string> OutputLines { get; init; } = [];
    public TimeSpan Duration { get; init; }
}

public sealed record WindowsPortUsage
{
    public int Port { get; init; }
    public string Protocol { get; init; } = "tcp";

    [JsonPropertyName("inUse")]
    public bool IsInUse { get; init; }
    public string? LocalAddress { get; init; }
}

public sealed record WindowsBepInExInstallRequest
{
    public string? ServerId { get; init; }
    public string? InstallDirectory { get; init; }
    public bool Enabled { get; init; } = true;
    public string? DownloadUrl { get; init; }
    public bool ForceReinstall { get; init; }
}

public sealed record WindowsBepInExInstallResult
{
    public bool Success { get; init; }
    public bool Installed { get; init; }
    public bool SkippedDownload { get; init; }
    public bool Enabled { get; init; }
    public string InstallDirectory { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
}
