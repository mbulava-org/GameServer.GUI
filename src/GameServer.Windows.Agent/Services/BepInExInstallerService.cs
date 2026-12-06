using System.IO.Compression;
using System.Text.RegularExpressions;
using GameServer.Windows.Agent.Configurations;
using GameServer.Windows.Agent.Interfaces;
using GameServer.Windows.Agent.Models;
using Microsoft.Extensions.Options;

namespace GameServer.Windows.Agent.Services;

/// <summary>
/// Downloads and extracts a BepInEx archive (including Unity IL2CPP win-x64 and Thunderstore-nested
/// <c>BepInExPack/</c> archives) into a Windows game server's root directory while preserving existing
/// <c>BepInEx/plugins</c> and <c>BepInEx/config</c> files and managing <c>doorstop_config.ini</c>.
/// </summary>
public sealed class BepInExInstallerService : IBepInExInstallerService
{
    private const string SourceMarkerFileName = ".bepinex-source.txt";
    private const string DoorstopConfigFileName = "doorstop_config.ini";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<BepInExInstallerService> _logger;
    private readonly StorageOptions _storageOptions;
    private readonly AgentRegistrationOptions _agentRegistrationOptions;

    public BepInExInstallerService(
        IHttpClientFactory httpClientFactory,
        ILogger<BepInExInstallerService> logger,
        IOptions<WindowsAgentOptions>? options = null)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _storageOptions = options?.Value.Storage ?? new StorageOptions();
        _agentRegistrationOptions = options?.Value.AgentRegistration ?? new AgentRegistrationOptions();
    }

    public async Task<BepInExInstallResult> InstallOrConfigureAsync(
        BepInExInstallRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var targetDir = ResolveTargetDirectory(request);
        Directory.CreateDirectory(targetDir);

        var doorstopPath = Path.Combine(targetDir, DoorstopConfigFileName);

        if (!request.Enabled)
        {
            if (File.Exists(doorstopPath))
            {
                await SetDoorstopEnabledAsync(doorstopPath, enabled: false, cancellationToken).ConfigureAwait(false);
                _logger.LogInformation("Disabled BepInEx Doorstop in '{DoorstopPath}'", doorstopPath);
                return new BepInExInstallResult
                {
                    Success = true,
                    Installed = IsBepInExInstalled(targetDir),
                    SkippedDownload = true,
                    Enabled = false,
                    InstallDirectory = targetDir,
                    Message = "BepInEx disabled via doorstop_config.ini (existing plugins preserved)."
                };
            }

            return new BepInExInstallResult
            {
                Success = true,
                Installed = false,
                SkippedDownload = true,
                Enabled = false,
                InstallDirectory = targetDir,
                Message = "BepInEx is disabled and not installed."
            };
        }

        var downloadUrl = request.DownloadUrl?.Trim();
        var markerPath = Path.Combine(targetDir, SourceMarkerFileName);
        var installedSource = File.Exists(markerPath)
            ? (await File.ReadAllTextAsync(markerPath, cancellationToken).ConfigureAwait(false)).Trim()
            : null;

        var alreadyInstalled = IsBepInExInstalled(targetDir);
        var urlMatches = !string.IsNullOrWhiteSpace(downloadUrl)
            && string.Equals(installedSource, downloadUrl, StringComparison.OrdinalIgnoreCase);

        if (alreadyInstalled && !request.ForceReinstall && (string.IsNullOrWhiteSpace(downloadUrl) || urlMatches))
        {
            EnsureBepInExUserDirectories(targetDir);
            if (File.Exists(doorstopPath))
            {
                await SetDoorstopEnabledAsync(doorstopPath, enabled: true, cancellationToken).ConfigureAwait(false);
            }

            _logger.LogInformation("BepInEx is already installed in '{TargetDir}' for current source; skipping download.", targetDir);
            return new BepInExInstallResult
            {
                Success = true,
                Installed = true,
                SkippedDownload = true,
                Enabled = true,
                InstallDirectory = targetDir,
                Message = "BepInEx is already installed; ensured Doorstop is enabled and plugins/config folders exist."
            };
        }

        if (string.IsNullOrWhiteSpace(downloadUrl))
        {
            throw new ArgumentException("A valid DownloadUrl or local .zip path is required to install BepInEx.", nameof(request));
        }

        // Support local or UNC .zip paths on the Windows host directly
        var expandedLocalPath = Environment.ExpandEnvironmentVariables(downloadUrl);
        if (File.Exists(expandedLocalPath))
        {
            return await InstallFromLocalZipAsync(targetDir, expandedLocalPath, downloadUrl, cancellationToken).ConfigureAwait(false);
        }

        // Resolve relative API asset URLs (e.g. /api/v2/gametypes/assets/...) against AgentRegistration.PrimaryServiceUrl
        var effectiveUrl = downloadUrl;
        if (effectiveUrl.StartsWith('/') && !string.IsNullOrWhiteSpace(_agentRegistrationOptions.PrimaryServiceUrl))
        {
            effectiveUrl = $"{_agentRegistrationOptions.PrimaryServiceUrl.TrimEnd('/')}{effectiveUrl}";
        }

        if (!Uri.TryCreate(effectiveUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("A valid HTTP/HTTPS DownloadUrl or existing local .zip path is required to install BepInEx.", nameof(request));
        }

        var tempRoot = Path.Combine(Path.GetTempPath(), $"bepinex-install-{Guid.NewGuid():N}");
        var tempZipPath = Path.Combine(tempRoot, "bepinex.zip");

        try
        {
            Directory.CreateDirectory(tempRoot);

            _logger.LogInformation("Downloading BepInEx archive from '{Url}' for '{TargetDir}'", effectiveUrl, targetDir);
            using var client = _httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromMinutes(5);

            using (var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var sourceStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var fileStream = new FileStream(tempZipPath, FileMode.Create, FileAccess.Write, FileShare.None);
                await sourceStream.CopyToAsync(fileStream, cancellationToken).ConfigureAwait(false);
            }

            return await InstallFromLocalZipAsync(targetDir, tempZipPath, downloadUrl, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    public async Task<BepInExInstallResult> InstallFromArchiveStreamAsync(
        BepInExInstallRequest request,
        Stream archiveStream,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(archiveStream);

        var targetDir = ResolveTargetDirectory(request);
        Directory.CreateDirectory(targetDir);

        var doorstopPath = Path.Combine(targetDir, DoorstopConfigFileName);
        var sourceKey = request.DownloadUrl?.Trim();
        var markerPath = Path.Combine(targetDir, SourceMarkerFileName);
        var installedSource = File.Exists(markerPath)
            ? (await File.ReadAllTextAsync(markerPath, cancellationToken).ConfigureAwait(false)).Trim()
            : null;

        if (IsBepInExInstalled(targetDir) &&
            !request.ForceReinstall &&
            !string.IsNullOrWhiteSpace(sourceKey) &&
            string.Equals(installedSource, sourceKey, StringComparison.OrdinalIgnoreCase))
        {
            EnsureBepInExUserDirectories(targetDir);
            if (File.Exists(doorstopPath))
            {
                await SetDoorstopEnabledAsync(doorstopPath, enabled: true, cancellationToken).ConfigureAwait(false);
            }

            _logger.LogInformation("BepInEx is already installed in '{TargetDir}' for source '{Source}'; skipping extraction.", targetDir, sourceKey);
            return new BepInExInstallResult
            {
                Success = true,
                Installed = true,
                SkippedDownload = true,
                Enabled = true,
                InstallDirectory = targetDir,
                Message = "BepInEx is already installed for this archive source; ensured Doorstop is enabled and plugins/config folders exist."
            };
        }

        var tempRoot = Path.Combine(Path.GetTempPath(), $"bepinex-upload-{Guid.NewGuid():N}");
        var tempZipPath = Path.Combine(tempRoot, "bepinex.zip");

        try
        {
            Directory.CreateDirectory(tempRoot);
            await using (var fileStream = new FileStream(tempZipPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await archiveStream.CopyToAsync(fileStream, cancellationToken).ConfigureAwait(false);
            }

            return await InstallFromLocalZipAsync(targetDir, tempZipPath, sourceKey ?? "uploaded-archive", cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private async Task<BepInExInstallResult> InstallFromLocalZipAsync(
        string targetDir,
        string zipPath,
        string sourceKey,
        CancellationToken cancellationToken)
    {
        var stagingDir = Path.Combine(Path.GetTempPath(), $"bepinex-extract-{Guid.NewGuid():N}");
        var doorstopPath = Path.Combine(targetDir, DoorstopConfigFileName);
        var markerPath = Path.Combine(targetDir, SourceMarkerFileName);

        try
        {
            Directory.CreateDirectory(stagingDir);
            ExtractZipSafely(zipPath, stagingDir);

            var payloadRoot = FindBepInExPayloadRoot(stagingDir);
            CopyPayloadPreservingUserData(payloadRoot, targetDir);
            EnsureBepInExUserDirectories(targetDir);

            if (File.Exists(doorstopPath))
            {
                await SetDoorstopEnabledAsync(doorstopPath, enabled: true, cancellationToken).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(sourceKey))
            {
                await File.WriteAllTextAsync(markerPath, sourceKey, cancellationToken).ConfigureAwait(false);
            }

            _logger.LogInformation("Installed BepInEx into '{TargetDir}' from '{Source}' (payload root: '{PayloadRoot}')",
                targetDir, sourceKey, Path.GetRelativePath(stagingDir, payloadRoot));

            return new BepInExInstallResult
            {
                Success = true,
                Installed = true,
                SkippedDownload = false,
                Enabled = true,
                InstallDirectory = targetDir,
                Message = $"Installed BepInEx into '{targetDir}'."
            };
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    private void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to clean up temporary BepInEx staging folder '{TempRoot}'", path);
        }
    }

    private string ResolveTargetDirectory(BepInExInstallRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.InstallDirectory))
        {
            var expanded = Environment.ExpandEnvironmentVariables(request.InstallDirectory.Trim());
            if (expanded.Contains("..", StringComparison.Ordinal))
            {
                throw new ArgumentException("InstallDirectory cannot contain parent traversal segments.", nameof(request));
            }

            return Path.GetFullPath(expanded);
        }

        if (string.IsNullOrWhiteSpace(request.ServerId) ||
            request.ServerId.Contains("..", StringComparison.Ordinal) ||
            request.ServerId.Contains('/') ||
            request.ServerId.Contains('\\') ||
            request.ServerId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("Either a valid ServerId or InstallDirectory must be provided.", nameof(request));
        }

        var baseDir = Path.GetFullPath(_storageOptions.BaseInstancesDirectory);
        var normalizedBase = baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(baseDir, request.ServerId));
        if (!candidate.StartsWith(normalizedBase, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Resolved install directory escapes base instances directory.", nameof(request));
        }

        return candidate;
    }

    private static bool IsBepInExInstalled(string targetDir)
    {
        var hasCore = Directory.Exists(Path.Combine(targetDir, "BepInEx", "core"));
        var hasLoader = File.Exists(Path.Combine(targetDir, "winhttp.dll"))
            || File.Exists(Path.Combine(targetDir, DoorstopConfigFileName));
        return hasCore && hasLoader;
    }

    private static void EnsureBepInExUserDirectories(string targetDir)
    {
        Directory.CreateDirectory(Path.Combine(targetDir, "BepInEx", "plugins"));
        Directory.CreateDirectory(Path.Combine(targetDir, "BepInEx", "config"));
    }

    private static void ExtractZipSafely(string zipPath, string destinationDir)
    {
        var fullDest = Path.GetFullPath(destinationDir);
        var normalizedDest = fullDest.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName))
            {
                continue;
            }

            var normalizedEntryName = entry.FullName.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
            var destinationPath = Path.GetFullPath(Path.Combine(fullDest, normalizedEntryName));

            if (!destinationPath.StartsWith(normalizedDest, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Archive entry '{entry.FullName}' attempts path traversal outside extraction directory.");
            }

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(destinationPath);
                continue;
            }

            var parentDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            entry.ExtractToFile(destinationPath, overwrite: true);
        }
    }

    /// <summary>
    /// Locates the root folder containing BepInEx payload files (<c>doorstop_config.ini</c>,
    /// <c>winhttp.dll</c>, or <c>BepInEx/</c>) so both flat GitHub/BE zips and nested
    /// Thunderstore <c>BepInExPack/</c> zips extract cleanly into the game root.
    /// </summary>
    internal static string FindBepInExPayloadRoot(string stagingDir)
    {
        var queue = new Queue<string>();
        queue.Enqueue(stagingDir);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (File.Exists(Path.Combine(current, DoorstopConfigFileName)) ||
                File.Exists(Path.Combine(current, "winhttp.dll")) ||
                Directory.Exists(Path.Combine(current, "BepInEx")))
            {
                return current;
            }

            foreach (var subDir in Directory.GetDirectories(current).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            {
                queue.Enqueue(subDir);
            }
        }

        return stagingDir;
    }

    private static void CopyPayloadPreservingUserData(string payloadRoot, string targetDir)
    {
        foreach (var sourceFile in Directory.GetFiles(payloadRoot, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(payloadRoot, sourceFile);
            var destinationFile = Path.Combine(targetDir, relativePath);

            var destDir = Path.GetDirectoryName(destinationFile);
            if (!string.IsNullOrWhiteSpace(destDir))
            {
                Directory.CreateDirectory(destDir);
            }

            var normalizedRel = relativePath.Replace('\\', '/');
            var isUserDataPath = normalizedRel.StartsWith("BepInEx/plugins/", StringComparison.OrdinalIgnoreCase)
                || normalizedRel.StartsWith("BepInEx/config/", StringComparison.OrdinalIgnoreCase);

            if (isUserDataPath && File.Exists(destinationFile))
            {
                continue;
            }

            File.Copy(sourceFile, destinationFile, overwrite: true);
        }
    }

    internal static async Task SetDoorstopEnabledAsync(string doorstopConfigPath, bool enabled, CancellationToken cancellationToken)
    {
        var content = await File.ReadAllTextAsync(doorstopConfigPath, cancellationToken).ConfigureAwait(false);
        var desiredValue = enabled ? "true" : "false";

        var updated = Regex.Replace(
            content,
            @"(?im)^(\s*enabled\s*=\s*)(true|false)\s*$",
            $"$1{desiredValue}");

        if (!string.Equals(content, updated, StringComparison.Ordinal))
        {
            await File.WriteAllTextAsync(doorstopConfigPath, updated, cancellationToken).ConfigureAwait(false);
        }
    }
}
