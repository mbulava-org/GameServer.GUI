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
}
