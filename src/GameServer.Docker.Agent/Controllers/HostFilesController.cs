using System.Diagnostics;
using System.Globalization;
using Docker.DotNet;
using Docker.DotNet.Models;
using GameServer.Docker.Agent.Models;
using Microsoft.AspNetCore.Mvc;

namespace GameServer.Docker.Agent.Controllers
{
    [ApiController]
    [Route("api/host/files")]
    public sealed class HostFilesController : ControllerBase
    {
        private readonly IDockerClient _dockerClient;
        private readonly ILogger<HostFilesController> _logger;

        public HostFilesController(IDockerClient dockerClient, ILogger<HostFilesController> logger)
        {
            _dockerClient = dockerClient;
            _logger = logger;
        }

        [HttpPost("ensure-directory")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status500InternalServerError)]
        public async Task<IActionResult> EnsureDirectory(
            [FromBody] EnsureHostDirectoryRequest request,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(request.Path))
            {
                return BadRequest(new ErrorResponse { Error = "Path is required." });
            }

            try
            {
                if (!Directory.Exists(request.Path))
                {
                    Directory.CreateDirectory(request.Path);
                    _logger.LogInformation("Created host directory: {Path}", request.Path);
                }

                await VerifyDirectoryWritableAsync(request.Path, cancellationToken).ConfigureAwait(false);
                await ApplyOwnershipAndPermissionsAsync(request.Path, request.OwnerUid, request.OwnerGid, request.Permissions, _logger).ConfigureAwait(false);
                return Ok();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to ensure host directory at {Path}", request.Path);
                return StatusCode(StatusCodes.Status500InternalServerError, new ErrorResponse { Error = ex.Message });
            }
        }

        private static async Task VerifyDirectoryWritableAsync(string directoryPath, CancellationToken cancellationToken)
        {
            var probeFile = Path.Combine(directoryPath, $".gs_probe_{Guid.NewGuid():N}.tmp");
            try
            {
                await System.IO.File.WriteAllBytesAsync(probeFile, Array.Empty<byte>(), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Directory '{directoryPath}' is not writable: {ex.Message}", ex);
            }
            finally
            {
                try
                {
                    if (System.IO.File.Exists(probeFile))
                    {
                        System.IO.File.Delete(probeFile);
                    }
                }
                catch { }
            }
        }

        [HttpPost("ensure-file")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status500InternalServerError)]
        public async Task<IActionResult> EnsureFile(
            [FromBody] EnsureHostFileRequest request,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(request.HostTargetPath) || string.IsNullOrWhiteSpace(request.ContainerFilePath))
            {
                return BadRequest(new ErrorResponse { Error = "HostTargetPath and ContainerFilePath are required." });
            }

            try
            {
                var parentDir = Path.GetDirectoryName(request.HostTargetPath);
                if (!string.IsNullOrWhiteSpace(parentDir) && !Directory.Exists(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                if (System.IO.File.Exists(request.HostTargetPath))
                {
                    _logger.LogDebug("Host file already exists at {Path}; preserving existing file.", request.HostTargetPath);
                    return Ok();
                }

                var extracted = false;
                if (!string.IsNullOrWhiteSpace(request.ImageReference))
                {
                    extracted = await TryExtractFileFromImageAsync(
                        request.ImageReference,
                        request.ContainerFilePath,
                        request.HostTargetPath,
                        cancellationToken);
                }

                if (!extracted)
                {
                    _logger.LogInformation("File {ContainerFile} not found in image {Image}; creating placeholder at {HostPath}",
                        request.ContainerFilePath, request.ImageReference ?? "<none>", request.HostTargetPath);
                    await System.IO.File.WriteAllBytesAsync(request.HostTargetPath, Array.Empty<byte>(), cancellationToken);
                }

                await ApplyOwnershipAndPermissionsAsync(request.HostTargetPath, request.OwnerUid, request.OwnerGid, request.Permissions, _logger).ConfigureAwait(false);
                return Ok();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to ensure host file at {Path}", request.HostTargetPath);
                return StatusCode(StatusCodes.Status500InternalServerError, new ErrorResponse { Error = ex.Message });
            }
        }

        [HttpGet]
        [ProducesResponseType(typeof(List<ContainerFileItemResponse>), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public IActionResult ListFiles([FromQuery] string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return BadRequest(new ErrorResponse { Error = "Path query parameter is required." });
            }

            if (!Directory.Exists(path))
            {
                if (System.IO.File.Exists(path))
                {
                    var fileInfo = new FileInfo(path);
                    return Ok(new List<ContainerFileItemResponse>
                    {
                        new()
                        {
                            Name = fileInfo.Name,
                            Path = path,
                            IsDirectory = false,
                            Size = fileInfo.Length,
                            LastModified = fileInfo.LastWriteTimeUtc,
                            Extension = fileInfo.Extension,
                            Permissions = "-rw-r--r--"
                        }
                    });
                }

                return NotFound(new ErrorResponse { Error = $"Directory or file not found at: {path}" });
            }

            var dirInfo = new DirectoryInfo(path);
            var results = new List<ContainerFileItemResponse>();

            foreach (var dir in dirInfo.GetDirectories())
            {
                results.Add(new ContainerFileItemResponse
                {
                    Name = dir.Name,
                    Path = dir.FullName.Replace('\\', '/'),
                    IsDirectory = true,
                    Size = 0,
                    LastModified = dir.LastWriteTimeUtc,
                    Extension = null,
                    Permissions = "drwxr-xr-x"
                });
            }

            foreach (var file in dirInfo.GetFiles())
            {
                results.Add(new ContainerFileItemResponse
                {
                    Name = file.Name,
                    Path = file.FullName.Replace('\\', '/'),
                    IsDirectory = false,
                    Size = file.Length,
                    LastModified = file.LastWriteTimeUtc,
                    Extension = file.Extension,
                    Permissions = "-rw-r--r--"
                });
            }

            return Ok(results);
        }

        [HttpGet("content")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        public IActionResult GetFileContent([FromQuery] string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return BadRequest(new ErrorResponse { Error = "Path query parameter is required." });
            }

            if (!System.IO.File.Exists(path))
            {
                return NotFound(new ErrorResponse { Error = $"File not found at: {path}" });
            }

            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return File(stream, "application/octet-stream", Path.GetFileName(path));
        }

        [HttpPut("content")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status500InternalServerError)]
        public async Task<IActionResult> SaveFileContent(
            [FromQuery] string path,
            [FromBody] SaveFileRequest request,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return BadRequest(new ErrorResponse { Error = "Path query parameter is required." });
            }

            try
            {
                var parentDir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(parentDir) && !Directory.Exists(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                await System.IO.File.WriteAllTextAsync(path, request.Content ?? string.Empty, cancellationToken);
                _logger.LogInformation("Saved host file at {Path}", path);
                return Ok();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to save host file at {Path}", path);
                return StatusCode(StatusCodes.Status500InternalServerError, new ErrorResponse { Error = ex.Message });
            }
        }

        [HttpDelete]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status500InternalServerError)]
        public IActionResult DeleteFile(
            [FromQuery] string path,
            [FromQuery] bool recursive = false)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return BadRequest(new ErrorResponse { Error = "Path query parameter is required." });
            }

            try
            {
                if (System.IO.File.Exists(path))
                {
                    System.IO.File.Delete(path);
                    _logger.LogInformation("Deleted host file at {Path}", path);
                    return Ok();
                }

                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive);
                    _logger.LogInformation("Deleted host directory at {Path}", path);
                    return Ok();
                }

                return NotFound(new ErrorResponse { Error = $"File or directory not found at: {path}" });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to delete host path at {Path}", path);
                return StatusCode(StatusCodes.Status500InternalServerError, new ErrorResponse { Error = ex.Message });
            }
        }

        [HttpPost("upload")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status500InternalServerError)]
        [RequestSizeLimit(100_000_000)]
        public async Task<IActionResult> UploadFile(
            [FromQuery] string path,
            IFormFile? file = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return BadRequest(new ErrorResponse { Error = "Path query parameter is required." });
            }
            if (file == null || file.Length == 0)
            {
                return BadRequest(new ErrorResponse { Error = "No file was uploaded." });
            }

            try
            {
                var targetDir = path;
                if (!Directory.Exists(targetDir))
                {
                    Directory.CreateDirectory(targetDir);
                }

                var destination = Path.Combine(targetDir, Path.GetFileName(file.FileName));
                using var stream = new FileStream(destination, FileMode.Create, FileAccess.Write);
                await file.CopyToAsync(stream, cancellationToken);
                _logger.LogInformation("Uploaded host file to {Path}", destination);
                return Ok(new { FileName = file.FileName, Size = file.Length });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to upload file to {Path}", path);
                return StatusCode(StatusCodes.Status500InternalServerError, new ErrorResponse { Error = ex.Message });
            }
        }

        [HttpPost("directory")]
        [ProducesResponseType(StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status500InternalServerError)]
        public IActionResult CreateDirectory([FromQuery] string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return BadRequest(new ErrorResponse { Error = "Path query parameter is required." });
            }

            try
            {
                if (!Directory.Exists(path))
                {
                    Directory.CreateDirectory(path);
                    _logger.LogInformation("Created host directory at {Path}", path);
                }
                return Ok();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to create directory at {Path}", path);
                return StatusCode(StatusCodes.Status500InternalServerError, new ErrorResponse { Error = ex.Message });
            }
        }

        private async Task<bool> TryExtractFileFromImageAsync(
            string imageReference,
            string containerFilePath,
            string hostTargetPath,
            CancellationToken cancellationToken)
        {
            string? tempContainerId = null;
            try
            {
                var cleanPath = "/" + containerFilePath.Replace('\\', '/').TrimStart('/');

                var createResponse = await _dockerClient.Containers.CreateContainerAsync(new CreateContainerParameters
                {
                    Image = imageReference,
                    Entrypoint = new List<string> { "/bin/true" }
                }, cancellationToken);

                tempContainerId = createResponse.ID;

                var archiveResponse = await _dockerClient.Containers.GetArchiveFromContainerAsync(
                    tempContainerId,
                    new ContainerPathStatParameters { Path = cleanPath },
                    false,
                    cancellationToken);

                if (archiveResponse?.Stream == null)
                {
                    _logger.LogWarning("Archive stream is null for container path {Path} in image {Image}", cleanPath, imageReference);
                    return false;
                }

                using var memoryStream = new MemoryStream();
                await archiveResponse.Stream.CopyToAsync(memoryStream, cancellationToken);
                memoryStream.Position = 0;

                using var tarReader = new System.Formats.Tar.TarReader(memoryStream);
                while (await tarReader.GetNextEntryAsync(cancellationToken: cancellationToken) is { } entry)
                {
                    if (entry.EntryType is System.Formats.Tar.TarEntryType.RegularFile
                        or System.Formats.Tar.TarEntryType.V7RegularFile)
                    {
                        await entry.ExtractToFileAsync(hostTargetPath, overwrite: true, cancellationToken: cancellationToken);
                        _logger.LogInformation("Extracted file {ContainerFile} from image {Image} to {HostPath}",
                            containerFilePath, imageReference, hostTargetPath);
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not extract {ContainerFile} from image {Image}", containerFilePath, imageReference);
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(tempContainerId))
                {
                    try
                    {
                        await _dockerClient.Containers.RemoveContainerAsync(tempContainerId, new ContainerRemoveParameters { Force = true }, cancellationToken);
                    }
                    catch { }
                }
            }

            return false;
        }

        private static async Task ApplyOwnershipAndPermissionsAsync(
            string path,
            int? uid,
            int? gid,
            string? permissions,
            ILogger? logger = null)
        {
            if (!OperatingSystem.IsLinux())
            {
                return;
            }

            if (uid.HasValue || gid.HasValue)
            {
                var owner = uid.HasValue ? uid.Value.ToString(CultureInfo.InvariantCulture) : string.Empty;
                if (gid.HasValue)
                {
                    owner += $":{gid.Value.ToString(CultureInfo.InvariantCulture)}";
                }

                if (!string.IsNullOrEmpty(owner))
                {
                    using var proc = Process.Start(new ProcessStartInfo
                    {
                        FileName = "chown",
                        Arguments = $"\"{owner}\" \"{path}\"",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    });

                    if (proc != null)
                    {
                        var stderr = await proc.StandardError.ReadToEndAsync().ConfigureAwait(false);
                        await proc.WaitForExitAsync().ConfigureAwait(false);
                        if (proc.ExitCode != 0)
                        {
                            throw new InvalidOperationException($"chown '{owner}' '{path}' failed with exit code {proc.ExitCode}: {stderr.Trim()}");
                        }
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(permissions) && TryParseOctal(permissions, out var mode))
            {
                var octal = Convert.ToString(mode, 8);
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "chmod",
                    Arguments = $"{octal} \"{path}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });

                if (proc != null)
                {
                    var stderr = await proc.StandardError.ReadToEndAsync().ConfigureAwait(false);
                    await proc.WaitForExitAsync().ConfigureAwait(false);
                    if (proc.ExitCode != 0)
                    {
                        throw new InvalidOperationException($"chmod {octal} '{path}' failed with exit code {proc.ExitCode}: {stderr.Trim()}");
                    }
                }
            }

            await VerifyPermissionsAsync(path, uid, gid, permissions, logger).ConfigureAwait(false);
        }

        private static async Task VerifyPermissionsAsync(
            string path,
            int? expectedUid,
            int? expectedGid,
            string? expectedPermissions,
            ILogger? logger)
        {
            if (!OperatingSystem.IsLinux())
            {
                return;
            }

            try
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "stat",
                    Arguments = $"-c \"%u %g %a\" \"{path}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });

                if (proc == null)
                {
                    return;
                }

                var stdout = await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
                await proc.WaitForExitAsync().ConfigureAwait(false);

                if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
                {
                    logger?.LogDebug("stat command exited with {ExitCode} on '{Path}'; skipping verification", proc.ExitCode, path);
                    return;
                }

                var tokens = stdout.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length < 3)
                {
                    return;
                }

                if (expectedUid.HasValue && int.TryParse(tokens[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var actualUid))
                {
                    if (actualUid != expectedUid.Value)
                    {
                        throw new InvalidOperationException($"Ownership verification failed for '{path}': expected UID {expectedUid.Value}, but found {actualUid}.");
                    }
                }

                if (expectedGid.HasValue && int.TryParse(tokens[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var actualGid))
                {
                    if (actualGid != expectedGid.Value)
                    {
                        throw new InvalidOperationException($"Ownership verification failed for '{path}': expected GID {expectedGid.Value}, but found {actualGid}.");
                    }
                }

                if (!string.IsNullOrWhiteSpace(expectedPermissions) && TryParseOctal(expectedPermissions, out var expectedMode))
                {
                    var expectedOctal = Convert.ToString(expectedMode, 8).TrimStart('0');
                    if (expectedOctal.Length == 0) expectedOctal = "0";

                    var actualOctal = tokens[2].TrimStart('0');
                    if (actualOctal.Length == 0) actualOctal = "0";

                    if (!string.Equals(actualOctal, expectedOctal, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException($"Permission verification failed for '{path}': expected {expectedPermissions} (octal {expectedOctal}), but found octal {tokens[2]}.");
                    }
                }

                logger?.LogDebug("Verified ownership ({Uid}:{Gid}) and permissions ({Mode}) on '{Path}'", tokens[0], tokens[1], tokens[2], path);
            }
            catch (Exception ex) when (ex is not InvalidOperationException)
            {
                logger?.LogWarning(ex, "Unable to execute stat verification on '{Path}'", path);
            }
        }

        private static bool TryParseOctal(string? text, out int value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;

            foreach (var c in text.Trim())
            {
                if (c < '0' || c > '7')
                {
                    value = 0;
                    return false;
                }
                value = (value << 3) | (c - '0');
            }

            return true;
        }
    }
}
