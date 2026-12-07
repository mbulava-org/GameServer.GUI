using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using GameServer.API.Dtos.V2;
using GameServer.API.Interfaces;
using GameServer.API.Models;
using GameServer.API.Models.V2;
using GameServer.API.Repositories.V2;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace GameServer.API.Services.V2;

public sealed class GameServerFilesService(
    IGameServerRepository gameServerRepository,
    IMountTypeConfigRepository mountTypeConfigRepository,
    INodeAgentDiscovery nodeAgentDiscovery,
    IHttpClientFactory httpClientFactory,
    IMemoryCache memoryCache,
    ILogger<GameServerFilesService> logger,
    IServerResourceMonitor? serverResourceMonitor = null,
    IGameTypeRepository? gameTypeRepository = null)
    : IGameServerFilesService
{
    private const string ListCachePrefix = "files:list";
    private static readonly TimeSpan ListCacheTtl = TimeSpan.FromSeconds(30);
    private readonly object listCacheKeysLock = new();
    private readonly HashSet<string> listCacheKeys = new(StringComparer.Ordinal);
    private long listCacheHits;
    private long listCacheMisses;
    private long listCacheWrites;
    private long listCacheInvalidationRemovals;

    private static string NormalizePathPart(string? value)
    {
        var normalized = string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : value.Replace('\\', '/').Trim();

        return normalized;
    }

    private static string BuildListCacheKey(string serverId, string volumeContainerPath, string? subPath, int page, int pageSize)
    {
        return string.Join('|',
            ListCachePrefix,
            NormalizePathPart(serverId),
            NormalizePathPart(volumeContainerPath),
            NormalizePathPart(subPath),
            page.ToString(CultureInfo.InvariantCulture),
            pageSize.ToString(CultureInfo.InvariantCulture));
    }

    private static string BuildListCachePrefix(string serverId, string volumeContainerPath)
    {
        return string.Join('|',
            ListCachePrefix,
            NormalizePathPart(serverId),
            NormalizePathPart(volumeContainerPath));
    }
    public async Task<PagedFileListDto> ListFilesAsync(
        string serverId,
        string volumeContainerPath,
        string? subPath = null,
        int page = 1,
        int pageSize = 250,
        string? search = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 25, 1000);

        var shouldCacheList = string.IsNullOrWhiteSpace(search);
        var cacheKey = shouldCacheList
            ? BuildListCacheKey(serverId, volumeContainerPath, subPath, page, pageSize)
            : null;

        if (cacheKey is not null && memoryCache.TryGetValue(cacheKey, out PagedFileListDto? cached) && cached is not null)
        {
            RecordListCacheTelemetry(isHit: true, serverId, volumeContainerPath);
            return cached;
        }

        if (shouldCacheList)
        {
            RecordListCacheTelemetry(isHit: false, serverId, volumeContainerPath);
        }

        var windowsAgent = await TryResolveWindowsAgentAsync(serverId, cancellationToken).ConfigureAwait(false);
        if (windowsAgent is not null)
        {
            var winTarget = await ResolveWindowsVolumeTargetAsync(serverId, volumeContainerPath, subPath, cancellationToken).ConfigureAwait(false);
            var client = httpClientFactory.CreateClient();
            var url = BuildWindowsAgentFileUrl(windowsAgent.InternalUrl, serverId, suffix: null, winTarget.SubPath, winTarget.RootPath);

            var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var nodes = await response.Content.ReadFromJsonAsync<List<WindowsAgentFileNodeDto>>(cancellationToken: cancellationToken).ConfigureAwait(false) ?? [];
                var normalizedVolume = winTarget.IsMappedVolume
                    ? string.Empty
                    : (volumeContainerPath ?? "/").Replace('\\', '/').Trim('/');
                var mapped = nodes.Select(n =>
                {
                    var rel = (n.RelativePath ?? n.Name ?? string.Empty).Replace('\\', '/').TrimStart('/');
                    if (!string.IsNullOrEmpty(normalizedVolume) && rel.StartsWith(normalizedVolume + "/", StringComparison.OrdinalIgnoreCase))
                    {
                        rel = rel[(normalizedVolume.Length + 1)..];
                    }
                    else if (!string.IsNullOrEmpty(normalizedVolume) && rel.Equals(normalizedVolume, StringComparison.OrdinalIgnoreCase))
                    {
                        rel = string.Empty;
                    }

                    return new FileItemDto
                    {
                        Name = n.Name ?? Path.GetFileName(rel),
                        Path = rel,
                        IsDirectory = n.IsDirectory,
                        Size = n.SizeBytes,
                        LastModified = n.LastModified,
                        Extension = n.IsDirectory ? null : Path.GetExtension(n.Name ?? rel),
                        Permissions = n.IsDirectory ? "drwxr-xr-x" : "-rw-r--r--"
                    };
                }).ToList();

                return FinalizeListResult(cacheKey, shouldCacheList, CreatePagedResult(mapped, page, pageSize, search));
            }
        }

        var (agent, containerId) = await ResolveAgentAndContainerAsync(serverId, cancellationToken).ConfigureAwait(false);
        if (agent != null && !string.IsNullOrWhiteSpace(containerId))
        {
            var targetPath = CombineContainerPath(volumeContainerPath, subPath);
            var client = httpClientFactory.CreateClient();
            var url = $"{agent.InternalUrl.TrimEnd('/')}/containers/{containerId}/files?path={Uri.EscapeDataString(targetPath)}";

            var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var files = await response.Content.ReadFromJsonAsync<List<FileItemDto>>(cancellationToken: cancellationToken).ConfigureAwait(false);
                if (files is not null && files.Count > 0)
                {
                    var normalizedVolume = (volumeContainerPath ?? "/").Replace('\\', '/').TrimEnd('/');
                    var normalized = files.Select(f =>
                    {
                        var p = (f.Path ?? string.Empty).Replace('\\', '/');
                        if (!string.IsNullOrEmpty(normalizedVolume) && p.StartsWith(normalizedVolume + "/", StringComparison.OrdinalIgnoreCase))
                        {
                            p = p[(normalizedVolume.Length + 1)..];
                        }
                        else if (!string.IsNullOrEmpty(normalizedVolume) && p.StartsWith(normalizedVolume, StringComparison.OrdinalIgnoreCase))
                        {
                            p = p[normalizedVolume.Length..].TrimStart('/');
                        }
                        else
                        {
                            p = p.TrimStart('/');
                        }

                        return f with { Path = p };
                    }).ToList();
                    return FinalizeListResult(cacheKey, shouldCacheList, CreatePagedResult(normalized, page, pageSize, search));
                }

                return FinalizeListResult(cacheKey, shouldCacheList, CreatePagedResult([], page, pageSize, search));
            }

            logger.LogWarning("Agent {AgentUrl} returned status {StatusCode} when listing files for container {ContainerId} at {Path}", agent.InternalUrl, response.StatusCode, containerId, targetPath);
        }

        // Fallback for GlusterFS volume storage if container is not running or unreachable
        var (glusterPath, glusterAgent, isFileBind) = await TryResolveGlusterPathAndAgentAsync(serverId, volumeContainerPath, subPath, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(glusterPath))
        {
            if (glusterAgent != null)
            {
                var client = httpClientFactory.CreateClient();
                var url = $"{glusterAgent.InternalUrl.TrimEnd('/')}/api/host/files?path={Uri.EscapeDataString(glusterPath)}";
                var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var files = await response.Content.ReadFromJsonAsync<List<FileItemDto>>(cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (files is not null && files.Count > 0)
                    {
                        var normalizedBase = glusterPath.Replace('\\', '/').TrimEnd('/');
                        var normalized = files.Select(f =>
                        {
                            var p = (f.Path ?? string.Empty).Replace('\\', '/');
                            if (!string.IsNullOrEmpty(normalizedBase) && p.StartsWith(normalizedBase + "/", StringComparison.OrdinalIgnoreCase))
                            {
                                p = p[(normalizedBase.Length + 1)..];
                            }
                            else if (!string.IsNullOrEmpty(normalizedBase) && p.StartsWith(normalizedBase, StringComparison.OrdinalIgnoreCase))
                            {
                                p = p[normalizedBase.Length..].TrimStart('/');
                            }
                            else
                            {
                                p = p.TrimStart('/');
                            }

                            return f with { Path = p };
                        }).ToList();
                        return FinalizeListResult(cacheKey, shouldCacheList, CreatePagedResult(normalized, page, pageSize, search));
                    }

                    return FinalizeListResult(cacheKey, shouldCacheList, CreatePagedResult([], page, pageSize, search));
                }
            }

            if (Directory.Exists(glusterPath))
            {
                return FinalizeListResult(cacheKey, shouldCacheList, CreatePagedResult(ListFilesFromLocalDisk(glusterPath, volumeContainerPath, subPath), page, pageSize, search));
            }
            if (isFileBind && File.Exists(glusterPath))
            {
                var fileInfo = new FileInfo(glusterPath);
                return FinalizeListResult(cacheKey, shouldCacheList, CreatePagedResult([new FileItemDto
                {
                    Name = fileInfo.Name,
                    Path = fileInfo.Name,
                    IsDirectory = false,
                    Size = fileInfo.Length,
                    LastModified = fileInfo.LastWriteTimeUtc,
                    Extension = fileInfo.Extension,
                    Permissions = "-rw-r--r--"
                }], page, pageSize, search));
            }
        }

        // Fallback to local NFS storage path if container is not running
        var (localPath, _) = await TryResolveLocalNfsPathAsync(serverId, volumeContainerPath, subPath, cancellationToken);
        if (!string.IsNullOrWhiteSpace(localPath) && Directory.Exists(localPath))
        {
            return FinalizeListResult(cacheKey, shouldCacheList, CreatePagedResult(ListFilesFromLocalDisk(localPath, volumeContainerPath, subPath), page, pageSize, search));
        }

        logger.LogDebug("No active container, GlusterFS endpoint, or local NFS directory found for server {ServerId} at volume {VolumePath}", serverId, volumeContainerPath);
        return FinalizeListResult(cacheKey, shouldCacheList, CreatePagedResult([], page, pageSize, search));
    }

    private PagedFileListDto FinalizeListResult(string? cacheKey, bool shouldCacheList, PagedFileListDto result)
    {
        if (shouldCacheList && !string.IsNullOrWhiteSpace(cacheKey))
        {
            memoryCache.Set(cacheKey, result, ListCacheTtl);
            Interlocked.Increment(ref listCacheWrites);
            lock (listCacheKeysLock)
            {
                listCacheKeys.Add(cacheKey);
            }
        }

        return result;
    }

    private void InvalidateListCache(string serverId, string volumeContainerPath)
    {
        var prefix = BuildListCachePrefix(serverId, volumeContainerPath);
        List<string> toRemove;

        lock (listCacheKeysLock)
        {
            toRemove = listCacheKeys
                .Where(key => key.StartsWith(prefix, StringComparison.Ordinal))
                .ToList();

            foreach (var key in toRemove)
            {
                listCacheKeys.Remove(key);
            }
        }

        foreach (var key in toRemove)
        {
            memoryCache.Remove(key);
        }

        if (toRemove.Count > 0)
        {
            Interlocked.Add(ref listCacheInvalidationRemovals, toRemove.Count);
            logger.LogInformation("File list cache invalidated {Count} entry(ies) for {ServerId}:{VolumePath}", toRemove.Count, serverId, volumeContainerPath);
        }
    }

    private void RecordListCacheTelemetry(bool isHit, string serverId, string volumeContainerPath)
    {
        if (isHit)
        {
            Interlocked.Increment(ref listCacheHits);
        }
        else
        {
            Interlocked.Increment(ref listCacheMisses);
        }

        var hits = Volatile.Read(ref listCacheHits);
        var misses = Volatile.Read(ref listCacheMisses);
        var total = hits + misses;
        if (total > 0 && total % 25 == 0)
        {
            var writes = Volatile.Read(ref listCacheWrites);
            var invalidated = Volatile.Read(ref listCacheInvalidationRemovals);
            var hitRate = (hits * 100.0) / total;
            logger.LogInformation(
                "File list cache stats for {ServerId}:{VolumePath} -> hit-rate {HitRate:F1}% ({Hits}/{Total}), writes {Writes}, invalidated {Invalidated}",
                serverId,
                volumeContainerPath,
                hitRate,
                hits,
                total,
                writes,
                invalidated);
        }
    }

    public FileListCacheMetricsDto GetListCacheMetrics()
    {
        var hits = Volatile.Read(ref listCacheHits);
        var misses = Volatile.Read(ref listCacheMisses);
        var writes = Volatile.Read(ref listCacheWrites);
        var invalidated = Volatile.Read(ref listCacheInvalidationRemovals);
        var total = hits + misses;
        var hitRate = total > 0 ? (hits * 100.0) / total : 0;

        int activeEntries;
        lock (listCacheKeysLock)
        {
            activeEntries = listCacheKeys.Count;
        }

        return new FileListCacheMetricsDto
        {
            Hits = hits,
            Misses = misses,
            Writes = writes,
            InvalidatedEntries = invalidated,
            ActiveEntries = activeEntries,
            HitRatePercent = Math.Round(hitRate, 1)
        };
    }

    private static PagedFileListDto CreatePagedResult(IReadOnlyList<FileItemDto> source, int page, int pageSize, string? search)
    {
        IEnumerable<FileItemDto> query = source;

        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(file =>
                file.Name.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                file.Path.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        var filtered = query.ToList();
        var totalCount = filtered.Count;
        var skip = (page - 1) * pageSize;
        var pageItems = filtered.Skip(skip).Take(pageSize).ToList();

        return new PagedFileListDto
        {
            Items = pageItems,
            TotalCount = totalCount,
            Page = page,
            PageSize = pageSize
        };
    }

    private static IReadOnlyList<FileItemDto> ListFilesFromLocalDisk(string localDirectoryPath, string volumeContainerPath, string? subPath)
    {
        var dirInfo = new DirectoryInfo(localDirectoryPath);
        if (!dirInfo.Exists)
        {
            return [];
        }

        var results = new List<FileItemDto>();
        var cleanSub = string.IsNullOrWhiteSpace(subPath) ? string.Empty : subPath.Replace('\\', '/').Trim('/');

        foreach (var dir in dirInfo.GetDirectories())
        {
            var itemRelativePath = string.IsNullOrEmpty(cleanSub) ? dir.Name : $"{cleanSub}/{dir.Name}";
            results.Add(new FileItemDto
            {
                Name = dir.Name,
                Path = itemRelativePath,
                IsDirectory = true,
                Size = 0,
                LastModified = dir.LastWriteTimeUtc,
                Extension = null,
                Permissions = "drwxr-xr-x"
            });
        }

        foreach (var file in dirInfo.GetFiles())
        {
            var itemRelativePath = string.IsNullOrEmpty(cleanSub) ? file.Name : $"{cleanSub}/{file.Name}";
            results.Add(new FileItemDto
            {
                Name = file.Name,
                Path = itemRelativePath,
                IsDirectory = false,
                Size = file.Length,
                LastModified = file.LastWriteTimeUtc,
                Extension = file.Extension,
                Permissions = "-rw-r--r--"
            });
        }

        return results.OrderByDescending(f => f.IsDirectory).ThenBy(f => f.Name).ToList();
    }

    public async Task<(Stream Stream, string ContentType, string FileName)> GetFileStreamAsync(
        string serverId,
        string volumeContainerPath,
        string subPath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var windowsAgent = await TryResolveWindowsAgentAsync(serverId, cancellationToken).ConfigureAwait(false);
        if (windowsAgent is not null)
        {
            var winTarget = await ResolveWindowsVolumeTargetAsync(serverId, volumeContainerPath, subPath, cancellationToken).ConfigureAwait(false);
            var client = httpClientFactory.CreateClient();
            var url = BuildWindowsAgentFileUrl(windowsAgent.InternalUrl, serverId, "download", winTarget.SubPath, winTarget.RootPath);

            var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                var contentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
                var fileName = response.Content.Headers.ContentDisposition?.FileNameStar
                    ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                    ?? Path.GetFileName(winTarget.SubPath);

                return (stream, contentType, fileName);
            }

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                throw new FileNotFoundException($"File not found on Windows Agent at: {winTarget.SubPath}");
            }

            throw new HttpRequestException($"Windows Agent returned status code {response.StatusCode} when downloading {winTarget.SubPath}");
        }

        var (agent, containerId) = await ResolveAgentAndContainerAsync(serverId, cancellationToken).ConfigureAwait(false);
        if (agent != null && !string.IsNullOrWhiteSpace(containerId))
        {
            var targetPath = CombineContainerPath(volumeContainerPath, subPath);
            var client = httpClientFactory.CreateClient();
            var url = $"{agent.InternalUrl.TrimEnd('/')}/containers/{containerId}/files/download?path={Uri.EscapeDataString(targetPath)}";

            var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                var contentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
                var fileName = response.Content.Headers.ContentDisposition?.FileNameStar
                    ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                    ?? Path.GetFileName(targetPath);

                return (stream, contentType, fileName);
            }

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                throw new FileNotFoundException($"File not found in container at: {targetPath}");
            }
        }

        // Fallback for GlusterFS volume storage
        var (glusterPath, glusterAgent, _) = await TryResolveGlusterPathAndAgentAsync(serverId, volumeContainerPath, subPath, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(glusterPath))
        {
            if (glusterAgent != null)
            {
                var client = httpClientFactory.CreateClient();
                var url = $"{glusterAgent.InternalUrl.TrimEnd('/')}/api/host/files/content?path={Uri.EscapeDataString(glusterPath)}";
                var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                    var contentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
                    var fileName = response.Content.Headers.ContentDisposition?.FileNameStar
                        ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                        ?? Path.GetFileName(glusterPath);

                    return (stream, contentType, fileName);
                }

                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    throw new FileNotFoundException($"File not found at GlusterFS path: {subPath}");
                }
            }

            if (File.Exists(glusterPath))
            {
                var stream = new FileStream(glusterPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var fileName = Path.GetFileName(glusterPath);
                return (stream, "application/octet-stream", fileName);
            }
        }

        // Fallback to local NFS storage path
        var (localPath, _) = await TryResolveLocalNfsPathAsync(serverId, volumeContainerPath, subPath, cancellationToken);
        if (string.IsNullOrWhiteSpace(localPath))
        {
            throw new InvalidOperationException($"Game server '{serverId}' is not currently running and local volume path could not be resolved.");
        }

        if (File.Exists(localPath))
        {
            var stream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var fileName = Path.GetFileName(localPath);
            return (stream, "application/octet-stream", fileName);
        }

        throw new FileNotFoundException($"File not found at volume path: {subPath}");
    }

    public async Task<string> GetFileContentTextAsync(
        string serverId,
        string volumeContainerPath,
        string subPath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var windowsAgent = await TryResolveWindowsAgentAsync(serverId, cancellationToken).ConfigureAwait(false);
        if (windowsAgent is not null)
        {
            var winTarget = await ResolveWindowsVolumeTargetAsync(serverId, volumeContainerPath, subPath, cancellationToken).ConfigureAwait(false);
            var client = httpClientFactory.CreateClient();
            var url = BuildWindowsAgentFileUrl(windowsAgent.InternalUrl, serverId, "content", winTarget.SubPath, winTarget.RootPath);

            var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                throw new FileNotFoundException($"File not found on Windows Agent at: {winTarget.SubPath}");
            }

            throw new HttpRequestException($"Windows Agent returned status code {response.StatusCode} when reading {winTarget.SubPath}");
        }

        var (agent, containerId) = await ResolveAgentAndContainerAsync(serverId, cancellationToken).ConfigureAwait(false);
        if (agent != null && !string.IsNullOrWhiteSpace(containerId))
        {
            var targetPath = CombineContainerPath(volumeContainerPath, subPath);
            var client = httpClientFactory.CreateClient();
            var url = $"{agent.InternalUrl.TrimEnd('/')}/containers/{containerId}/files/content?path={Uri.EscapeDataString(targetPath)}";

            var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                throw new FileNotFoundException($"File not found in container at: {targetPath}");
            }
        }

        // Fallback for GlusterFS volume storage
        var (glusterTextPath, glusterTextAgent, _) = await TryResolveGlusterPathAndAgentAsync(serverId, volumeContainerPath, subPath, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(glusterTextPath))
        {
            if (glusterTextAgent != null)
            {
                var client = httpClientFactory.CreateClient();
                var url = $"{glusterTextAgent.InternalUrl.TrimEnd('/')}/api/host/files/content?path={Uri.EscapeDataString(glusterTextPath)}";
                var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                }

                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    throw new FileNotFoundException($"File not found at GlusterFS path: {subPath}");
                }
            }

            if (File.Exists(glusterTextPath))
            {
                return await File.ReadAllTextAsync(glusterTextPath, cancellationToken).ConfigureAwait(false);
            }
        }

        // Fallback to local NFS storage path
        var (resolvedPath, _) = await TryResolveLocalNfsPathAsync(serverId, volumeContainerPath, subPath, cancellationToken);
        if (string.IsNullOrWhiteSpace(resolvedPath))
        {
            throw new InvalidOperationException($"Game server '{serverId}' is not currently running and local volume path could not be resolved.");
        }

        if (File.Exists(resolvedPath))
        {
            return await File.ReadAllTextAsync(resolvedPath, cancellationToken).ConfigureAwait(false);
        }

        throw new FileNotFoundException($"File not found at volume path: {subPath}");
    }

    public async Task SaveFileContentTextAsync(
        string serverId,
        string volumeContainerPath,
        string subPath,
        string content,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var windowsAgent = await TryResolveWindowsAgentAsync(serverId, cancellationToken).ConfigureAwait(false);
        if (windowsAgent is not null)
        {
            var winTarget = await ResolveWindowsVolumeTargetAsync(serverId, volumeContainerPath, subPath, cancellationToken).ConfigureAwait(false);
            var client = httpClientFactory.CreateClient();
            var url = BuildWindowsAgentFileUrl(windowsAgent.InternalUrl, serverId, "content", winTarget.SubPath, winTarget.RootPath);

            var response = await client.PutAsJsonAsync(url, new { Content = content }, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                logger.LogInformation("Saved text file via Windows Agent for server {ServerId} at {Path}", serverId, winTarget.SubPath);
                InvalidateListCache(serverId, volumeContainerPath);
                return;
            }

            throw new HttpRequestException($"Windows Agent returned status code {response.StatusCode} when saving {winTarget.SubPath}");
        }

        var (agent, containerId) = await ResolveAgentAndContainerAsync(serverId, cancellationToken).ConfigureAwait(false);
        if (agent != null && !string.IsNullOrWhiteSpace(containerId))
        {
            var targetPath = CombineContainerPath(volumeContainerPath, subPath);
            var client = httpClientFactory.CreateClient();
            var url = $"{agent.InternalUrl.TrimEnd('/')}/containers/{containerId}/files/content?path={Uri.EscapeDataString(targetPath)}";

            var response = await client.PutAsJsonAsync(url, new { Content = content }, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                logger.LogInformation("Saved text file via agent to container {ContainerId} at {Path}", containerId, targetPath);
                InvalidateListCache(serverId, volumeContainerPath);
                return;
            }

            throw new HttpRequestException($"Agent returned status code {response.StatusCode} when saving {targetPath}");
        }

        // Fallback for GlusterFS volume storage
        var (glusterSavePath, glusterSaveAgent, _) = await TryResolveGlusterPathAndAgentAsync(serverId, volumeContainerPath, subPath, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(glusterSavePath))
        {
            if (glusterSaveAgent != null)
            {
                var client = httpClientFactory.CreateClient();
                var url = $"{glusterSaveAgent.InternalUrl.TrimEnd('/')}/api/host/files/content?path={Uri.EscapeDataString(glusterSavePath)}";
                var response = await client.PutAsJsonAsync(url, new { Content = content }, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    logger.LogInformation("Saved text file via GlusterFS agent {AgentUrl} at {Path}", glusterSaveAgent.InternalUrl, glusterSavePath);
                    InvalidateListCache(serverId, volumeContainerPath);
                    return;
                }

                throw new HttpRequestException($"GlusterFS agent returned status code {response.StatusCode} when saving {glusterSavePath}");
            }

            var dir = Path.GetDirectoryName(glusterSavePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await File.WriteAllTextAsync(glusterSavePath, content, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Saved text file directly to local GlusterFS storage at {Path}", glusterSavePath);
            InvalidateListCache(serverId, volumeContainerPath);
            return;
        }

        // Fallback to local NFS storage path
        var (localPath, mountConfig) = await TryResolveLocalNfsPathAsync(serverId, volumeContainerPath, subPath, cancellationToken);
        if (!string.IsNullOrWhiteSpace(localPath))
        {
            var dir = Path.GetDirectoryName(localPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await PreserveOwnershipAndPermissionsAsync(
                localPath,
                async () => await File.WriteAllTextAsync(localPath, content, cancellationToken),
                mountConfig?.GetOption("DefaultOwnerUid"),
                mountConfig?.GetOption("DefaultOwnerGid"),
                mountConfig?.GetOption("DefaultPermissions")
            );

            logger.LogInformation("Saved text file directly to local NFS storage at {Path} (ownership preserved)", localPath);
            InvalidateListCache(serverId, volumeContainerPath);
            return;
        }

        throw new InvalidOperationException($"Game server '{serverId}' is not currently running and local volume path could not be resolved.");
    }

    public async Task UploadFileAsync(
        string serverId,
        string volumeContainerPath,
        string? subPath,
        Stream content,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        cancellationToken.ThrowIfCancellationRequested();

        var safeFileName = Path.GetFileName(fileName);
        var windowsAgent = await TryResolveWindowsAgentAsync(serverId, cancellationToken).ConfigureAwait(false);
        if (windowsAgent is not null)
        {
            var winTarget = await ResolveWindowsVolumeTargetAsync(serverId, volumeContainerPath, subPath, cancellationToken).ConfigureAwait(false);
            var client = httpClientFactory.CreateClient();
            var url = BuildWindowsAgentFileUrl(windowsAgent.InternalUrl, serverId, "upload", winTarget.SubPath, winTarget.RootPath);

            using var form = new MultipartFormDataContent();
            using var streamContent = new StreamContent(content);
            form.Add(streamContent, "file", safeFileName);

            var response = await client.PostAsync(url, form, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                logger.LogInformation("Uploaded file {FileName} via Windows Agent for server {ServerId} at {Dir}", safeFileName, serverId, winTarget.SubPath);
                InvalidateListCache(serverId, volumeContainerPath);
                return;
            }

            throw new HttpRequestException($"Windows Agent returned status code {response.StatusCode} when uploading {safeFileName} to {winTarget.SubPath}");
        }

        var (agent, containerId) = await ResolveAgentAndContainerAsync(serverId, cancellationToken).ConfigureAwait(false);
        if (agent != null && !string.IsNullOrWhiteSpace(containerId))
        {
            var targetDir = CombineContainerPath(volumeContainerPath, subPath);
            var client = httpClientFactory.CreateClient();
            var url = $"{agent.InternalUrl.TrimEnd('/')}/containers/{containerId}/files/upload?path={Uri.EscapeDataString(targetDir)}";

            using var form = new MultipartFormDataContent();
            using var streamContent = new StreamContent(content);
            form.Add(streamContent, "file", safeFileName);

            var response = await client.PostAsync(url, form, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                logger.LogInformation("Uploaded file {FileName} via agent to container {ContainerId} at {Dir}", safeFileName, containerId, targetDir);
                InvalidateListCache(serverId, volumeContainerPath);
                return;
            }

            throw new HttpRequestException($"Agent returned status code {response.StatusCode} when uploading {safeFileName} to {targetDir}");
        }

        // Fallback for GlusterFS volume storage
        var (glusterUploadPath, glusterUploadAgent, _) = await TryResolveGlusterPathAndAgentAsync(serverId, volumeContainerPath, subPath, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(glusterUploadPath))
        {
            if (glusterUploadAgent != null)
            {
                var client = httpClientFactory.CreateClient();
                var url = $"{glusterUploadAgent.InternalUrl.TrimEnd('/')}/api/host/files/upload?path={Uri.EscapeDataString(glusterUploadPath)}";
                using var form = new MultipartFormDataContent();
                using var streamContent = new StreamContent(content);
                form.Add(streamContent, "file", safeFileName);

                var response = await client.PostAsync(url, form, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    logger.LogInformation("Uploaded file {FileName} via GlusterFS agent to {Path}", safeFileName, glusterUploadPath);
                    InvalidateListCache(serverId, volumeContainerPath);
                    return;
                }

                throw new HttpRequestException($"GlusterFS agent returned status code {response.StatusCode} when uploading {safeFileName} to {glusterUploadPath}");
            }

            if (!Directory.Exists(glusterUploadPath))
            {
                Directory.CreateDirectory(glusterUploadPath);
            }

            var destinationFilePath = Path.Combine(glusterUploadPath, safeFileName);
            using var fileStream = new FileStream(destinationFilePath, FileMode.Create, FileAccess.Write);
            await content.CopyToAsync(fileStream, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Uploaded file {FileName} directly to local GlusterFS storage at {Dir}", safeFileName, glusterUploadPath);
            return;
        }

        // Fallback to local NFS storage path
        var (localDir, mountConfig) = await TryResolveLocalNfsPathAsync(serverId, volumeContainerPath, subPath, cancellationToken);
        if (!string.IsNullOrWhiteSpace(localDir))
        {
            if (!Directory.Exists(localDir))
            {
                Directory.CreateDirectory(localDir);
            }

            var destinationFilePath = Path.Combine(localDir, safeFileName);

            await PreserveOwnershipAndPermissionsAsync(
                destinationFilePath,
                async () =>
                {
                    using var destination = new FileStream(destinationFilePath, FileMode.Create, FileAccess.Write);
                    await content.CopyToAsync(destination, cancellationToken);
                },
                mountConfig?.GetOption("DefaultOwnerUid"),
                mountConfig?.GetOption("DefaultOwnerGid"),
                mountConfig?.GetOption("DefaultPermissions")
            );

            logger.LogInformation("Uploaded file {FileName} directly to local NFS storage at {Dir} (ownership preserved)", safeFileName, localDir);
            InvalidateListCache(serverId, volumeContainerPath);
            return;
        }

        throw new InvalidOperationException($"Game server '{serverId}' is not currently running and local volume path could not be resolved.");
    }

    public async Task CreateDirectoryAsync(
        string serverId,
        string volumeContainerPath,
        string subPath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var windowsAgent = await TryResolveWindowsAgentAsync(serverId, cancellationToken).ConfigureAwait(false);
        if (windowsAgent is not null)
        {
            var winTarget = await ResolveWindowsVolumeTargetAsync(serverId, volumeContainerPath, subPath, cancellationToken).ConfigureAwait(false);
            var client = httpClientFactory.CreateClient();
            var url = BuildWindowsAgentFileUrl(windowsAgent.InternalUrl, serverId, "directory", winTarget.SubPath, winTarget.RootPath);

            var response = await client.PostAsync(url, null, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                logger.LogInformation("Created directory {Path} via Windows Agent for server {ServerId}", winTarget.SubPath, serverId);
                InvalidateListCache(serverId, volumeContainerPath);
                return;
            }

            throw new HttpRequestException($"Windows Agent returned status code {response.StatusCode} when creating directory {winTarget.SubPath}");
        }

        var (agent, containerId) = await ResolveAgentAndContainerAsync(serverId, cancellationToken).ConfigureAwait(false);
        if (agent != null && !string.IsNullOrWhiteSpace(containerId))
        {
            var targetDir = CombineContainerPath(volumeContainerPath, subPath);
            var client = httpClientFactory.CreateClient();
            var url = $"{agent.InternalUrl.TrimEnd('/')}/containers/{containerId}/files/directory?path={Uri.EscapeDataString(targetDir)}";

            var response = await client.PostAsync(url, null, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                logger.LogInformation("Created directory {Path} via agent in container {ContainerId}", targetDir, containerId);
                InvalidateListCache(serverId, volumeContainerPath);
                return;
            }

            throw new HttpRequestException($"Agent returned status code {response.StatusCode} when creating directory {targetDir}");
        }

        // Fallback for GlusterFS volume storage
        var (glusterDir, glusterDirAgent, _) = await TryResolveGlusterPathAndAgentAsync(serverId, volumeContainerPath, subPath, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(glusterDir))
        {
            if (glusterDirAgent != null)
            {
                var client = httpClientFactory.CreateClient();
                var url = $"{glusterDirAgent.InternalUrl.TrimEnd('/')}/api/host/files/directory?path={Uri.EscapeDataString(glusterDir)}";
                var response = await client.PostAsync(url, null, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    logger.LogInformation("Created directory {Path} via GlusterFS agent", glusterDir);
                    InvalidateListCache(serverId, volumeContainerPath);
                    return;
                }

                throw new HttpRequestException($"GlusterFS agent returned status code {response.StatusCode} when creating directory {glusterDir}");
            }

            if (!Directory.Exists(glusterDir))
            {
                Directory.CreateDirectory(glusterDir);
                logger.LogInformation("Created directory directly on local GlusterFS storage at {Path}", glusterDir);
            }
            InvalidateListCache(serverId, volumeContainerPath);
            return;
        }

        // Fallback to local NFS storage path
        var (localDir, mountConfig) = await TryResolveLocalNfsPathAsync(serverId, volumeContainerPath, subPath, cancellationToken);
        if (!string.IsNullOrWhiteSpace(localDir))
        {
            await PreserveOwnershipAndPermissionsAsync(
                localDir,
                () =>
                {
                    Directory.CreateDirectory(localDir);
                    return Task.CompletedTask;
                },
                mountConfig?.GetOption("DefaultOwnerUid"),
                mountConfig?.GetOption("DefaultOwnerGid"),
                mountConfig?.GetOption("DefaultPermissions")
            );

            logger.LogInformation("Created directory directly on local NFS storage at {Path} (ownership preserved)", localDir);
            InvalidateListCache(serverId, volumeContainerPath);
            return;
        }

        throw new InvalidOperationException($"Game server '{serverId}' is not currently running and local volume path could not be resolved.");
    }

    public async Task DeleteFileOrDirectoryAsync(
        string serverId,
        string volumeContainerPath,
        string subPath,
        bool recursive = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var windowsAgent = await TryResolveWindowsAgentAsync(serverId, cancellationToken).ConfigureAwait(false);
        if (windowsAgent is not null)
        {
            var winTarget = await ResolveWindowsVolumeTargetAsync(serverId, volumeContainerPath, subPath, cancellationToken).ConfigureAwait(false);
            var client = httpClientFactory.CreateClient();
            var url = BuildWindowsAgentFileUrl(windowsAgent.InternalUrl, serverId, suffix: null, winTarget.SubPath, winTarget.RootPath, extraQuery: $"recursive={recursive.ToString().ToLowerInvariant()}");

            var response = await client.DeleteAsync(url, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                logger.LogInformation("Deleted item {Path} (recursive={Recursive}) via Windows Agent for server {ServerId}", winTarget.SubPath, recursive, serverId);
                InvalidateListCache(serverId, volumeContainerPath);
                return;
            }

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                throw new FileNotFoundException($"File or directory not found on Windows Agent at: {winTarget.SubPath}");
            }

            throw new HttpRequestException($"Windows Agent returned status code {response.StatusCode} when deleting {winTarget.SubPath}");
        }

        var (agent, containerId) = await ResolveAgentAndContainerAsync(serverId, cancellationToken).ConfigureAwait(false);
        if (agent != null && !string.IsNullOrWhiteSpace(containerId))
        {
            var targetPath = CombineContainerPath(volumeContainerPath, subPath);
            var client = httpClientFactory.CreateClient();
            var url = $"{agent.InternalUrl.TrimEnd('/')}/containers/{containerId}/files?path={Uri.EscapeDataString(targetPath)}&recursive={recursive}";

            var response = await client.DeleteAsync(url, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                logger.LogInformation("Deleted item {Path} (recursive={Recursive}) via agent in container {ContainerId}", targetPath, recursive, containerId);
                InvalidateListCache(serverId, volumeContainerPath);
                return;
            }

            throw new HttpRequestException($"Agent returned status code {response.StatusCode} when deleting {targetPath}");
        }

        // Fallback for GlusterFS volume storage
        var (glusterDelPath, glusterDelAgent, _) = await TryResolveGlusterPathAndAgentAsync(serverId, volumeContainerPath, subPath, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(glusterDelPath))
        {
            if (glusterDelAgent != null)
            {
                var client = httpClientFactory.CreateClient();
                var url = $"{glusterDelAgent.InternalUrl.TrimEnd('/')}/api/host/files?path={Uri.EscapeDataString(glusterDelPath)}&recursive={recursive.ToString().ToLowerInvariant()}";
                var response = await client.DeleteAsync(url, cancellationToken).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    logger.LogInformation("Deleted item {Path} (recursive={Recursive}) via GlusterFS agent", glusterDelPath, recursive);
                    InvalidateListCache(serverId, volumeContainerPath);
                    return;
                }

                throw new HttpRequestException($"GlusterFS agent returned status code {response.StatusCode} when deleting {glusterDelPath}");
            }

            if (File.Exists(glusterDelPath))
            {
                File.Delete(glusterDelPath);
                logger.LogInformation("Deleted file directly from local GlusterFS storage at {Path}", glusterDelPath);
                InvalidateListCache(serverId, volumeContainerPath);
                return;
            }
            if (Directory.Exists(glusterDelPath))
            {
                Directory.Delete(glusterDelPath, recursive);
                logger.LogInformation("Deleted directory directly from local GlusterFS storage at {Path}", glusterDelPath);
                InvalidateListCache(serverId, volumeContainerPath);
                return;
            }

            throw new FileNotFoundException($"File or directory not found at: {glusterDelPath}");
        }

        // Fallback to local NFS storage path
        var (localPath, _) = await TryResolveLocalNfsPathAsync(serverId, volumeContainerPath, subPath, cancellationToken);
        if (!string.IsNullOrWhiteSpace(localPath))
        {
            if (File.Exists(localPath))
            {
                File.Delete(localPath);
                logger.LogInformation("Deleted file directly from local NFS storage at {Path}", localPath);
                InvalidateListCache(serverId, volumeContainerPath);
                return;
            }
            if (Directory.Exists(localPath))
            {
                Directory.Delete(localPath, recursive);
                logger.LogInformation("Deleted directory directly from local NFS storage at {Path}", localPath);
                InvalidateListCache(serverId, volumeContainerPath);
                return;
            }

            throw new FileNotFoundException($"File or directory not found at: {localPath}");
        }

        throw new InvalidOperationException($"Game server '{serverId}' is not currently running and local volume path could not be resolved.");
    }

    private async Task<(string? HostPath, NodeAgentEndpoint? Agent, bool IsFileBind)> TryResolveGlusterPathAndAgentAsync(
        string serverId,
        string volumeContainerPath,
        string? subPath,
        CancellationToken ct)
    {
        try
        {
            var server = await gameServerRepository.GetByServerIdAsync(serverId);
            if (server == null) return (null, null, false);

            var volume = server.Volumes.FirstOrDefault(v =>
                string.Equals(v.ContainerPath.TrimEnd('/'), volumeContainerPath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
            if (volume == null || !string.Equals(volume.MountType, "glusterfs", StringComparison.OrdinalIgnoreCase))
            {
                return (null, null, false);
            }

            var hostPath = volume.VolumeName;
            var nodeLabel = "glusterfs";
            var group = "Group1";
            var isFile = string.Equals(volume.TargetType, "File", StringComparison.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(volume.DriverOptionsJson))
            {
                try
                {
                    var options = JsonSerializer.Deserialize<Dictionary<string, string>>(volume.DriverOptionsJson);
                    if (options != null)
                    {
                        if (options.TryGetValue("hostPath", out var hp) && !string.IsNullOrWhiteSpace(hp))
                        {
                            hostPath = hp;
                        }
                        if (options.TryGetValue("nodeLabel", out var nl) && !string.IsNullOrWhiteSpace(nl))
                        {
                            nodeLabel = nl;
                        }
                        if (options.TryGetValue("group", out var grp) && !string.IsNullOrWhiteSpace(grp))
                        {
                            group = grp;
                        }
                        if (options.TryGetValue("targetType", out var tt) && string.Equals(tt, "File", StringComparison.OrdinalIgnoreCase))
                        {
                            isFile = true;
                        }
                    }
                }
                catch { }
            }

            if (string.IsNullOrWhiteSpace(hostPath))
            {
                return (null, null, isFile);
            }

            var targetPath = hostPath;
            if (!isFile && !string.IsNullOrWhiteSpace(subPath))
            {
                var cleanSub = subPath.Replace('\\', '/').Trim('/');
                targetPath = $"{hostPath}/{cleanSub}";
            }

            var agent = await nodeAgentDiscovery.GetAgentForNodeLabelAsync(nodeLabel, group).ConfigureAwait(false);
            return (targetPath, agent, isFile);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not resolve GlusterFS path and agent for server {ServerId}, volume {VolumePath}", serverId, volumeContainerPath);
            return (null, null, false);
        }
    }

    private async Task<(string? LocalPath, MountTypeConfig? Config)> TryResolveLocalNfsPathAsync(
        string serverId,
        string volumeContainerPath,
        string? subPath,
        CancellationToken ct)
    {
        try
        {
            var server = await gameServerRepository.GetByServerIdAsync(serverId);
            if (server == null) return (null, null);

            var volume = server.Volumes.FirstOrDefault(v =>
                string.Equals(v.ContainerPath.TrimEnd('/'), volumeContainerPath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
            if (volume == null) return (null, null);

            var mountConfig = await mountTypeConfigRepository.GetByKeyAsync(volume.MountType, ct);
            if (mountConfig == null) return (null, null);

            var localRoot = mountConfig.GetOption("LocalPath")?.Replace('\\', '/').TrimEnd('/');
            if (string.IsNullOrWhiteSpace(localRoot)) return (null, mountConfig);

            var sourceToken = (volume.ContainerPath ?? string.Empty).Replace('\\', '/').TrimStart('/').Replace('/', '-');
            var devicePathFormat = mountConfig.GetOption("DevicePathFormat") ?? sourceToken;
            var gameTypeKey = "gametype";
            if (gameTypeRepository != null)
            {
                var allTypes = await gameTypeRepository.GetAllAsync();
                var match = allTypes.FirstOrDefault(gt => gt.Revisions.Any(r => r.Id == server.GameTypeRevisionId));
                if (match != null)
                {
                    gameTypeKey = match.Key;
                }
            }

            var devicePath = devicePathFormat
                .Replace("{gameTypeKey}", gameTypeKey, StringComparison.OrdinalIgnoreCase)
                .Replace("{serverId}", server.ServerId, StringComparison.OrdinalIgnoreCase)
                .Replace("{Source}", sourceToken, StringComparison.OrdinalIgnoreCase)
                .Trim('/');

            var fullPath = $"{localRoot}/{devicePath}";

            if (!string.IsNullOrWhiteSpace(subPath))
            {
                var cleanSub = subPath.Replace('\\', '/').Trim('/');
                fullPath = $"{fullPath}/{cleanSub}";
            }

            return (fullPath, mountConfig);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not resolve local NFS path for server {ServerId}, volume {VolumePath}", serverId, volumeContainerPath);
            return (null, null);
        }
    }

    private static async Task PreserveOwnershipAndPermissionsAsync(
        string path,
        Func<Task> writeAction,
        string? defaultOwnerUid = null,
        string? defaultOwnerGid = null,
        string? defaultPermissions = null)
    {
        int? uid = null;
        int? gid = null;
        int? mode = null;

        if (OperatingSystem.IsLinux())
        {
            try
            {
                if (File.Exists(path) || Directory.Exists(path))
                {
                    (uid, gid, mode) = await GetLinuxOwnerAndModeAsync(path);
                }
                else
                {
                    var parent = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                    {
                        (uid, gid, mode) = await GetLinuxOwnerAndModeAsync(parent);
                    }
                }
            }
            catch { }
        }

        await writeAction();

        if (OperatingSystem.IsLinux())
        {
            try
            {
                var finalUid = uid ?? (int.TryParse(defaultOwnerUid, out var u) ? u : null);
                var finalGid = gid ?? (int.TryParse(defaultOwnerGid, out var g) ? g : null);
                var finalMode = mode ?? (TryParseOctal(defaultPermissions, out var m) ? m : null);

                if (finalUid.HasValue || finalGid.HasValue)
                {
                    await ChownAsync(path, finalUid, finalGid);
                }
                if (finalMode.HasValue)
                {
                    await ChmodAsync(path, finalMode.Value);
                }
            }
            catch { }
        }
    }

    private static async Task<(int? Uid, int? Gid, int? Mode)> GetLinuxOwnerAndModeAsync(string path)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "stat",
                Arguments = $"-c \"%u %g %a\" \"{path}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(startInfo);
            if (proc == null) return (null, null, null);

            var output = (await proc.StandardOutput.ReadToEndAsync()).Trim();
            await proc.WaitForExitAsync();

            if (proc.ExitCode == 0)
            {
                var parts = output.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 3)
                {
                    int.TryParse(parts[0], out var u);
                    int.TryParse(parts[1], out var g);
                    TryParseOctal(parts[2], out var m);
                    return (u, g, m);
                }
            }
        }
        catch { }

        return (null, null, null);
    }

    private static async Task ChownAsync(string path, int? uid, int? gid)
    {
        try
        {
            var owner = uid.HasValue ? uid.Value.ToString(CultureInfo.InvariantCulture) : string.Empty;
            if (gid.HasValue)
            {
                owner += $":{gid.Value.ToString(CultureInfo.InvariantCulture)}";
            }

            if (string.IsNullOrEmpty(owner)) return;

            var startInfo = new ProcessStartInfo
            {
                FileName = "chown",
                Arguments = $"\"{owner}\" \"{path}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(startInfo);
            if (proc != null)
            {
                await proc.WaitForExitAsync();
            }
        }
        catch { }
    }

    private static async Task ChmodAsync(string path, int mode)
    {
        try
        {
            var octal = Convert.ToString(mode, 8);
            var startInfo = new ProcessStartInfo
            {
                FileName = "chmod",
                Arguments = $"{octal} \"{path}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(startInfo);
            if (proc != null)
            {
                await proc.WaitForExitAsync();
            }
        }
        catch { }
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

    private async Task<(NodeAgentEndpoint? Agent, string? ContainerId)> ResolveAgentAndContainerAsync(
        string serverId,
        CancellationToken cancellationToken)
    {
        if (serverResourceMonitor != null)
        {
            try
            {
                var snapshot = await serverResourceMonitor.GetSnapshotAsync(serverId, cancellationToken).ConfigureAwait(false);
                var containerId = snapshot?.ContainerIds.FirstOrDefault() ?? snapshot?.RealTimeStats?.ContainerId;
                if (!string.IsNullOrWhiteSpace(containerId))
                {
                    var agent = await nodeAgentDiscovery.GetAgentForContainerAsync(containerId).ConfigureAwait(false)
                        ?? await nodeAgentDiscovery.GetAgentForServerAsync(serverId).ConfigureAwait(false);
                    if (agent != null)
                    {
                        return (agent, containerId);
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not resolve container from resource monitor for server {ServerId}", serverId);
            }
        }

        var fallbackAgent = await nodeAgentDiscovery.GetAgentForServerAsync(serverId).ConfigureAwait(false);
        return (fallbackAgent, null);
    }

    public static string CombineContainerPath(string volumeContainerPath, string? subPath)
    {
        var normalizedVolume = (volumeContainerPath ?? "/").Replace('\\', '/').TrimEnd('/');
        if (!normalizedVolume.StartsWith('/'))
        {
            normalizedVolume = "/" + normalizedVolume;
        }

        if (string.IsNullOrWhiteSpace(subPath))
        {
            return normalizedVolume;
        }

        var normalizedSub = subPath.Replace('\\', '/').Trim('/');
        var volumeWithoutSlash = normalizedVolume.TrimStart('/');

        if (normalizedSub.Equals(volumeWithoutSlash, StringComparison.OrdinalIgnoreCase))
        {
            return normalizedVolume;
        }
        if (normalizedSub.StartsWith(volumeWithoutSlash + "/", StringComparison.OrdinalIgnoreCase))
        {
            return "/" + normalizedSub;
        }

        return $"{normalizedVolume}/{normalizedSub}";
    }

    public static string CombineWindowsSubPath(string volumeContainerPath, string? subPath)
    {
        return CombineContainerPath(volumeContainerPath, subPath).TrimStart('/');
    }

    private sealed record WindowsVolumeTarget(string? RootPath, string SubPath, bool IsMappedVolume);

    private static string BuildWindowsAgentFileUrl(
        string agentBaseUrl,
        string serverId,
        string? suffix,
        string subPath,
        string? rootPath,
        string? extraQuery = null)
    {
        var pathPart = string.IsNullOrWhiteSpace(suffix)
            ? $"{agentBaseUrl.TrimEnd('/')}/api/files/servers/{Uri.EscapeDataString(serverId)}"
            : $"{agentBaseUrl.TrimEnd('/')}/api/files/servers/{Uri.EscapeDataString(serverId)}/{suffix}";

        var query = $"subPath={Uri.EscapeDataString(subPath ?? string.Empty)}";
        if (!string.IsNullOrWhiteSpace(rootPath))
        {
            query += $"&rootPath={Uri.EscapeDataString(rootPath)}";
        }

        if (!string.IsNullOrWhiteSpace(extraQuery))
        {
            query += $"&{extraQuery}";
        }

        return $"{pathPart}?{query}";
    }

    private static readonly TimeSpan WindowsResolutionCacheTtl = TimeSpan.FromSeconds(15);

    private async Task<WindowsVolumeTarget> ResolveWindowsVolumeTargetAsync(
        string serverId,
        string volumeContainerPath,
        string? subPath,
        CancellationToken cancellationToken)
    {
        var normalizedTarget = CombineContainerPath(volumeContainerPath, null);
        var cleanSub = string.IsNullOrWhiteSpace(subPath)
            ? string.Empty
            : subPath.Replace('\\', '/').Trim().TrimStart('/');

        var volCacheKey = $"v2:files:winvol:{serverId}:{normalizedTarget}";
        if (memoryCache is not null &&
            memoryCache.TryGetValue<(string? RootPath, bool IsMappedVolume)>(volCacheKey, out var cachedVol))
        {
            return cachedVol.IsMappedVolume
                ? new WindowsVolumeTarget(cachedVol.RootPath, cleanSub, IsMappedVolume: true)
                : new WindowsVolumeTarget(null, CombineWindowsSubPath(volumeContainerPath, subPath), IsMappedVolume: false);
        }

        var server = await gameServerRepository.GetByServerIdAsync(serverId).ConfigureAwait(false);
        if (server is not null)
        {
            var matchingPersisted = server.Volumes?.FirstOrDefault(v =>
                string.Equals(v.MountType, WindowsServerVolumeResolver.WindowsPathMountType, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(CombineContainerPath(v.ContainerPath, null), normalizedTarget, StringComparison.OrdinalIgnoreCase));

            if (matchingPersisted is not null)
            {
                var hostPath = WindowsServerVolumeResolver.ExtractHostPath(matchingPersisted);
                memoryCache?.Set(volCacheKey, (hostPath, true), WindowsResolutionCacheTtl);
                return new WindowsVolumeTarget(hostPath, cleanSub, IsMappedVolume: true);
            }

            if (gameTypeRepository is not null)
            {
                var gameTypes = await gameTypeRepository.GetAllAsync(includeInactive: true).ConfigureAwait(false);
                var match = gameTypes?
                    .SelectMany(gt => gt.Revisions.Select(r => (GameType: gt, Revision: r)))
                    .FirstOrDefault(x => x.Revision.Id == server.GameTypeRevisionId);

                if (match.HasValue && match.Value.GameType is not null && match.Value.Revision is not null &&
                    string.Equals(match.Value.GameType.Type, "windows", StringComparison.OrdinalIgnoreCase))
                {
                    var effectiveSettings = WindowsServerVolumeResolver.BuildEffectiveSettings(server, match.Value.Revision);
                    var derived = WindowsServerVolumeResolver.ResolveVolumes(server.ServerId, match.Value.GameType, match.Value.Revision, effectiveSettings);
                    var matchingDerived = derived.FirstOrDefault(v =>
                        string.Equals(CombineContainerPath(v.ContainerPath, null), normalizedTarget, StringComparison.OrdinalIgnoreCase));

                    if (matchingDerived is not null)
                    {
                        var hostPath = WindowsServerVolumeResolver.ExtractHostPath(matchingDerived);
                        memoryCache?.Set(volCacheKey, (hostPath, true), WindowsResolutionCacheTtl);
                        return new WindowsVolumeTarget(hostPath, cleanSub, IsMappedVolume: true);
                    }
                }
            }
        }

        memoryCache?.Set(volCacheKey, ((string?)null, false), WindowsResolutionCacheTtl);
        return new WindowsVolumeTarget(null, CombineWindowsSubPath(volumeContainerPath, subPath), IsMappedVolume: false);
    }

    private async Task<NodeAgentEndpoint?> TryResolveWindowsAgentAsync(string serverId, CancellationToken cancellationToken)
    {
        var agentCacheKey = $"v2:files:winagent:{serverId}";
        if (memoryCache is not null &&
            memoryCache.TryGetValue<NodeAgentEndpoint>(agentCacheKey, out var cachedAgent) &&
            cachedAgent is not null)
        {
            return cachedAgent;
        }

        var directAgent = await nodeAgentDiscovery.GetAgentForServerAsync(serverId).ConfigureAwait(false);
        if (directAgent is not null && string.Equals(directAgent.HostType, "windows", StringComparison.OrdinalIgnoreCase))
        {
            memoryCache?.Set(agentCacheKey, directAgent, WindowsResolutionCacheTtl);
            return directAgent;
        }

        // Also support browsing/editing files while a Windows server is stopped.
        if (gameTypeRepository is not null)
        {
            var server = await gameServerRepository.GetByServerIdAsync(serverId).ConfigureAwait(false);
            if (server is not null)
            {
                var gameTypes = await gameTypeRepository.GetAllAsync(includeInactive: true).ConfigureAwait(false);
                var match = gameTypes?.FirstOrDefault(gt => gt.Revisions.Any(r => r.Id == server.GameTypeRevisionId));
                if (match is not null && string.Equals(match.Type, "windows", StringComparison.OrdinalIgnoreCase))
                {
                    var allAgents = await nodeAgentDiscovery.DiscoverAgentsAsync().ConfigureAwait(false);
                    var winAgent = allAgents.FirstOrDefault(a => string.Equals(a.HostType, "windows", StringComparison.OrdinalIgnoreCase) && a.IsHealthy)
                        ?? allAgents.FirstOrDefault(a => string.Equals(a.HostType, "windows", StringComparison.OrdinalIgnoreCase));
                    if (winAgent is not null)
                    {
                        memoryCache?.Set(agentCacheKey, winAgent, WindowsResolutionCacheTtl);
                    }
                    return winAgent;
                }
            }
        }

        return null;
    }

    private sealed class WindowsAgentFileNodeDto
    {
        public string? Name { get; set; }
        public string? RelativePath { get; set; }
        public bool IsDirectory { get; set; }
        public long SizeBytes { get; set; }
        public DateTime LastModified { get; set; }
    }
}
