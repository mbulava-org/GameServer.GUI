using GameServer.Windows.Agent.Configurations;
using GameServer.Windows.Agent.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace GameServer.Windows.Agent.Controllers;

[ApiController]
[Route("api/[controller]")]
public class FilesController : ControllerBase
{
    private readonly IFileManagerService _fileManager;
    private readonly ILogger<FilesController> _logger;
    private readonly StorageOptions _storageOptions;

    public FilesController(
        IFileManagerService fileManager,
        ILogger<FilesController> logger,
        IOptions<WindowsAgentOptions>? options = null)
    {
        _fileManager = fileManager;
        _logger = logger;
        _storageOptions = options?.Value.Storage ?? new StorageOptions();
    }

    /// <summary>
    /// List files and directories within a target root folder.
    /// </summary>
    [HttpGet]
    public ActionResult<IReadOnlyList<FileNode>> ListFiles(
        [FromQuery] string directoryPath,
        [FromQuery] string? subPath = null)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return BadRequest(new { error = "directoryPath is required." });
        }

        var files = _fileManager.ListFiles(directoryPath, subPath);
        return Ok(files);
    }

    /// <summary>
    /// Read the text content of a configuration or log file.
    /// </summary>
    [HttpGet("content")]
    public async Task<ActionResult<string>> ReadFile(
        [FromQuery] string filePath,
        CancellationToken cancellationToken)
    {
        try
        {
            var content = await _fileManager.ReadTextFileAsync(filePath, cancellationToken).ConfigureAwait(false);
            return Ok(content);
        }
        catch (FileNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to read file '{Path}'", filePath);
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Save or overwrite the text content of a configuration file.
    /// </summary>
    [HttpPost("content")]
    public async Task<IActionResult> WriteFile(
        [FromQuery] string filePath,
        [FromBody] FileContentRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            await _fileManager.WriteTextFileAsync(filePath, request.Content ?? string.Empty, cancellationToken).ConfigureAwait(false);
            return Ok(new { success = true });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write file '{Path}'", filePath);
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Create a compressed zip backup archive of a server's data directory.
    /// </summary>
    [HttpPost("backups/{serverId}")]
    public async Task<ActionResult<BackupArchiveInfo>> CreateBackup(
        string serverId,
        [FromQuery] string sourceDirectory,
        [FromQuery] string? subDirectory,
        CancellationToken cancellationToken)
    {
        try
        {
            var backup = await _fileManager.CreateBackupAsync(serverId, sourceDirectory, subDirectory, cancellationToken).ConfigureAwait(false);
            return Ok(backup);
        }
        catch (DirectoryNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create backup for server '{ServerId}'", serverId);
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// List all backup archives for a specific game server.
    /// </summary>
    [HttpGet("backups/{serverId}")]
    public ActionResult<IReadOnlyList<BackupArchiveInfo>> ListBackups(string serverId)
    {
        var backups = _fileManager.ListBackups(serverId);
        return Ok(backups);
    }

    /// <summary>
    /// Restore a backup archive into a target directory.
    /// </summary>
    [HttpPost("backups/{serverId}/restore/{backupId}")]
    public async Task<IActionResult> RestoreBackup(
        string serverId,
        string backupId,
        [FromQuery] string targetDirectory,
        CancellationToken cancellationToken)
    {
        try
        {
            await _fileManager.RestoreBackupAsync(serverId, backupId, targetDirectory, cancellationToken).ConfigureAwait(false);
            return Ok(new { success = true, message = $"Backup '{backupId}' restored to '{targetDirectory}'." });
        }
        catch (FileNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to restore backup '{BackupId}' for server '{ServerId}'", backupId, serverId);
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// List files and directories inside a server's managed instance directory or an explicit Windows root directory.
    /// </summary>
    [HttpGet("servers/{serverId}")]
    public ActionResult<IReadOnlyList<FileNode>> ListServerFiles(
        string serverId,
        [FromQuery] string? subPath = null,
        [FromQuery] string? rootPath = null)
    {
        if (!TryResolveServerPath(serverId, subPath, rootPath, out var effectiveRoot, out _, out var error))
        {
            return BadRequest(new { error });
        }

        var normalizedSub = NormalizeRelativeSubPath(subPath);
        var files = _fileManager.ListFiles(effectiveRoot, string.IsNullOrEmpty(normalizedSub) ? null : normalizedSub);
        return Ok(files);
    }

    /// <summary>
    /// Read a text file inside a server's managed instance directory or an explicit Windows root directory.
    /// </summary>
    [HttpGet("servers/{serverId}/content")]
    public async Task<IActionResult> ReadServerFile(
        string serverId,
        [FromQuery] string subPath,
        CancellationToken cancellationToken,
        [FromQuery] string? rootPath = null)
    {
        if (string.IsNullOrWhiteSpace(subPath))
        {
            return BadRequest(new { error = "subPath is required." });
        }

        if (!TryResolveServerPath(serverId, subPath, rootPath, out _, out var fullPath, out var error))
        {
            return BadRequest(new { error });
        }

        try
        {
            var content = await _fileManager.ReadTextFileAsync(fullPath, cancellationToken).ConfigureAwait(false);
            return Content(content, "text/plain");
        }
        catch (FileNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to read server file '{ServerId}/{SubPath}'", serverId, subPath);
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Write or overwrite a text file inside a server's managed instance directory or an explicit Windows root directory.
    /// </summary>
    [HttpPut("servers/{serverId}/content")]
    [HttpPost("servers/{serverId}/content")]
    public async Task<IActionResult> WriteServerFile(
        string serverId,
        [FromQuery] string subPath,
        [FromBody] FileContentRequest request,
        CancellationToken cancellationToken,
        [FromQuery] string? rootPath = null)
    {
        if (string.IsNullOrWhiteSpace(subPath))
        {
            return BadRequest(new { error = "subPath is required." });
        }

        if (!TryResolveServerPath(serverId, subPath, rootPath, out _, out var fullPath, out var error))
        {
            return BadRequest(new { error });
        }

        try
        {
            await _fileManager.WriteTextFileAsync(fullPath, request.Content ?? string.Empty, cancellationToken).ConfigureAwait(false);
            return Ok(new { success = true });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write server file '{ServerId}/{SubPath}'", serverId, subPath);
            return StatusCode(500, new { error = ex.Message });
        }
    }

    /// <summary>
    /// Download a file stream from a server's managed instance directory or an explicit Windows root directory.
    /// </summary>
    [HttpGet("servers/{serverId}/download")]
    public IActionResult DownloadServerFile(
        string serverId,
        [FromQuery] string subPath,
        [FromQuery] string? rootPath = null)
    {
        if (string.IsNullOrWhiteSpace(subPath))
        {
            return BadRequest(new { error = "subPath is required." });
        }

        if (!TryResolveServerPath(serverId, subPath, rootPath, out _, out var fullPath, out var error))
        {
            return BadRequest(new { error });
        }

        if (!System.IO.File.Exists(fullPath))
        {
            return NotFound(new { error = $"File not found: {subPath}" });
        }

        var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return File(stream, "application/octet-stream", Path.GetFileName(fullPath));
    }

    /// <summary>
    /// Upload a file into a server's managed instance directory or an explicit Windows root directory.
    /// </summary>
    [HttpPost("servers/{serverId}/upload")]
    [RequestSizeLimit(100_000_000)] // 100 MB (matches GameServer.API)
    public async Task<IActionResult> UploadServerFile(
        string serverId,
        [FromQuery] string? subPath,
        IFormFile file,
        CancellationToken cancellationToken,
        [FromQuery] string? rootPath = null)
    {
        if (file is null || string.IsNullOrWhiteSpace(file.FileName))
        {
            return BadRequest(new { error = "File is required." });
        }

        if (!TryResolveServerPath(serverId, subPath, rootPath, out _, out var targetDir, out var error))
        {
            return BadRequest(new { error });
        }

        var safeFileName = Path.GetFileName(file.FileName);
        if (string.IsNullOrWhiteSpace(safeFileName) || safeFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return BadRequest(new { error = "Invalid file name." });
        }

        Directory.CreateDirectory(targetDir);
        var destinationPath = Path.Combine(targetDir, safeFileName);

        await using var destination = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
        await file.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);

        return Ok(new { success = true, fileName = safeFileName });
    }

    /// <summary>
    /// Create a directory inside a server's managed instance directory or an explicit Windows root directory.
    /// </summary>
    [HttpPost("servers/{serverId}/directory")]
    public IActionResult CreateServerDirectory(
        string serverId,
        [FromQuery] string subPath,
        [FromQuery] string? rootPath = null)
    {
        if (string.IsNullOrWhiteSpace(subPath))
        {
            return BadRequest(new { error = "subPath is required." });
        }

        if (!TryResolveServerPath(serverId, subPath, rootPath, out _, out var fullPath, out var error))
        {
            return BadRequest(new { error });
        }

        Directory.CreateDirectory(fullPath);
        return Ok(new { success = true });
    }

    /// <summary>
    /// Delete a file or directory inside a server's managed instance directory or an explicit Windows root directory.
    /// </summary>
    [HttpDelete("servers/{serverId}")]
    public IActionResult DeleteServerPath(
        string serverId,
        [FromQuery] string subPath,
        [FromQuery] bool recursive = false,
        [FromQuery] string? rootPath = null)
    {
        if (string.IsNullOrWhiteSpace(subPath))
        {
            return BadRequest(new { error = "subPath is required." });
        }

        if (!TryResolveServerPath(serverId, subPath, rootPath, out var effectiveRoot, out var fullPath, out var error))
        {
            return BadRequest(new { error });
        }

        if (string.Equals(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            effectiveRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { error = "Cannot delete the server root directory." });
        }

        if (System.IO.File.Exists(fullPath))
        {
            System.IO.File.Delete(fullPath);
            return Ok(new { success = true });
        }

        if (Directory.Exists(fullPath))
        {
            Directory.Delete(fullPath, recursive);
            return Ok(new { success = true });
        }

        return NotFound(new { error = $"Path not found: {subPath}" });
    }

    private bool TryResolveServerPath(
        string serverId,
        string? subPath,
        string? rootPath,
        out string effectiveRoot,
        out string fullPath,
        out string? error)
    {
        effectiveRoot = string.Empty;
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
        var normalizedBase = baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var defaultServerRoot = Path.GetFullPath(Path.Combine(baseDir, serverId));
        if (!defaultServerRoot.StartsWith(normalizedBase, StringComparison.OrdinalIgnoreCase))
        {
            error = "Invalid server directory.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(rootPath) ||
            string.Equals(rootPath.Trim(), "{InstanceRoot}", StringComparison.OrdinalIgnoreCase))
        {
            effectiveRoot = defaultServerRoot;
        }
        else
        {
            var expandedRoot = ExpandPathEnvironmentVariables(rootPath.Trim());
            if (expandedRoot.Contains("..", StringComparison.Ordinal))
            {
                error = "Invalid rootPath.";
                return false;
            }

            if (Path.IsPathRooted(expandedRoot))
            {
                effectiveRoot = Path.GetFullPath(expandedRoot);
            }
            else
            {
                var normalizedRelRoot = NormalizeRelativeSubPath(expandedRoot);
                effectiveRoot = Path.GetFullPath(Path.Combine(defaultServerRoot, normalizedRelRoot));
                var normalizedDefaultRoot = defaultServerRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var staysInServerRoot = string.Equals(effectiveRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), normalizedDefaultRoot, StringComparison.OrdinalIgnoreCase)
                    || effectiveRoot.StartsWith(normalizedDefaultRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

                if (!staysInServerRoot)
                {
                    error = "Relative rootPath escapes server directory.";
                    return false;
                }
            }
        }

        var normalizedSub = NormalizeRelativeSubPath(subPath);
        fullPath = string.IsNullOrEmpty(normalizedSub)
            ? effectiveRoot
            : Path.GetFullPath(Path.Combine(effectiveRoot, normalizedSub));

        var normalizedEffectiveRoot = effectiveRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var isRootOrChild = string.Equals(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), normalizedEffectiveRoot, StringComparison.OrdinalIgnoreCase)
            || fullPath.StartsWith(normalizedEffectiveRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        if (!isRootOrChild)
        {
            error = "Path escapes server directory.";
            return false;
        }

        return true;
    }

    private static string ExpandPathEnvironmentVariables(string path)
    {
        var expanded = Environment.ExpandEnvironmentVariables(path);

        // On non-Windows environments (e.g. Linux CI tests), expand %USERPROFILE% to UserProfile cleanly.
        if (expanded.Contains("%USERPROFILE%", StringComparison.OrdinalIgnoreCase))
        {
            var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                expanded = expanded.Replace("%USERPROFILE%", userProfile, StringComparison.OrdinalIgnoreCase);
            }
        }

        if (!OperatingSystem.IsWindows())
        {
            expanded = expanded.Replace('\\', Path.DirectorySeparatorChar);
        }

        return expanded;
    }

    private static string NormalizeRelativeSubPath(string? subPath)
    {
        if (string.IsNullOrWhiteSpace(subPath))
        {
            return string.Empty;
        }

        return subPath.Replace('\\', '/').Trim().TrimStart('/');
    }

    public class FileContentRequest
    {
        public string Content { get; set; } = string.Empty;
    }
}
