using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using GameServer.Web.Configurations;
using GameServer.Web.Models.V2;
using Microsoft.Extensions.Options;

namespace GameServer.Web.Services.V2;

public sealed class GameServerFilesApiService(
    IHttpClientFactory httpClientFactory,
    IOptions<GameServerDockerApi> apiOptions,
    Services.Auth.JwtAuthenticationStateProvider? authStateProvider = null) : IGameServerFilesApiService
{
    public async Task<FileListCacheMetrics> GetCacheMetricsAsync(CancellationToken cancellationToken = default)
    {
        using var client = await CreateClientAsync().ConfigureAwait(false);
        using var response = await client.GetAsync("api/v2/admin/diagnostics/files-cache", cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<FileListCacheMetrics>(cancellationToken).ConfigureAwait(false)
            ?? new FileListCacheMetrics();
    }

    private async Task<HttpClient> CreateClientAsync()
    {
        var client = httpClientFactory.CreateClient("GameServerApi");
        var baseUri = apiOptions.Value.BaseUri?.TrimEnd('/') ?? "http://localhost:5164";
        client.BaseAddress = new Uri(baseUri + "/");

        if (authStateProvider is not null)
        {
            var token = await authStateProvider.GetTokenAsync();
            if (!string.IsNullOrWhiteSpace(token))
            {
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
        }

        return client;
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
        using var client = await CreateClientAsync().ConfigureAwait(false);
        var url = $"api/v2/gameservers/{Uri.EscapeDataString(serverId)}/files?volumePath={Uri.EscapeDataString(volumePath)}&page={page}&pageSize={pageSize}";
        if (!string.IsNullOrWhiteSpace(subPath))
        {
            url += $"&subPath={Uri.EscapeDataString(subPath)}";
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            url += $"&search={Uri.EscapeDataString(search)}";
        }

        using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var payload = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var paged = JsonSerializer.Deserialize<PagedFileList>(payload, options);
        if (paged?.Items is not null)
        {
            return paged;
        }

        var legacyItems = JsonSerializer.Deserialize<List<FileItem>>(payload, options) ?? [];
        return new PagedFileList
        {
            Items = legacyItems,
            TotalCount = legacyItems.Count,
            Page = page,
            PageSize = pageSize
        };
    }

    public async Task<string> GetContentAsync(
        string serverId,
        string volumePath,
        string subPath,
        CancellationToken cancellationToken = default)
    {
        using var client = await CreateClientAsync().ConfigureAwait(false);
        var url = $"api/v2/gameservers/{Uri.EscapeDataString(serverId)}/files/content?volumePath={Uri.EscapeDataString(volumePath)}&subPath={Uri.EscapeDataString(subPath)}";

        using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveContentAsync(
        string serverId,
        string volumePath,
        string subPath,
        string content,
        CancellationToken cancellationToken = default)
    {
        using var client = await CreateClientAsync().ConfigureAwait(false);
        var url = $"api/v2/gameservers/{Uri.EscapeDataString(serverId)}/files/content?volumePath={Uri.EscapeDataString(volumePath)}&subPath={Uri.EscapeDataString(subPath)}";

        using var response = await client.PutAsJsonAsync(url, new { Content = content }, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task<byte[]> DownloadAsync(
        string serverId,
        string volumePath,
        string subPath,
        CancellationToken cancellationToken = default)
    {
        using var client = await CreateClientAsync().ConfigureAwait(false);
        var url = $"api/v2/gameservers/{Uri.EscapeDataString(serverId)}/files/download?volumePath={Uri.EscapeDataString(volumePath)}&subPath={Uri.EscapeDataString(subPath)}";

        using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UploadAsync(
        string serverId,
        string volumePath,
        string? subPath,
        string fileName,
        Stream contentStream,
        CancellationToken cancellationToken = default)
    {
        using var client = await CreateClientAsync().ConfigureAwait(false);
        var url = $"api/v2/gameservers/{Uri.EscapeDataString(serverId)}/files/upload?volumePath={Uri.EscapeDataString(volumePath)}";
        if (!string.IsNullOrWhiteSpace(subPath))
        {
            url += $"&subPath={Uri.EscapeDataString(subPath)}";
        }

        using var content = new MultipartFormDataContent();
        using var streamContent = new StreamContent(contentStream);
        streamContent.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Add(streamContent, "file", fileName);

        using var response = await client.PostAsync(url, content, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task CreateDirectoryAsync(
        string serverId,
        string volumePath,
        string subPath,
        CancellationToken cancellationToken = default)
    {
        using var client = await CreateClientAsync().ConfigureAwait(false);
        var url = $"api/v2/gameservers/{Uri.EscapeDataString(serverId)}/files/directory?volumePath={Uri.EscapeDataString(volumePath)}&subPath={Uri.EscapeDataString(subPath)}";

        using var response = await client.PostAsync(url, content: null, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    public async Task DeleteAsync(
        string serverId,
        string volumePath,
        string subPath,
        bool recursive = false,
        CancellationToken cancellationToken = default)
    {
        using var client = await CreateClientAsync().ConfigureAwait(false);
        var url = $"api/v2/gameservers/{Uri.EscapeDataString(serverId)}/files?volumePath={Uri.EscapeDataString(volumePath)}&subPath={Uri.EscapeDataString(subPath)}&recursive={recursive}";

        using var response = await client.DeleteAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }
}
