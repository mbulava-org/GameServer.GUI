using GameServer.API.Services.V2;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GameServer.API.Controllers.V2;

[ApiController]
[Route("api/v2/gametypes/assets")]
[Authorize]
public sealed class GameTypeAssetsController(IHostEnvironment hostEnvironment) : ControllerBase
{
    private string ContentAssetsRoot => Path.Combine(hostEnvironment.ContentRootPath, "Assets", "GameTypes");

    /// <summary>
    /// Lists bundled asset files available for a given GameType key.
    /// </summary>
    [HttpGet("{gameTypeKey}")]
    [ProducesResponseType(200, Type = typeof(IReadOnlyList<string>))]
    public ActionResult<IReadOnlyList<string>> ListAssets(string gameTypeKey)
    {
        var assets = GameTypeAssetStore.ListAssetsForGameType(gameTypeKey);
        if (assets.Count == 0)
        {
            assets = GameTypeAssetStore.ListAssetsForGameType(gameTypeKey, ContentAssetsRoot);
        }

        return Ok(assets);
    }

    /// <summary>
    /// Downloads a bundled GameType asset archive (for example, a pre-packaged BepInEx IL2CPP zip).
    /// </summary>
    [HttpGet("{gameTypeKey}/{fileName}")]
    [ProducesResponseType(200)]
    [ProducesResponseType(404)]
    public IActionResult DownloadAsset(string gameTypeKey, string fileName)
    {
        if (!GameTypeAssetStore.TryResolveAssetFile(gameTypeKey, fileName, out var fullPath) &&
            !GameTypeAssetStore.TryResolveAssetFile(gameTypeKey, fileName, out fullPath, ContentAssetsRoot))
        {
            return NotFound(new { error = $"Bundled asset '{gameTypeKey}/{fileName}' was not found." });
        }

        var contentType = fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? "application/zip"
            : "application/octet-stream";

        return PhysicalFile(fullPath, contentType, fileName);
    }
}
