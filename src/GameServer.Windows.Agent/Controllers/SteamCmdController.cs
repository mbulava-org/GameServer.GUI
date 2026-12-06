using GameServer.Windows.Agent.Configurations;
using GameServer.Windows.Agent.Interfaces;
using GameServer.Windows.Agent.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace GameServer.Windows.Agent.Controllers;

[ApiController]
[Route("api/[controller]")]
public class SteamCmdController : ControllerBase
{
    private readonly ISteamCmdService _steamCmdService;
    private readonly ILogger<SteamCmdController> _logger;
    private readonly StorageOptions _storageOptions;
    private readonly IGameProcessManager? _processManager;

    public SteamCmdController(
        ISteamCmdService steamCmdService,
        ILogger<SteamCmdController> logger,
        IOptions<WindowsAgentOptions>? options = null,
        IGameProcessManager? processManager = null)
    {
        _steamCmdService = steamCmdService;
        _logger = logger;
        _storageOptions = options?.Value.Storage ?? new StorageOptions();
        _processManager = processManager;
    }

    /// <summary>
    /// Check whether SteamCMD is installed and accessible on this Windows host.
    /// </summary>
    [HttpGet("installed")]
    public ActionResult<bool> CheckInstalled()
    {
        return Ok(_steamCmdService.IsInstalled());
    }

    /// <summary>
    /// Trigger automated installation/download of SteamCMD if missing.
    /// </summary>
    [HttpPost("ensure-installed")]
    public async Task<IActionResult> EnsureInstalled(CancellationToken cancellationToken)
    {
        try
        {
            await _steamCmdService.EnsureSteamCmdInstalledAsync(cancellationToken).ConfigureAwait(false);
            return Ok(new { success = true, message = "SteamCMD is installed and ready." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to ensure SteamCMD is installed");
            return StatusCode(500, new { success = false, error = ex.Message });
        }
    }

    /// <summary>
    /// Install or update a dedicated server game app via SteamCMD.
    /// </summary>
    [HttpPost("install")]
    public async Task<ActionResult<SteamCmdJobResult>> InstallOrUpdateApp(
        [FromBody] SteamAppInstallRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(request.InstallDirectory) && !string.IsNullOrWhiteSpace(request.ServerId))
            {
                if (!TryResolveServerInstallDirectory(request.ServerId, out var resolvedDir, out var pathError))
                {
                    return BadRequest(new { error = pathError });
                }

                request.InstallDirectory = resolvedDir;
            }
            else if (!string.IsNullOrWhiteSpace(request.InstallDirectory))
            {
                request.InstallDirectory = Environment.ExpandEnvironmentVariables(request.InstallDirectory.Trim());
            }

            _logger.LogInformation("Received SteamCMD install request for App {AppId} (ServerId={ServerId})", request.AppId, request.ServerId);

            IProgress<SteamCmdProgressEvent>? progress = null;
            if (!string.IsNullOrWhiteSpace(request.ServerId) && _processManager is not null)
            {
                _processManager.AppendServerLog(
                    request.ServerId,
                    $"[SteamCMD] Starting install/update for App {request.AppId} in '{request.InstallDirectory}'...");

                progress = new SyncProgress<SteamCmdProgressEvent>(evt =>
                {
                    if (!string.IsNullOrWhiteSpace(evt.RawOutput))
                    {
                        _processManager.AppendServerLog(request.ServerId, $"[SteamCMD] {evt.RawOutput}");
                    }
                });
            }

            var result = await _steamCmdService.InstallOrUpdateAppAsync(request, progress, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(request.ServerId) && _processManager is not null)
            {
                _processManager.AppendServerLog(request.ServerId, $"[SteamCMD] {result.Message}");
            }

            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            if (!string.IsNullOrWhiteSpace(request.ServerId) && _processManager is not null)
            {
                _processManager.AppendServerLog(request.ServerId, $"[SteamCMD] Error: {ex.Message}");
            }
            return BadRequest(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error installing/updating App {AppId}", request.AppId);
            if (!string.IsNullOrWhiteSpace(request.ServerId) && _processManager is not null)
            {
                _processManager.AppendServerLog(request.ServerId, $"[SteamCMD] Failed: {ex.Message}");
            }
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Download a Steam Workshop item via SteamCMD.
    /// </summary>
    [HttpPost("workshop/download")]
    public async Task<ActionResult<SteamCmdJobResult>> DownloadWorkshopItem(
        [FromBody] SteamWorkshopDownloadRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            _logger.LogInformation("Received SteamCMD Workshop download request for App {AppId}, Item {ItemId}",
                request.AppId, request.WorkshopItemId);
            var result = await _steamCmdService.DownloadWorkshopItemAsync(request, null, cancellationToken).ConfigureAwait(false);
            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error downloading workshop item {ItemId}", request.WorkshopItemId);
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Get the installation status and file inspection of a Steam app.
    /// </summary>
    [HttpGet("apps/{appId}/status")]
    public ActionResult<SteamAppStatusResponse> GetAppStatus(
        uint appId,
        [FromQuery] string? installDirectory = null,
        [FromQuery] string? serverId = null)
    {
        var resolvedDir = installDirectory;
        if (string.IsNullOrWhiteSpace(resolvedDir) && !string.IsNullOrWhiteSpace(serverId))
        {
            if (!TryResolveServerInstallDirectory(serverId, out var dir, out var pathError))
            {
                return BadRequest(new { error = pathError });
            }

            resolvedDir = dir;
        }

        var status = _steamCmdService.GetAppStatus(appId, resolvedDir ?? string.Empty);
        return Ok(status);
    }

    private bool TryResolveServerInstallDirectory(string serverId, out string fullPath, out string? error)
    {
        fullPath = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(serverId) ||
            serverId.Contains("..", StringComparison.Ordinal) ||
            serverId.Contains('/') ||
            serverId.Contains('\\') ||
            serverId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            error = "Invalid serverId.";
            return false;
        }

        var baseDir = Path.GetFullPath(_storageOptions.BaseInstancesDirectory);
        var candidate = Path.GetFullPath(Path.Combine(baseDir, serverId));
        var normalizedBase = baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!candidate.StartsWith(normalizedBase, StringComparison.OrdinalIgnoreCase))
        {
            error = "Resolved install directory escapes base instances directory.";
            return false;
        }

        fullPath = candidate;
        return true;
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
