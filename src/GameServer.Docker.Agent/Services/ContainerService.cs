using Docker.DotNet;
using Docker.DotNet.Models;
using GameServer.Docker.Agent.Interfaces;
using System.Runtime.CompilerServices;
using System.Text;
using DockerStatsResponse = Docker.DotNet.Models.ContainerStatsResponse;

namespace GameServer.Docker.Agent.Services
{
    /// <summary>
    /// Service for interacting with Docker containers on the local node
    /// </summary>
    public class ContainerService : IContainerService
    {
        private const int DefaultStatsTimeoutSeconds = 10;

        private readonly IDockerClient _dockerClient;
        private readonly ILogger<ContainerService> _logger;

        public ContainerService(IDockerClient dockerClient, ILogger<ContainerService> logger)
        {
            _dockerClient = dockerClient;
            _logger = logger;
        }

        public async Task<Models.ContainerStatsResponse> GetContainerStatsAsync(string containerId, CancellationToken cancellationToken = default)
        {
            _logger.LogDebug("Getting stats for container {ContainerId}", containerId);

            var tcs = new TaskCompletionSource<DockerStatsResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            var progress = new SyncProgress<DockerStatsResponse>(stats =>
            {
                _logger.LogTrace("Received stats from Docker for container {ContainerId}", containerId);
                tcs.TrySetResult(stats);
            });

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(DefaultStatsTimeoutSeconds));

            try
            {
                _logger.LogTrace("Starting stats collection for container {ContainerId}", containerId);

                // NOTE: OneShot=true causes the Docker daemon to return stats WITHOUT
                // populating PreCPUStats, which breaks the standard CPU% delta formula
                // (cpu_delta / system_delta * cpus * 100). The result is a lifetime average
                // instead of instantaneous CPU%, causing readings that are off by an order
                // of magnitude (typically far too low) versus what Portainer/`docker stats`
                // report. With OneShot=false + Stream=false the daemon internally samples
                // twice ~1s apart and returns a single response with proper pre-stats.
                var statsTask = _dockerClient.Containers.GetContainerStatsAsync(
                    containerId,
                    new ContainerStatsParameters { Stream = false, OneShot = false },
                    progress,
                    cts.Token);

                var completedTask = await Task.WhenAny(tcs.Task, statsTask);
                if (completedTask == tcs.Task)
                {
                    var stats = await tcs.Task;
                    return MapStatsResponse(containerId, stats);
                }

                // If Docker task completed first, observe any exception
                await statsTask;

                if (tcs.Task.IsCompletedSuccessfully)
                {
                    var stats = await tcs.Task;
                    return MapStatsResponse(containerId, stats);
                }

                _logger.LogWarning("Docker stats task completed for container {ContainerId} but no stats were received", containerId);
                return MapStatsResponse(containerId, null);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning("Stats collection timed out for container {ContainerId} after {Timeout} seconds", containerId, DefaultStatsTimeoutSeconds);
                throw new TimeoutException($"Stats collection timed out for container {containerId}");
            }
        }

        public async IAsyncEnumerable<Models.ContainerStatsResponse> StreamContainerStatsAsync(
            string containerId, 
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _logger.LogTrace("Starting stats stream for container {ContainerId} using Docker native streaming", containerId);

            // Create a channel to convert IProgress callbacks to IAsyncEnumerable
            var channel = System.Threading.Channels.Channel.CreateUnbounded<Models.ContainerStatsResponse>();

            // Start the Docker streaming in a background task
            _ = Task.Run(async () =>
            {
                var progress = new SyncProgress<DockerStatsResponse>(stats =>
                {
                    _logger.LogTrace("Received stats from Docker stream for container {ContainerId}", containerId);
                    
                    try
                    {
                        var response = MapStatsResponse(containerId, stats);
                        channel.Writer.TryWrite(response);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error processing stats in progress callback for container {ContainerId}", containerId);
                    }
                });

                try
                {
                    _logger.LogTrace("Starting Docker GetContainerStatsAsync with Stream=true for container {ContainerId}", containerId);
                    
                    await _dockerClient.Containers.GetContainerStatsAsync(
                        containerId,
                        new ContainerStatsParameters 
                        { 
                            Stream = true,  // Enable continuous streaming
                            OneShot = false // Not a one-shot request
                        },
                        progress,
                        cancellationToken);
                    
                    _logger.LogTrace("Docker stats stream completed for container {ContainerId}", containerId);
                }
                catch (OperationCanceledException)
                {
                    _logger.LogTrace("Stats stream cancelled for container {ContainerId}", containerId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Error in Docker stats stream for container {ContainerId}", containerId);
                }
                finally
                {
                    channel.Writer.Complete();
                    _logger.LogTrace("Channel writer completed for container {ContainerId}", containerId);
                }
            }, cancellationToken);

            // Yield stats as they arrive from the channel
            await foreach (var stats in channel.Reader.ReadAllAsync(cancellationToken))
            {
                yield return stats;
            }

            _logger.LogTrace("Stats stream enumeration ended for container {ContainerId}", containerId);
            
            // Note: streamTask continues running until cancellation - this is intentional
            // The Docker stream is infinite, and we want to keep streaming as long as the consumer is reading
        }

        public async Task<Models.ContainerLogsResponse> GetContainerLogsAsync(string containerId, int tailLines = 100, CancellationToken cancellationToken = default)
        {
            _logger.LogDebug("Getting logs for container {ContainerId}, tail={TailLines}", containerId, tailLines);

            var logsParams = new ContainerLogsParameters
            {
                ShowStdout = true,
                ShowStderr = true,
                Timestamps = true,
                Tail = tailLines > 0 ? tailLines.ToString() : "all"
            };

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(10));

            // Use the Enhanced API that returns a MultiplexedStream directly
            var logsStream = await _dockerClient.Containers.GetContainerLogsAsync(containerId, logsParams, cts.Token);

            // The new API returns MultiplexedStream directly
            using var stdoutStream = new MemoryStream();
            using var stderrStream = new MemoryStream();

            // Use CopyOutputToAsync to demultiplex stdout and stderr
            await logsStream.CopyOutputToAsync(Stream.Null, stdoutStream, stderrStream, cts.Token);

            // Convert streams to text
            var stdoutText = System.Text.Encoding.UTF8.GetString(stdoutStream.ToArray());
            var stderrText = System.Text.Encoding.UTF8.GetString(stderrStream.ToArray());

            // Combine and split into lines
            var logLines = new List<string>();

            if (!string.IsNullOrEmpty(stdoutText))
            {
                logLines.AddRange(stdoutText.Split('\n', StringSplitOptions.RemoveEmptyEntries));
            }

            if (!string.IsNullOrEmpty(stderrText))
            {
                logLines.AddRange(stderrText.Split('\n', StringSplitOptions.RemoveEmptyEntries));
            }

            _logger.LogDebug("Retrieved {Count} log lines for container {ContainerId}", logLines.Count, containerId);

            return new Models.ContainerLogsResponse
            {
                ContainerId = containerId,
                Timestamp = DateTime.UtcNow,
                LogLines = logLines.Count,
                Logs = logLines
            };
        }

        public async IAsyncEnumerable<string> StreamContainerLogsAsync(
            string containerId,
            bool follow = true,
            int tailLines = 100,
            bool timestamps = true,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _logger.LogInformation("Starting log stream for container {ContainerId} (follow={Follow}, tail={Tail})", 
                containerId, follow, tailLines);

            var logsParams = new ContainerLogsParameters
            {
                ShowStdout = true,
                ShowStderr = true,
                Follow = follow,
                Timestamps = timestamps,
                Tail = tailLines > 0 ? tailLines.ToString() : "all"
            };

            MultiplexedStream logsStream = null!;
            try
            {
                _logger.LogDebug("Calling Docker API to get container logs stream");
                
                // Get the multiplexed log stream from Docker
                logsStream = await _dockerClient.Containers.GetContainerLogsAsync(
                    containerId,
                    logsParams,
                    cancellationToken);

                _logger.LogDebug("Successfully got log stream from Docker, starting to read");

                // Use channels for async streaming
                var channel = System.Threading.Channels.Channel.CreateUnbounded<string>();

                // Background task to read from Docker stream and write to channel
                var readerTask = Task.Run(async () =>
                {
                    try
                    {
                        using var stdoutStream = new MemoryStream();
                        using var stderrStream = new MemoryStream();

                        // For streaming logs, we need to read continuously
                        var buffer = new byte[4096];
                        int readCount = 0;
                        
                        _logger.LogDebug("Starting read loop for container logs");
                        
                        while (!cancellationToken.IsCancellationRequested)
                        {
                            _logger.LogTrace("Calling ReadOutputAsync, iteration {Count}", ++readCount);
                            
                            // Read from the multiplexed stream
                            var result = await logsStream.ReadOutputAsync(buffer, 0, buffer.Length, cancellationToken);
                            
                            _logger.LogTrace("ReadOutputAsync returned: EOF={EOF}, Count={Count}, Target={Target}", 
                                result.EOF, result.Count, result.Target);
                            
                            if (result.EOF)
                            {
                                _logger.LogDebug("Reached end of log stream for container {ContainerId} after {ReadCount} reads", 
                                    containerId, readCount);
                                break;
                            }

                            if (result.Count > 0)
                            {
                                _logger.LogDebug("Read {ByteCount} bytes from {Target}", result.Count, result.Target);
                                
                                // Convert bytes to string and write to channel
                                var logLine = result.Target == MultiplexedStream.TargetStream.StandardOut 
                                    ? $"[stdout] {System.Text.Encoding.UTF8.GetString(buffer, 0, result.Count)}"
                                    : $"[stderr] {System.Text.Encoding.UTF8.GetString(buffer, 0, result.Count)}";

                                // Split by newlines and send each line
                                var lines = logLine.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                                _logger.LogDebug("Split into {LineCount} lines", lines.Length);
                                
                                foreach (var line in lines)
                                {
                                    _logger.LogTrace("Writing line to channel: {Line}", line.Length > 100 ? line.Substring(0, 100) + "..." : line);
                                    await channel.Writer.WriteAsync(line, cancellationToken);
                                }
                            }
                            else
                            {
                                _logger.LogTrace("ReadOutputAsync returned 0 bytes, continuing");
                            }

                            // Small delay to prevent tight loop
                            if (!follow)
                            {
                                await Task.Delay(10, cancellationToken);
                            }
                        }
                        
                        _logger.LogDebug("Exited read loop, total reads: {ReadCount}", readCount);
                    }
                    catch (OperationCanceledException)
                    {
                        _logger.LogDebug("Log stream cancelled for container {ContainerId}", containerId);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error streaming logs for container {ContainerId}", containerId);
                    }
                    finally
                    {
                        _logger.LogDebug("Completing channel writer");
                        channel.Writer.Complete();
                    }
                }, cancellationToken);

                _logger.LogDebug("Starting to yield lines from channel");
                
                // Yield log lines from channel
                int yieldCount = 0;
                await foreach (var logLine in channel.Reader.ReadAllAsync(cancellationToken))
                {
                    _logger.LogTrace("Yielding line {Count}", ++yieldCount);
                    yield return logLine;
                }

                _logger.LogDebug("Yielded {Count} log lines total", yieldCount);
                await readerTask;
            }
            finally
            {
                logsStream?.Dispose();
                _logger.LogInformation("Log stream ended for container {ContainerId}", containerId);
            }
        }

        public async Task<Models.ContainerInspectResponse> InspectContainerAsync(string containerId, CancellationToken cancellationToken = default)
        {
            _logger.LogDebug("Inspecting container {ContainerId}", containerId);

            var container = await _dockerClient.Containers.InspectContainerAsync(containerId, cancellationToken);

            var state = container.State;
            return new Models.ContainerInspectResponse
            {
                ContainerId = containerId,
                Name = container.Name,
                State = new Models.ContainerState
                {
                    Status = state?.Status ?? "unknown",
                    Running = state?.Running ?? false,
                    Paused = state?.Paused ?? false,
                    Restarting = state?.Restarting ?? false,
                    Pid = state?.Pid ?? 0,
                    StartedAt = DateTime.TryParse(state?.StartedAt, out var startedAt) ? startedAt : DateTime.MinValue,
                    FinishedAt = DateTime.TryParse(state?.FinishedAt, out var finishedAt) ? finishedAt : DateTime.MinValue
                },
                Created = container.Created,
                Image = container.Image,
                Platform = container.Platform
            };
        }

        public async Task<Models.ContainerListResponse> ListContainersAsync(string? label = null, bool all = false, CancellationToken cancellationToken = default)
        {
            _logger.LogDebug("Listing containers on this node (label={Label}, all={All})", label, all);

            var parameters = new ContainersListParameters
            {
                All = all
            };

            if (!string.IsNullOrWhiteSpace(label))
            {
                parameters.Filters = new Dictionary<string, IDictionary<string, bool>>
                {
                    ["label"] = new Dictionary<string, bool>
                    {
                        [label] = true
                    }
                };
            }

            var containers = await _dockerClient.Containers.ListContainersAsync(parameters, cancellationToken);
            var nodeId = Environment.GetEnvironmentVariable("NODE_ID") ?? "unknown";

            return new Models.ContainerListResponse
            {
                NodeId = nodeId,
                Timestamp = DateTime.UtcNow,
                ContainerCount = containers.Count,
                Containers = containers.Select(c => new Models.ContainerSummary
                {
                    Id = c.ID,
                    Names = c.Names,
                    Image = c.Image,
                    State = c.State,
                    Status = c.Status,
                    Labels = c.Labels ?? new Dictionary<string, string>()
                }).ToList()
            };
        }

        private static Models.ContainerStatsResponse MapStatsResponse(string containerId, DockerStatsResponse? stats)
        {
            if (stats == null)
            {
                return new Models.ContainerStatsResponse
                {
                    ContainerId = containerId,
                    Timestamp = DateTime.UtcNow,
                    Cpu = new Models.CpuStats(),
                    Memory = new Models.MemoryStats(),
                    Network = new Models.NetworkStats(),
                    BlockIo = new Models.BlockIoStats(),
                    Pids = 0
                };
            }

            // CPU percentage calculation
            var totalUsage = stats.CPUStats?.CPUUsage?.TotalUsage ?? 0;
            var preTotalUsage = stats.PreCPUStats?.CPUUsage?.TotalUsage ?? 0;
            var cpuDelta = totalUsage - preTotalUsage;

            var systemUsage = stats.CPUStats?.SystemUsage ?? 0;
            var preSystemUsage = stats.PreCPUStats?.SystemUsage ?? 0;
            var systemDelta = systemUsage - preSystemUsage;

            var onlineCpus = (uint)(stats.CPUStats?.OnlineCPUs ?? (ulong)(stats.CPUStats?.CPUUsage?.PercpuUsage?.Count ?? 1));
            if (onlineCpus == 0)
            {
                onlineCpus = 1;
            }

            var cpuPercent = 0.0;
            if (systemDelta > 0 && cpuDelta > 0)
            {
                cpuPercent = (double)cpuDelta / systemDelta * onlineCpus * 100.0;
            }

            // Memory
            var memoryUsage = stats.MemoryStats?.Usage ?? 0;
            var memoryLimit = stats.MemoryStats?.Limit ?? 0;
            var memoryPercent = memoryLimit > 0 ? (double)memoryUsage / memoryLimit * 100.0 : 0.0;

            // Network I/O
            var networkRx = stats.Networks?.Values.Sum(n => (long)(n?.RxBytes ?? 0)) ?? 0;
            var networkTx = stats.Networks?.Values.Sum(n => (long)(n?.TxBytes ?? 0)) ?? 0;

            // Block I/O
            var blockRead = stats.BlkioStats?.IoServiceBytesRecursive?
                .Where(io => io != null && io.Op == "read")
                .Sum(io => (long)(io?.Value ?? 0)) ?? 0;
            var blockWrite = stats.BlkioStats?.IoServiceBytesRecursive?
                .Where(io => io != null && io.Op == "write")
                .Sum(io => (long)(io?.Value ?? 0)) ?? 0;

            return new Models.ContainerStatsResponse
            {
                ContainerId = containerId,
                Timestamp = DateTime.UtcNow,
                Cpu = new Models.CpuStats
                {
                    UsagePercent = Math.Round(cpuPercent, 2),
                    TotalUsage = totalUsage,
                    SystemUsage = systemUsage,
                    OnlineCpus = onlineCpus
                },
                Memory = new Models.MemoryStats
                {
                    UsageBytes = memoryUsage,
                    LimitBytes = memoryLimit,
                    UsagePercent = Math.Round(memoryPercent, 2),
                    MaxUsageBytes = stats.MemoryStats?.MaxUsage ?? 0
                },
                Network = new Models.NetworkStats
                {
                    RxBytes = networkRx,
                    TxBytes = networkTx
                },
                BlockIo = new Models.BlockIoStats
                {
                    ReadBytes = blockRead,
                    WriteBytes = blockWrite
                },
                Pids = stats.PidsStats?.Current ?? 0
            };
        }

        public async Task<IReadOnlyList<Models.ContainerFileItemResponse>> ListFilesAsync(
            string containerId,
            string path,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(containerId);
            var normalizedPath = NormalizeContainerPath(path);

            _logger.LogDebug("Listing files in container {ContainerId} at path {Path}", containerId, normalizedPath);

            // Fast path: use non-recursive exec inspection to avoid tar-streaming gigabytes of container files
            try
            {
                var execItems = await ListFilesViaExecAsync(containerId, normalizedPath, cancellationToken);
                if (execItems != null)
                {
                    return execItems;
                }
            }
            catch (DockerContainerNotFoundException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Exec-based file listing not available for container {ContainerId} at path {Path}, falling back to archive", containerId, normalizedPath);
            }

            return await ListFilesViaArchiveAsync(containerId, normalizedPath, cancellationToken);
        }

        private async Task<IReadOnlyList<Models.ContainerFileItemResponse>?> ListFilesViaExecAsync(
            string containerId,
            string normalizedPath,
            CancellationToken cancellationToken)
        {
            var script = "dir=\"$1\"\ncd \"$dir\" 2>/dev/null || exit 1\nfor f in .* *; do\n  [ \"$f\" = \".\" ] || [ \"$f\" = \"..\" ] && continue\n  [ -e \"$f\" ] || [ -L \"$f\" ] || continue\n  if [ -d \"$f\" ]; then\n    type=\"d\"\n    size=0\n  else\n    type=\"f\"\n    size=$(wc -c < \"$f\" 2>/dev/null || stat -c %s \"$f\" 2>/dev/null || echo 0)\n  fi\n  mtime=$(stat -c %Y \"$f\" 2>/dev/null || date +%s)\n  mode=$(stat -c %a \"$f\" 2>/dev/null || echo \"755\")\n  printf \"%s\\t%s\\t%s\\t%s\\t%s\\n\" \"$type\" \"$size\" \"$mtime\" \"$mode\" \"$f\"\ndone";

            var execCreateParams = new ContainerExecCreateParameters
            {
                Cmd = ["/bin/sh", "-c", script, "--", normalizedPath],
                AttachStdout = true,
                AttachStderr = true,
                AttachStdin = false,
                TTY = false
            };

            var exec = await _dockerClient.Exec.CreateContainerExecAsync(containerId, execCreateParams, cancellationToken);
            using var stream = await _dockerClient.Exec.StartContainerExecAsync(exec.ID, new ContainerExecStartParameters { Detach = false, TTY = false }, cancellationToken);

            using var stdoutMs = new MemoryStream();
            using var stderrMs = new MemoryStream();
            await stream.CopyOutputToAsync(Stream.Null, stdoutMs, stderrMs, cancellationToken);

            var output = Encoding.UTF8.GetString(stdoutMs.ToArray());
            var items = new List<Models.ContainerFileItemResponse>();
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);

            foreach (var rawLine in lines)
            {
                var line = rawLine.TrimEnd('\r');
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                var parts = line.Split('\t', 5);
                if (parts.Length < 5)
                {
                    continue;
                }

                var type = parts[0];
                var sizeStr = parts[1];
                var mtimeStr = parts[2];
                var modeStr = parts[3];
                var name = parts[4];

                var isDir = type == "d";
                long.TryParse(sizeStr, out var size);
                var lastModified = DateTime.UtcNow;
                if (long.TryParse(mtimeStr, out var mtimeSeconds) && mtimeSeconds > 0)
                {
                    lastModified = DateTimeOffset.FromUnixTimeSeconds(mtimeSeconds).UtcDateTime;
                }

                var itemSubPath = (normalizedPath.TrimEnd('/') + "/" + name.TrimStart('/')).Replace("//", "/");
                var permissions = FormatOctalPermissions(modeStr, isDir);

                items.Add(new Models.ContainerFileItemResponse
                {
                    Name = name,
                    Path = itemSubPath,
                    IsDirectory = isDir,
                    Size = isDir ? 0 : size,
                    LastModified = lastModified,
                    Extension = isDir ? null : Path.GetExtension(name),
                    Permissions = permissions
                });
            }

            return items.OrderByDescending(i => i.IsDirectory).ThenBy(i => i.Name).ToList();
        }

        private static string FormatOctalPermissions(string modeStr, bool isDirectory)
        {
            var fallback = isDirectory ? "drwxr-xr-x" : "-rw-r--r--";
            if (string.IsNullOrWhiteSpace(modeStr))
            {
                return fallback;
            }

            try
            {
                var octalValue = Convert.ToInt32(modeStr.Trim(), 8);
                return FormatPermissions(octalValue, isDirectory);
            }
            catch
            {
                return fallback;
            }
        }

        private async Task<IReadOnlyList<Models.ContainerFileItemResponse>> ListFilesViaArchiveAsync(
            string containerId,
            string normalizedPath,
            CancellationToken cancellationToken)
        {
            try
            {
                var archive = await _dockerClient.Containers.GetArchiveFromContainerAsync(
                    containerId,
                    new ContainerPathStatParameters { Path = normalizedPath },
                    false,
                    cancellationToken);

                using var memoryStream = new MemoryStream();
                if (archive.Stream is not null)
                {
                    await archive.Stream.CopyToAsync(memoryStream, cancellationToken);
                }
                memoryStream.Position = 0;

                var items = new List<Models.ContainerFileItemResponse>();
                using var tarReader = new System.Formats.Tar.TarReader(memoryStream);

                string? rootEntryPrefix = null;

                while (await tarReader.GetNextEntryAsync(cancellationToken: cancellationToken) is { } entry)
                {
                    var entryName = entry.Name.TrimStart('/');
                    if (string.IsNullOrEmpty(entryName))
                    {
                        continue;
                    }

                    if (rootEntryPrefix == null)
                    {
                        // The first entry is usually the queried directory itself
                        rootEntryPrefix = entryName.TrimEnd('/') + "/";
                        if (entry.EntryType != System.Formats.Tar.TarEntryType.Directory)
                        {
                            // If the queried path itself was a single file, return it
                            var fileName = Path.GetFileName(normalizedPath);
                            items.Add(new Models.ContainerFileItemResponse
                            {
                                Name = fileName,
                                Path = normalizedPath,
                                IsDirectory = false,
                                Size = entry.Length,
                                LastModified = entry.ModificationTime.UtcDateTime,
                                Extension = Path.GetExtension(fileName),
                                Permissions = FormatPermissions((int)entry.Mode, false)
                            });
                            return items;
                        }
                        continue;
                    }

                    // Strip root prefix if present
                    var relative = entryName;
                    if (relative.StartsWith(rootEntryPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        relative = relative[rootEntryPrefix.Length..];
                    }

                    relative = relative.Trim('/');
                    if (string.IsNullOrEmpty(relative))
                    {
                        continue;
                    }

                    // Only take immediate children (no subsequent slashes)
                    if (relative.Contains('/'))
                    {
                        continue;
                    }

                    var isDir = entry.EntryType == System.Formats.Tar.TarEntryType.Directory;
                    var itemSubPath = normalizedPath.TrimEnd('/') + "/" + relative;

                    items.Add(new Models.ContainerFileItemResponse
                    {
                        Name = relative,
                        Path = itemSubPath,
                        IsDirectory = isDir,
                        Size = isDir ? 0 : entry.Length,
                        LastModified = entry.ModificationTime.UtcDateTime,
                        Extension = isDir ? null : Path.GetExtension(relative),
                        Permissions = FormatPermissions((int)entry.Mode, isDir)
                    });
                }

                return items.OrderByDescending(i => i.IsDirectory).ThenBy(i => i.Name).ToList();
            }
            catch (DockerContainerNotFoundException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to list archive in container {ContainerId} at path {Path}", containerId, normalizedPath);
                return [];
            }
        }

        public async Task<string> GetFileContentTextAsync(
            string containerId,
            string path,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(containerId);
            var normalizedPath = NormalizeContainerPath(path);

            // Fast path: use exec to read file content directly
            try
            {
                var content = await GetFileContentViaExecAsync(containerId, normalizedPath, cancellationToken);
                if (content != null)
                {
                    return content;
                }
            }
            catch (FileNotFoundException)
            {
                throw;
            }
            catch (DockerContainerNotFoundException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Exec-based file read not available for container {ContainerId} at path {Path}, falling back to archive", containerId, normalizedPath);
            }

            return await GetFileContentViaArchiveAsync(containerId, normalizedPath, cancellationToken);
        }

        private async Task<string?> GetFileContentViaExecAsync(
            string containerId,
            string normalizedPath,
            CancellationToken cancellationToken)
        {
            var script = "file=\"$1\"\nif [ ! -e \"$file\" ] && [ ! -L \"$file\" ]; then\n  echo \"__GS_NOT_FOUND__\" >&2\n  exit 1\nfi\ncat -- \"$file\"";

            var execCreateParams = new ContainerExecCreateParameters
            {
                Cmd = ["/bin/sh", "-c", script, "--", normalizedPath],
                AttachStdout = true,
                AttachStderr = true,
                AttachStdin = false,
                TTY = false
            };

            var exec = await _dockerClient.Exec.CreateContainerExecAsync(containerId, execCreateParams, cancellationToken);
            using var stream = await _dockerClient.Exec.StartContainerExecAsync(exec.ID, new ContainerExecStartParameters { Detach = false, TTY = false }, cancellationToken);

            using var stdoutMs = new MemoryStream();
            using var stderrMs = new MemoryStream();
            await stream.CopyOutputToAsync(Stream.Null, stdoutMs, stderrMs, cancellationToken);

            var stderr = Encoding.UTF8.GetString(stderrMs.ToArray());
            if (stderr.Contains("__GS_NOT_FOUND__"))
            {
                throw new FileNotFoundException($"File '{normalizedPath}' was not found in container {containerId}.");
            }

            return Encoding.UTF8.GetString(stdoutMs.ToArray());
        }

        private async Task<string> GetFileContentViaArchiveAsync(
            string containerId,
            string normalizedPath,
            CancellationToken cancellationToken)
        {
            try
            {
                var archive = await _dockerClient.Containers.GetArchiveFromContainerAsync(
                    containerId,
                    new ContainerPathStatParameters { Path = normalizedPath },
                    false,
                    cancellationToken);

                using var memoryStream = new MemoryStream();
                if (archive.Stream is not null)
                {
                    await archive.Stream.CopyToAsync(memoryStream, cancellationToken);
                }
                memoryStream.Position = 0;

                using var tarReader = new System.Formats.Tar.TarReader(memoryStream);
                while (await tarReader.GetNextEntryAsync(cancellationToken: cancellationToken) is { } entry)
                {
                    if (entry.DataStream != null && (entry.EntryType == System.Formats.Tar.TarEntryType.RegularFile || entry.EntryType == System.Formats.Tar.TarEntryType.V7RegularFile))
                    {
                        using var reader = new StreamReader(entry.DataStream, Encoding.UTF8);
                        return await reader.ReadToEndAsync(cancellationToken);
                    }
                }

                throw new FileNotFoundException($"File '{normalizedPath}' was not found in container archive.");
            }
            catch (DockerApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                throw new FileNotFoundException($"File '{normalizedPath}' was not found in container {containerId}.", ex);
            }
        }

        public async Task<(Stream Stream, string ContentType, string FileName)> GetFileStreamAsync(
            string containerId,
            string path,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(containerId);
            var normalizedPath = NormalizeContainerPath(path);
            var fileName = Path.GetFileName(normalizedPath);

            try
            {
                var archive = await _dockerClient.Containers.GetArchiveFromContainerAsync(
                    containerId,
                    new ContainerPathStatParameters { Path = normalizedPath },
                    false,
                    cancellationToken);

                using var memoryStream = new MemoryStream();
                if (archive.Stream is not null)
                {
                    await archive.Stream.CopyToAsync(memoryStream, cancellationToken);
                }
                memoryStream.Position = 0;

                using var tarReader = new System.Formats.Tar.TarReader(memoryStream);
                while (await tarReader.GetNextEntryAsync(cancellationToken: cancellationToken) is { } entry)
                {
                    if (entry.DataStream != null && (entry.EntryType == System.Formats.Tar.TarEntryType.RegularFile || entry.EntryType == System.Formats.Tar.TarEntryType.V7RegularFile))
                    {
                        var ms = new MemoryStream();
                        await entry.DataStream.CopyToAsync(ms, cancellationToken);
                        ms.Position = 0;
                        return (ms, "application/octet-stream", fileName);
                    }
                }

                throw new FileNotFoundException($"File '{normalizedPath}' was not found in container archive.");
            }
            catch (DockerApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                throw new FileNotFoundException($"File '{normalizedPath}' was not found in container {containerId}.", ex);
            }
        }

        public async Task SaveFileContentTextAsync(
            string containerId,
            string path,
            string content,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(containerId);
            var normalizedPath = NormalizeContainerPath(path);
            var fileName = Path.GetFileName(normalizedPath);
            var parentDir = Path.GetDirectoryName(normalizedPath)?.Replace('\\', '/') ?? "/";

            var contentBytes = Encoding.UTF8.GetBytes(content);
            using var fileDataStream = new MemoryStream(contentBytes);

            using var tarMs = new MemoryStream();
            using (var tarWriter = new System.Formats.Tar.TarWriter(tarMs, System.Formats.Tar.TarEntryFormat.Pax, leaveOpen: true))
            {
                var entry = new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, fileName)
                {
                    DataStream = fileDataStream,
                    ModificationTime = DateTimeOffset.UtcNow,
                    Mode = (UnixFileMode)0644
                };
                await tarWriter.WriteEntryAsync(entry, cancellationToken);
            }

            tarMs.Position = 0;
            await _dockerClient.Containers.ExtractArchiveToContainerAsync(
                containerId,
                new CopyToContainerParameters { AllowOverwriteDirWithFile = true, Path = parentDir },
                tarMs,
                cancellationToken);

            _logger.LogInformation("Saved text file to container {ContainerId} at {Path}", containerId, normalizedPath);
        }

        public async Task UploadFileAsync(
            string containerId,
            string directoryPath,
            string fileName,
            Stream content,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(containerId);
            ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
            var normalizedDir = NormalizeContainerPath(directoryPath);
            var safeFileName = Path.GetFileName(fileName);

            using var memoryContent = new MemoryStream();
            await content.CopyToAsync(memoryContent, cancellationToken);
            memoryContent.Position = 0;

            using var tarMs = new MemoryStream();
            using (var tarWriter = new System.Formats.Tar.TarWriter(tarMs, System.Formats.Tar.TarEntryFormat.Pax, leaveOpen: true))
            {
                var entry = new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, safeFileName)
                {
                    DataStream = memoryContent,
                    ModificationTime = DateTimeOffset.UtcNow,
                    Mode = (UnixFileMode)0644
                };
                await tarWriter.WriteEntryAsync(entry, cancellationToken);
            }

            tarMs.Position = 0;
            await _dockerClient.Containers.ExtractArchiveToContainerAsync(
                containerId,
                new CopyToContainerParameters { AllowOverwriteDirWithFile = true, Path = normalizedDir },
                tarMs,
                cancellationToken);

            _logger.LogInformation("Uploaded file {FileName} to container {ContainerId} at {Directory}", safeFileName, containerId, normalizedDir);
        }

        public async Task CreateDirectoryAsync(
            string containerId,
            string path,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(containerId);
            var normalizedPath = NormalizeContainerPath(path);
            var parentDir = Path.GetDirectoryName(normalizedPath)?.Replace('\\', '/') ?? "/";
            var dirName = Path.GetFileName(normalizedPath.TrimEnd('/')) + "/";

            using var tarMs = new MemoryStream();
            using (var tarWriter = new System.Formats.Tar.TarWriter(tarMs, System.Formats.Tar.TarEntryFormat.Pax, leaveOpen: true))
            {
                var entry = new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.Directory, dirName)
                {
                    ModificationTime = DateTimeOffset.UtcNow,
                    Mode = (UnixFileMode)0755
                };
                await tarWriter.WriteEntryAsync(entry, cancellationToken);
            }

            tarMs.Position = 0;
            await _dockerClient.Containers.ExtractArchiveToContainerAsync(
                containerId,
                new CopyToContainerParameters { AllowOverwriteDirWithFile = true, Path = parentDir },
                tarMs,
                cancellationToken);

            _logger.LogInformation("Created directory in container {ContainerId} at {Path}", containerId, normalizedPath);
        }

        public async Task DeleteFileOrDirectoryAsync(
            string containerId,
            string path,
            bool recursive = false,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(containerId);
            var normalizedPath = NormalizeContainerPath(path);
            var rmCmd = recursive ? $"rm -rf \"{normalizedPath}\"" : $"rm -f \"{normalizedPath}\" || rmdir \"{normalizedPath}\"";

            var execCreateParams = new ContainerExecCreateParameters
            {
                Cmd = ["/bin/sh", "-c", rmCmd],
                AttachStdout = true,
                AttachStderr = true,
                AttachStdin = false,
                TTY = false
            };

            var exec = await _dockerClient.Exec.CreateContainerExecAsync(containerId, execCreateParams, cancellationToken);
            using var stream = await _dockerClient.Exec.StartContainerExecAsync(exec.ID, new ContainerExecStartParameters { Detach = false, TTY = false }, cancellationToken);

            var buffer = new byte[1024];
            while (await stream.ReadOutputAsync(buffer, 0, buffer.Length, cancellationToken) is { Count: > 0 }) { }

            _logger.LogInformation("Deleted item {Path} (recursive={Recursive}) in container {ContainerId}", normalizedPath, recursive, containerId);
        }

        private static string NormalizeContainerPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return "/";
            }

            var normalized = path.Replace('\\', '/').Trim();
            return normalized.StartsWith('/') ? normalized : "/" + normalized;
        }

        private static string FormatPermissions(int mode, bool isDirectory)
        {
            var typeChar = isDirectory ? 'd' : '-';
            var r1 = (mode & 0400) != 0 ? 'r' : '-';
            var w1 = (mode & 0200) != 0 ? 'w' : '-';
            var x1 = (mode & 0100) != 0 ? 'x' : '-';
            var r2 = (mode & 0040) != 0 ? 'r' : '-';
            var w2 = (mode & 0020) != 0 ? 'w' : '-';
            var x2 = (mode & 0010) != 0 ? 'x' : '-';
            var r3 = (mode & 0004) != 0 ? 'r' : '-';
            var w3 = (mode & 0002) != 0 ? 'w' : '-';
            var x3 = (mode & 0001) != 0 ? 'x' : '-';

            return $"{typeChar}{r1}{w1}{x1}{r2}{w2}{x2}{r3}{w3}{x3}";
        }
    }

    /// <summary>
    /// Synchronous progress reporter to avoid async SynchronizationContext delays with Progress&lt;T&gt;.
    /// </summary>
    internal sealed class SyncProgress<T> : IProgress<T>
    {
        private readonly Action<T> _handler;

        public SyncProgress(Action<T> handler)
        {
            _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        }

        public void Report(T value) => _handler(value);
    }
}
