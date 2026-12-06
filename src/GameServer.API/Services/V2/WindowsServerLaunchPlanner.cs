using System.Globalization;
using System.Text;
using GameServer.API.Interfaces;
using GameServer.API.Models.V2;
using GameServerModel = GameServer.API.Models.V2.GameServer;

namespace GameServer.API.Services.V2;

public sealed record WindowsGeneratedFile(string SubPath, string Content, string? RootPath = null);

public sealed record WindowsServerLaunchPlan(
    WindowsSteamAppInstallRequest? SteamInstallRequest,
    IReadOnlyList<WindowsGeneratedFile> GeneratedConfigFiles,
    WindowsStartServerRequest StartRequest,
    WindowsBepInExInstallRequest? BepInExInstallRequest = null);

/// <summary>
/// Translates a V2 Windows GameServer and its effective settings into a SteamCMD install request,
/// optional BepInEx install request, generated configuration files (such as ASKA's <c>server properties.txt</c>),
/// and a launch request for <c>GameServer.Windows.Agent</c>.
/// </summary>
public static class WindowsServerLaunchPlanner
{
    public const string AskaGameTypeKey = "aska-dedicated";
    public const string AskaWindowGameTypeKey = "aska-window";
    public const string AskaPropertiesFileName = "server properties.txt";
    public const string AskaDefaultRuntimeSteamAppId = "1898300";
    public const string DefaultAskaBepInExDownloadUrl = "https://github.com/BepInEx/BepInEx/releases/download/v6.0.0-pre.2/BepInEx-Unity.IL2CPP-win-x64-6.0.0-pre.2.zip";
    public const string BepInExEnabledSettingKey = "BEPINEX_ENABLED";
    public const string BepInExDownloadUrlSettingKey = "BEPINEX_DOWNLOAD_URL";
    public const string BepInExForceReinstallSettingKey = "BEPINEX_FORCE_REINSTALL";

    public static WindowsServerLaunchPlan Build(
        GameServerModel server,
        GameType gameType,
        GameTypeRevision revision,
        IReadOnlyDictionary<string, string?> effectiveSettings)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(gameType);
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(effectiveSettings);

        var isAska = IsAskaGameType(gameType, revision, effectiveSettings);

        var installDirectory = GetTrimmedOrNull(effectiveSettings, WindowsServerVolumeResolver.InstallDirectorySettingKey);

        uint? steamCmdAppId = TryGetUInt(effectiveSettings, "STEAMCMD_APP_ID");
        WindowsSteamAppInstallRequest? steamInstallRequest = null;
        if (steamCmdAppId is > 0)
        {
            var anonymousLogin = TryGetBool(effectiveSettings, "STEAMCMD_ANONYMOUS_LOGIN") ?? true;
            var validate = TryGetBool(effectiveSettings, "STEAMCMD_VALIDATE") ?? true;

            steamInstallRequest = new WindowsSteamAppInstallRequest
            {
                AppId = steamCmdAppId.Value,
                ServerId = server.ServerId,
                InstallDirectory = installDirectory ?? string.Empty,
                Validate = validate,
                AnonymousLogin = anonymousLogin,
                Branch = GetTrimmedOrNull(effectiveSettings, "STEAMCMD_BRANCH"),
                BetaPassword = GetTrimmedOrNull(effectiveSettings, "STEAMCMD_BETA_PASSWORD"),
                Username = GetTrimmedOrNull(effectiveSettings, "STEAMCMD_USERNAME"),
                Password = GetTrimmedOrNull(effectiveSettings, "STEAMCMD_PASSWORD")
            };
        }

        var generatedFiles = new List<WindowsGeneratedFile>();
        string? askaPropertiesArgPath = null;
        if (isAska)
        {
            var propertiesContent = BuildAskaServerProperties(server, effectiveSettings);
            var (propsRoot, propsFileName) = WindowsServerVolumeResolver.ResolveAskaPropertiesLocation(installDirectory, effectiveSettings);
            var effectiveFileRoot = string.Equals(propsRoot, WindowsServerVolumeResolver.InstanceRootToken, StringComparison.OrdinalIgnoreCase)
                ? null
                : propsRoot;

            generatedFiles.Add(new WindowsGeneratedFile(propsFileName, propertiesContent, effectiveFileRoot));

            var configuredPropsPath = GetTrimmedOrNull(effectiveSettings, WindowsServerVolumeResolver.AskaPropertiesPathSettingKey);
            askaPropertiesArgPath = string.IsNullOrWhiteSpace(configuredPropsPath)
                ? AskaPropertiesFileName
                : configuredPropsPath;
        }

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in effectiveSettings)
        {
            if (!string.IsNullOrWhiteSpace(key) && value is not null)
            {
                env[key] = value;
            }
        }

        var runtimeSteamAppId = GetTrimmedOrNull(effectiveSettings, "STEAM_RUNTIME_APP_ID")
            ?? GetTrimmedOrNull(effectiveSettings, "SteamAppId");
        if (!string.IsNullOrWhiteSpace(runtimeSteamAppId))
        {
            env["SteamAppId"] = runtimeSteamAppId;
        }
        else if (isAska)
        {
            env["SteamAppId"] = AskaDefaultRuntimeSteamAppId;
        }

        var arguments = GetTrimmedOrNull(effectiveSettings, "WINDOWS_LAUNCH_ARGUMENTS");
        if (string.IsNullOrWhiteSpace(arguments) && isAska)
        {
            arguments = $"-propertiesPath \"{askaPropertiesArgPath ?? AskaPropertiesFileName}\"";
        }

        var executablePath = string.IsNullOrWhiteSpace(revision.ImageReference)
            ? "server.exe"
            : revision.ImageReference.Trim();

        var startRequest = new WindowsStartServerRequest
        {
            ServerId = server.ServerId,
            Name = server.Name,
            GameTypeKey = gameType.Key,
            SteamAppId = steamCmdAppId,
            InstallDirectory = installDirectory,
            WorkingDirectory = installDirectory,
            ExecutablePath = executablePath,
            Arguments = arguments,
            EnvironmentVariables = env,
            AutoRestart = TryGetBool(effectiveSettings, "WINDOWS_AUTO_RESTART") ?? true
        };

        var bepInExEnabled = TryGetBool(effectiveSettings, BepInExEnabledSettingKey);
        var bepInExUrl = GetTrimmedOrNull(effectiveSettings, BepInExDownloadUrlSettingKey);
        WindowsBepInExInstallRequest? bepInExInstallRequest = null;

        if (bepInExEnabled == true)
        {
            var effectiveUrl = bepInExUrl ?? (isAska ? DefaultAskaBepInExDownloadUrl : null);
            bepInExInstallRequest = new WindowsBepInExInstallRequest
            {
                ServerId = server.ServerId,
                InstallDirectory = installDirectory,
                Enabled = true,
                DownloadUrl = effectiveUrl,
                ForceReinstall = TryGetBool(effectiveSettings, BepInExForceReinstallSettingKey) ?? false
            };
        }
        else if (bepInExEnabled == false)
        {
            bepInExInstallRequest = new WindowsBepInExInstallRequest
            {
                ServerId = server.ServerId,
                InstallDirectory = installDirectory,
                Enabled = false
            };
        }

        return new WindowsServerLaunchPlan(steamInstallRequest, generatedFiles, startRequest, bepInExInstallRequest);
    }

    public static bool IsAskaGameType(
        GameType gameType,
        GameTypeRevision revision,
        IReadOnlyDictionary<string, string?> effectiveSettings)
    {
        if (string.Equals(gameType.Key, AskaGameTypeKey, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(gameType.Key, AskaWindowGameTypeKey, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(revision.ImageReference) &&
            revision.ImageReference.Contains("AskaServer.exe", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return effectiveSettings.Keys.Any(k => k.StartsWith("ASKA_", StringComparison.OrdinalIgnoreCase));
    }

    public static string BuildAskaServerProperties(
        GameServerModel server,
        IReadOnlyDictionary<string, string?> effectiveSettings)
    {
        var displayName = GetTrimmedOrNull(effectiveSettings, "ASKA_DISPLAY_NAME") ?? server.Name;
        var serverName = GetTrimmedOrNull(effectiveSettings, "ASKA_SERVER_NAME")
            ?? (string.IsNullOrWhiteSpace(server.ServiceName) ? server.ServerId : server.ServiceName);
        var password = GetTrimmedOrEmpty(effectiveSettings, "ASKA_PASSWORD");
        var saveId = GetTrimmedOrEmpty(effectiveSettings, "ASKA_SAVE_ID");
        var seed = GetTrimmedOrEmpty(effectiveSettings, "ASKA_SEED");
        var mode = GetTrimmedOrNull(effectiveSettings, "ASKA_MODE") ?? "normal";
        var region = GetTrimmedOrNull(effectiveSettings, "ASKA_REGION") ?? "default";
        var keepAlive = NormalizeBoolString(effectiveSettings, "ASKA_KEEP_SERVER_WORLD_ALIVE", defaultValue: true);
        var autosaveStyle = GetTrimmedOrNull(effectiveSettings, "ASKA_AUTOSAVE_STYLE") ?? "every 10 minutes";
        var gamePort = GetTrimmedOrNull(effectiveSettings, "ASKA_STEAM_GAME_PORT")
            ?? ResolvePublishedPort(server, 7777, "udp")
            ?? "7777";
        var queryPort = GetTrimmedOrNull(effectiveSettings, "ASKA_STEAM_QUERY_PORT")
            ?? ResolvePublishedPort(server, 27015, "udp")
            ?? "27015";
        var authToken = GetTrimmedOrEmpty(effectiveSettings, "ASKA_AUTHENTICATION_TOKEN");
        var dayLength = GetTrimmedOrNull(effectiveSettings, "ASKA_DAY_LENGTH");
        var yearLength = GetTrimmedOrNull(effectiveSettings, "ASKA_YEAR_LENGTH");

        var sb = new StringBuilder();
        sb.AppendLine($"display name = {displayName}");
        sb.AppendLine($"server name = {serverName}");
        sb.AppendLine($"password = {password}");
        sb.AppendLine($"save id = {saveId}");
        sb.AppendLine($"seed = {seed}");
        sb.AppendLine($"mode = {mode}");
        sb.AppendLine($"region = {region}");
        sb.AppendLine($"keep server world alive = {keepAlive}");
        sb.AppendLine($"autosave style = {autosaveStyle}");
        sb.AppendLine($"steam game port = {gamePort}");
        sb.AppendLine($"steam query port = {queryPort}");
        sb.AppendLine($"authentication token = {authToken}");

        if (!string.IsNullOrWhiteSpace(dayLength))
        {
            sb.AppendLine($"day length = {dayLength}");
        }

        if (!string.IsNullOrWhiteSpace(yearLength))
        {
            sb.AppendLine($"year length = {yearLength}");
        }

        return sb.ToString();
    }

    private static string? ResolvePublishedPort(GameServerModel server, int containerPort, string protocol)
    {
        var match = server.Ports?.FirstOrDefault(p =>
            p.ContainerPort == containerPort &&
            string.Equals(p.Protocol, protocol, StringComparison.OrdinalIgnoreCase) &&
            p.PublishedPort > 0);

        return match is not null ? match.PublishedPort.ToString(CultureInfo.InvariantCulture) : null;
    }

    private static string? GetTrimmedOrNull(IReadOnlyDictionary<string, string?> settings, string key)
    {
        if (settings.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
        {
            return value.Trim();
        }

        return null;
    }

    private static string GetTrimmedOrEmpty(IReadOnlyDictionary<string, string?> settings, string key)
    {
        return settings.TryGetValue(key, out var value) && value is not null
            ? value.Trim()
            : string.Empty;
    }

    private static uint? TryGetUInt(IReadOnlyDictionary<string, string?> settings, string key)
    {
        var text = GetTrimmedOrNull(settings, key);
        return uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static bool? TryGetBool(IReadOnlyDictionary<string, string?> settings, string key)
    {
        var text = GetTrimmedOrNull(settings, key);
        if (text is null)
        {
            return null;
        }

        if (bool.TryParse(text, out var parsed))
        {
            return parsed;
        }

        if (string.Equals(text, "1", StringComparison.Ordinal) || string.Equals(text, "yes", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(text, "0", StringComparison.Ordinal) || string.Equals(text, "no", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return null;
    }

    private static string NormalizeBoolString(IReadOnlyDictionary<string, string?> settings, string key, bool defaultValue)
    {
        var value = TryGetBool(settings, key) ?? defaultValue;
        return value ? "true" : "false";
    }
}
