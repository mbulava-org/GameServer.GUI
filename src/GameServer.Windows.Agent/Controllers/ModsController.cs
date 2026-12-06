using GameServer.Windows.Agent.Interfaces;
using GameServer.Windows.Agent.Models;
using Microsoft.AspNetCore.Mvc;

namespace GameServer.Windows.Agent.Controllers;

[ApiController]
[Route("api/[controller]")]
public class ModsController : ControllerBase
{
    private readonly IBepInExInstallerService _bepInExInstaller;
    private readonly ILogger<ModsController> _logger;

    public ModsController(
        IBepInExInstallerService bepInExInstaller,
        ILogger<ModsController> logger)
    {
        _bepInExInstaller = bepInExInstaller;
        _logger = logger;
    }

    /// <summary>
    /// Downloads, extracts, or enables/disables BepInEx inside a Windows game server's installation folder.
    /// </summary>
    [HttpPost("bepinex/install")]
    public async Task<ActionResult<BepInExInstallResult>> InstallOrConfigureBepInEx(
        [FromBody] BepInExInstallRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _bepInExInstaller.InstallOrConfigureAsync(request, cancellationToken).ConfigureAwait(false);
            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to install/configure BepInEx for server '{ServerId}'", request?.ServerId);
            return StatusCode(500, new { success = false, error = ex.Message });
        }
    }

    /// <summary>
    /// Installs BepInEx from an uploaded .zip archive streamed directly by GameServer.API (for bundled GameType assets).
    /// </summary>
    [HttpPost("bepinex/install-archive")]
    [RequestSizeLimit(524_288_000)]
    [RequestFormLimits(MultipartBodyLengthLimit = 524_288_000)]
    public async Task<ActionResult<BepInExInstallResult>> InstallBepInExArchive(
        [FromForm] string? serverId,
        [FromForm] string? installDirectory,
        [FromForm] string? sourceKey,
        [FromForm] bool forceReinstall,
        IFormFile archive,
        CancellationToken cancellationToken)
    {
        if (archive is null || archive.Length == 0)
        {
            return BadRequest(new { error = "A non-empty BepInEx .zip archive is required." });
        }

        try
        {
            var request = new BepInExInstallRequest
            {
                ServerId = serverId,
                InstallDirectory = installDirectory,
                Enabled = true,
                DownloadUrl = sourceKey,
                ForceReinstall = forceReinstall
            };

            await using var stream = archive.OpenReadStream();
            var result = await _bepInExInstaller.InstallFromArchiveStreamAsync(request, stream, cancellationToken).ConfigureAwait(false);
            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to install uploaded BepInEx archive for server '{ServerId}'", serverId);
            return StatusCode(500, new { success = false, error = ex.Message });
        }
    }
}
