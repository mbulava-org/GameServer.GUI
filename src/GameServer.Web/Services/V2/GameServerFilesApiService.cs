using System.Net.Http.Headers;
using GameServer.API.Client;
using GameServer.Web.Configurations;
using GameServer.Web.Models.V2;
using Microsoft.Extensions.Options;

namespace GameServer.Web.Services.V2;

public sealed class GameServerFilesApiService(
    IHttpClientFactory httpClientFactory,
    IOptions<GameServerDockerApi> apiOptions,
    Services.Auth.JwtAuthenticationStateProvider? authStateProvider = null,
    IGameServersFilesApi? filesApi = null) : IGameServerFilesApiService
{
    public async Task<FileListCacheMetrics> GetCacheMetricsAsync(CancellationToken cancellationToken = default)
    {
        var api = await ResolveClientAsync().ConfigureAwait(false);
        var dto = await api.GetFileListCacheMetricsAsync(cancellationToken).ConfigureAwait(false);
        return dto is null
            ? new FileListCacheMetrics()
            : new FileListCacheMetrics
            {
                Hits = dto.Hits,
                Misses = dto.Misses,
                Writes = dto.Writes,
                InvalidatedEntries = dto.InvalidatedEntries,
                ActiveEntries = dto.ActiveEntries,
                HitRatePercent = dto.HitRatePercent
            };
    }

    private async Task<IGameServersFilesApi> ResolveClientAsync()
    {
        if (filesApi is not null)
        {
            return filesApi;
        }

        var client = httpClientFactory.CreateClient("GameServerApi");
        var baseUri = apiOptions.Value.BaseUri?.TrimEnd('/') ?? "http://localhost:5164";
        client.BaseAddress = new Uri(baseUri + "/");

        if (authStateProvider is not null)
        {
            var token = await authStateProvider.GetTokenAsync().ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(token))
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
        }

        return new GameServersFilesApi(client);
    }

    public async Task<PagedFileList> ListFilesAsync(
        string serverId,
        string volumePath,
        string? subPath = null,
        int page = 1,
        int pageSize = 250,
        string? search = null,
        CancellationToken cancellationToken = default)
    {
        var api = await ResolveClientAsync().ConfigureAwait(false);
        var dto = await api.ListAsync(
            serverId,
            volumePath,
            subPath ?? string.Empty,
            page,
            pageSize,
            search ?? string.Empty,
            cancellationToken).ConfigureAwait(false);

        return new PagedFileList
        {
            Items = dto?.Items?.Select(i => new FileItem
            {
                Name = i.Name ?? string.Empty,
                Path = i.Path ?? string.Empty,
                IsDirectory = i.IsDirectory,
                Size = i.Size,
                LastModified = i.LastModified.UtcDateTime,
                Extension = i.Extension,
                Permissions = i.Permissions
            }).ToList() ?? [],
            TotalCount = dto?.TotalCount ?? 0,
            Page = dto?.Page ?? page,
            PageSize = dto?.PageSize ?? pageSize
        };
    }

    public async Task<string> GetContentAsync(
        string serverId,
        string volumePath,
        string subPath,
        CancellationToken cancellationToken = default)
    {
        var api = await ResolveClientAsync().ConfigureAwait(false);
        return await api.GetContentAsync(serverId, volumePath, subPath, cancellationToken).ConfigureAwait(false)
            ?? string.Empty;
    }

    public async Task SaveContentAsync(
        string serverId,
        string volumePath,
        string subPath,
        string content,
        CancellationToken cancellationToken = default)
    {
        var api = await ResolveClientAsync().ConfigureAwait(false);
        await api.SaveContentAsync(
            serverId,
            volumePath,
            subPath,
            new SaveFileContentRequestDto { Content = content },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<byte[]> DownloadAsync(
        string serverId,
        string volumePath,
        string subPath,
        CancellationToken cancellationToken = default)
    {
        var api = await ResolveClientAsync().ConfigureAwait(false);
        return await api.DownloadBytesAsync(serverId, volumePath, subPath, cancellationToken).ConfigureAwait(false);
    }

    public async Task UploadAsync(
        string serverId,
        string volumePath,
        string? subPath,
        string fileName,
        Stream contentStream,
        CancellationToken cancellationToken = default)
    {
        var api = await ResolveClientAsync().ConfigureAwait(false);
        await api.UploadAsync(
            serverId,
            volumePath,
            subPath ?? string.Empty,
            new FileParameter(contentStream, fileName, "application/octet-stream"),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task CreateDirectoryAsync(
        string serverId,
        string volumePath,
        string subPath,
        CancellationToken cancellationToken = default)
    {
        var api = await ResolveClientAsync().ConfigureAwait(false);
        await api.CreateDirectoryAsync(serverId, volumePath, subPath, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(
        string serverId,
        string volumePath,
        string subPath,
        bool recursive = false,
        CancellationToken cancellationToken = default)
    {
        var api = await ResolveClientAsync().ConfigureAwait(false);
        await api.DeleteAsync(serverId, volumePath, subPath, recursive, cancellationToken).ConfigureAwait(false);
    }
}
