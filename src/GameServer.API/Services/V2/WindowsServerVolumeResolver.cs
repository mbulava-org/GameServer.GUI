using System.Text.Json;
using GameServer.API.Dtos.V2;
using GameServer.API.Models.V2;
using GameServerModel = GameServer.API.Models.V2.GameServer;

namespace GameServer.API.Services.V2;

/// <summary>
/// Derives browsable <see cref="GameServerVolume"/> snapshots for Windows Agent servers
/// from GameServer settings rather than Docker mount types (NFS, GlusterFS, Docker volumes, etc.).
/// </summary>
public static class WindowsServerVolumeResolver
{
    public const string WindowsPathMountType = "windows-path";
    public const string InstanceRootToken = "{InstanceRoot}";

    public const string InstallDirectorySettingKey = "WINDOWS_INSTALL_DIRECTORY";
    public const string AskaPropertiesPathSettingKey = "ASKA_PROPERTIES_PATH";
    public const string AskaSaveDirectorySettingKey = "ASKA_SAVE_DIRECTORY";
    public const string AskaPresetsDirectorySettingKey = "ASKA_PRESETS_DIRECTORY";

    public const string GenericSavesDirectorySettingKey = "WINDOWS_SAVES_DIRECTORY";
    public const string GenericConfigDirectorySettingKey = "WINDOWS_CONFIG_DIRECTORY";

    public const string AskaDefaultSaveDirectory = @"%USERPROFILE%\AppData\LocalLow\Sand Sailor Studio\Aska\data\server";
    public const string AskaDefaultPresetsDirectory = @"%USERPROFILE%\AppData\LocalLow\Sand Sailor Studio\Aska\data\WorldCustomizationPresets";

    public static IReadOnlyList<GameServerVolume> ResolveVolumes(
        string serverId,
        GameType gameType,
        GameTypeRevision revision,
        IReadOnlyDictionary<string, string?> effectiveSettings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        ArgumentNullException.ThrowIfNull(gameType);
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(effectiveSettings);

        var now = DateTime.UtcNow;
        var volumes = new List<GameServerVolume>();
        var seenContainerPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddVolume(string containerPath, string usage, string hostPath, string settingKey, string description)
        {
            var normalizedContainer = NormalizeBrowsePath(containerPath);
            if (!seenContainerPaths.Add(normalizedContainer))
            {
                return;
            }

            var effectiveHostPath = string.IsNullOrWhiteSpace(hostPath) ? InstanceRootToken : hostPath.Trim();
            var optionsJson = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["hostPath"] = effectiveHostPath,
                ["settingKey"] = settingKey,
                ["description"] = description
            });

            volumes.Add(new GameServerVolume
            {
                GameServerId = 0,
                Usage = usage,
                ContainerPath = normalizedContainer,
                VolumeName = effectiveHostPath,
                MountType = WindowsPathMountType,
                ReadOnly = false,
                TargetType = "Folder",
                DriverOptionsJson = optionsJson,
                IsProvisioned = true,
                CreatedAt = now
            });
        }

        var installDir = GetTrimmedOrNull(effectiveSettings, InstallDirectorySettingKey);
        var serverRootPath = installDir ?? InstanceRootToken;

        if (WindowsServerLaunchPlanner.IsAskaGameType(gameType, revision, effectiveSettings))
        {
            AddVolume(
                containerPath: "/server",
                usage: "server",
                hostPath: serverRootPath,
                settingKey: InstallDirectorySettingKey,
                description: "ASKA Dedicated Server installation directory (AskaServer.exe, logs, and default server properties.txt).");

            var (configRoot, _) = ResolveAskaPropertiesLocation(installDir, effectiveSettings);
            if (!string.Equals(configRoot, serverRootPath, StringComparison.OrdinalIgnoreCase))
            {
                AddVolume(
                    containerPath: "/config",
                    usage: "config",
                    hostPath: configRoot,
                    settingKey: AskaPropertiesPathSettingKey,
                    description: "Directory containing ASKA's server properties.txt configuration file.");
            }

            var saveDir = GetTrimmedOrNull(effectiveSettings, AskaSaveDirectorySettingKey) ?? AskaDefaultSaveDirectory;
            AddVolume(
                containerPath: "/saves",
                usage: "saves",
                hostPath: saveDir,
                settingKey: AskaSaveDirectorySettingKey,
                description: "ASKA world save directory (savegame_* folders, Unity LocalLow by default).");

            var presetsDir = GetTrimmedOrNull(effectiveSettings, AskaPresetsDirectorySettingKey) ?? AskaDefaultPresetsDirectory;
            AddVolume(
                containerPath: "/presets",
                usage: "config",
                hostPath: presetsDir,
                settingKey: AskaPresetsDirectorySettingKey,
                description: "ASKA custom world customization presets directory (used when mode = custom).");

            AddBepInExVolumesIfEnabled(AddVolume, serverRootPath, effectiveSettings);

            return volumes;
        }

        // Generic Windows Agent server fallback (until additional game-specific mappings are added).
        AddVolume(
            containerPath: "/server",
            usage: "server",
            hostPath: serverRootPath,
            settingKey: InstallDirectorySettingKey,
            description: "Windows game server installation root directory.");

        var genericConfig = GetTrimmedOrNull(effectiveSettings, GenericConfigDirectorySettingKey);
        if (!string.IsNullOrWhiteSpace(genericConfig))
        {
            AddVolume(
                containerPath: "/config",
                usage: "config",
                hostPath: genericConfig,
                settingKey: GenericConfigDirectorySettingKey,
                description: "Windows game server configuration directory.");
        }

        var genericSaves = GetTrimmedOrNull(effectiveSettings, GenericSavesDirectorySettingKey);
        if (!string.IsNullOrWhiteSpace(genericSaves))
        {
            AddVolume(
                containerPath: "/saves",
                usage: "saves",
                hostPath: genericSaves,
                settingKey: GenericSavesDirectorySettingKey,
                description: "Windows game server saves directory.");
        }

        AddBepInExVolumesIfEnabled(AddVolume, serverRootPath, effectiveSettings);

        return volumes;
    }

    private static void AddBepInExVolumesIfEnabled(
        Action<string, string, string, string, string> addVolume,
        string serverRootPath,
        IReadOnlyDictionary<string, string?> effectiveSettings)
    {
        if (!IsSettingEnabled(effectiveSettings, WindowsServerLaunchPlanner.BepInExEnabledSettingKey))
        {
            return;
        }

        var pluginsPath = CombineUnderServerRoot(serverRootPath, @"BepInEx\plugins");
        var configPath = CombineUnderServerRoot(serverRootPath, @"BepInEx\config");

        addVolume(
            "/bepinex-plugins",
            "mods",
            pluginsPath,
            WindowsServerLaunchPlanner.BepInExEnabledSettingKey,
            "BepInEx plugins folder (upload server-side mod .dll files here).");

        addVolume(
            "/bepinex-config",
            "config",
            configPath,
            WindowsServerLaunchPlanner.BepInExEnabledSettingKey,
            "BepInEx framework and plugin configuration (.cfg) files.");
    }

    private static string CombineUnderServerRoot(string serverRootPath, string relativeWindowsSubPath)
    {
        if (string.IsNullOrWhiteSpace(serverRootPath) ||
            string.Equals(serverRootPath, InstanceRootToken, StringComparison.OrdinalIgnoreCase))
        {
            return relativeWindowsSubPath;
        }

        return $"{serverRootPath.TrimEnd('\\', '/')}\\{relativeWindowsSubPath.TrimStart('\\', '/')}";
    }

    private static bool IsSettingEnabled(IReadOnlyDictionary<string, string?> settings, string key)
    {
        var raw = GetTrimmedOrNull(settings, key);
        return string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(raw, "1", StringComparison.Ordinal)
            || string.Equals(raw, "yes", StringComparison.OrdinalIgnoreCase);
    }

    public static IReadOnlyList<GameServerResolvedVolumeDto> ResolveVolumeDtos(
        string serverId,
        GameType gameType,
        GameTypeRevision revision,
        IReadOnlyDictionary<string, string?> effectiveSettings)
    {
        return ResolveVolumes(serverId, gameType, revision, effectiveSettings)
            .Select(v => new GameServerResolvedVolumeDto
            {
                Usage = v.Usage,
                VolumeName = v.VolumeName,
                ContainerPath = v.ContainerPath,
                MountType = v.MountType,
                ReadOnly = v.ReadOnly,
                TargetType = v.TargetType,
                DriverOptionsJson = v.DriverOptionsJson,
                IsProvisioned = v.IsProvisioned,
                CreatedAt = v.CreatedAt
            })
            .ToList();
    }

    /// <summary>
    /// Resolves the root directory (on the Windows Agent) and relative filename/subpath for ASKA's
    /// <c>server properties.txt</c>, honoring both <c>WINDOWS_INSTALL_DIRECTORY</c> and <c>ASKA_PROPERTIES_PATH</c>.
    /// </summary>
    public static (string RootPath, string RelativeFilePath) ResolveAskaPropertiesLocation(
        string? installDirectory,
        IReadOnlyDictionary<string, string?> effectiveSettings)
    {
        var serverRoot = string.IsNullOrWhiteSpace(installDirectory) ? InstanceRootToken : installDirectory.Trim();
        var configuredPropsPath = GetTrimmedOrNull(effectiveSettings, AskaPropertiesPathSettingKey);
        if (string.IsNullOrWhiteSpace(configuredPropsPath))
        {
            return (serverRoot, WindowsServerLaunchPlanner.AskaPropertiesFileName);
        }

        if (IsWindowsAbsolutePath(configuredPropsPath))
        {
            var lastSep = configuredPropsPath.LastIndexOfAny(['\\', '/']);
            if (lastSep > 0 && lastSep < configuredPropsPath.Length - 1)
            {
                var dirPart = configuredPropsPath[..lastSep].TrimEnd('\\', '/');
                if (dirPart.EndsWith(':'))
                {
                    dirPart += "\\";
                }
                var filePart = configuredPropsPath[(lastSep + 1)..].Trim();
                if (!string.IsNullOrWhiteSpace(filePart))
                {
                    return (dirPart, filePart);
                }
            }

            return (configuredPropsPath.TrimEnd('\\', '/'), WindowsServerLaunchPlanner.AskaPropertiesFileName);
        }

        // Relative path under the server install directory (e.g. "server properties.txt" or "config\server properties.txt").
        var normalizedRel = configuredPropsPath.Replace('\\', '/').Trim().TrimStart('/');
        var slashIdx = normalizedRel.LastIndexOf('/');
        if (slashIdx > 0 && slashIdx < normalizedRel.Length - 1)
        {
            var relDir = normalizedRel[..slashIdx].Replace('/', '\\');
            var fileName = normalizedRel[(slashIdx + 1)..];
            var combinedRoot = string.Equals(serverRoot, InstanceRootToken, StringComparison.OrdinalIgnoreCase)
                ? relDir
                : $"{serverRoot.TrimEnd('\\', '/')}\\{relDir}";
            return (combinedRoot, fileName);
        }

        return (serverRoot, normalizedRel);
    }

    public static bool IsWindowsAbsolutePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var trimmed = path.Trim();
        if (trimmed.StartsWith('%') && trimmed.IndexOf('%', 1) > 1)
        {
            return true;
        }

        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return true;
        }

        if (trimmed.Length >= 3 && char.IsLetter(trimmed[0]) && trimmed[1] == ':' && (trimmed[2] == '\\' || trimmed[2] == '/'))
        {
            return true;
        }

        return Path.IsPathRooted(trimmed) && !trimmed.StartsWith('/');
    }

    public static Dictionary<string, string?> BuildEffectiveSettings(GameServerModel server, GameTypeRevision revision)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        foreach (var def in revision.SettingDefinitions ?? [])
        {
            if (!string.IsNullOrWhiteSpace(def.SettingKey))
            {
                values[def.SettingKey] = def.DefaultValue;
            }
        }

        foreach (var setting in server.Settings ?? [])
        {
            if (!string.IsNullOrWhiteSpace(setting.SettingKey))
            {
                values[setting.SettingKey] = setting.Value;
            }
        }

        return values;
    }

    public static string? ExtractHostPath(GameServerVolume volume)
    {
        ArgumentNullException.ThrowIfNull(volume);

        if (!string.IsNullOrWhiteSpace(volume.DriverOptionsJson))
        {
            try
            {
                var options = JsonSerializer.Deserialize<Dictionary<string, string>>(volume.DriverOptionsJson);
                if (options is not null && options.TryGetValue("hostPath", out var hp) && !string.IsNullOrWhiteSpace(hp))
                {
                    return string.Equals(hp, InstanceRootToken, StringComparison.OrdinalIgnoreCase) ? null : hp;
                }
            }
            catch
            {
                // Fall back to VolumeName
            }
        }

        if (string.IsNullOrWhiteSpace(volume.VolumeName) ||
            string.Equals(volume.VolumeName, InstanceRootToken, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return volume.VolumeName;
    }

    private static string NormalizeBrowsePath(string path)
    {
        var value = (path ?? string.Empty).Replace('\\', '/').Trim('/');
        return value.Length == 0 ? "/" : "/" + value;
    }

    private static string? GetTrimmedOrNull(IReadOnlyDictionary<string, string?> settings, string key)
    {
        return settings.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;
    }
}
