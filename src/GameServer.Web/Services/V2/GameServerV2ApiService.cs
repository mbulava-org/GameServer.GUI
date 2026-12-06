using GameServer.API.Client;
using GameServer.Web.Models.V2;

namespace GameServer.Web.Services.V2;

public sealed class GameServerV2ApiService(
    IHttpClientFactory httpClientFactory,
    Configurations.GameServerDockerApi apiOptions,
    Services.Auth.JwtAuthenticationStateProvider? authStateProvider = null,
    IGameServersApi? gameServersApi = null) : IGameServerV2ApiService
{
    public async Task<IReadOnlyList<GameServerListItem>> GetListAsync(bool includeDeleted = false, CancellationToken cancellationToken = default)
    {
        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var items = await api.GetAllAsync(includeDeleted, cancellationToken).ConfigureAwait(false);
            return items is null ? [] : ApiClientBridge.Convert<ICollection<GameServerListItemDto>, List<GameServerListItem>>(items);
        }
        catch (GameServersApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameServerDetail?> GetByServerIdAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var dto = await api.GetByServerIdAsync(serverId, cancellationToken).ConfigureAwait(false);
            return dto is null ? null : ApiClientBridge.Convert<GameServerDetailDto, GameServerDetail>(dto);
        }
        catch (GameServersApiException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
        catch (GameServersApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameServerValidationResult> ValidateAsync(SaveGameServerRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var dto = ApiClientBridge.Convert<SaveGameServerRequest, SaveGameServerRequestDto>(request);
            var result = await api.ValidateAsync(dto, cancellationToken).ConfigureAwait(false);
            return ApiClientBridge.Convert<GameServerValidationResultDto, GameServerValidationResult>(result);
        }
        catch (GameServersApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameServerDeploymentPreview> PreviewAsync(SaveGameServerRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var dto = ApiClientBridge.Convert<SaveGameServerRequest, SaveGameServerRequestDto>(request);
            var result = await api.PreviewAsync(dto, cancellationToken).ConfigureAwait(false);
            return ApiClientBridge.Convert<GameServerDeploymentPreviewDto, GameServerDeploymentPreview>(result);
        }
        catch (GameServersApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameServerPortAvailabilityResult> CheckPortAvailabilityAsync(GameServerPortAvailabilityRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var dto = ApiClientBridge.Convert<GameServerPortAvailabilityRequest, GameServerPortAvailabilityRequestDto>(request);
            var result = await api.CheckPortAvailabilityAsync(dto, cancellationToken).ConfigureAwait(false);
            return ApiClientBridge.Convert<GameServerPortAvailabilityResultDto, GameServerPortAvailabilityResult>(result);
        }
        catch (GameServersApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameServerDetail> CreateAsync(SaveGameServerRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var dto = ApiClientBridge.Convert<SaveGameServerRequest, SaveGameServerRequestDto>(request);
            var created = await api.CreateAsync(dto, cancellationToken).ConfigureAwait(false);
            return ApiClientBridge.Convert<GameServerDetailDto, GameServerDetail>(created);
        }
        catch (GameServersApiException ex) when (ex.StatusCode == 200 && !string.IsNullOrWhiteSpace(ex.Response))
        {
            var created = Newtonsoft.Json.JsonConvert.DeserializeObject<GameServerDetailDto>(ex.Response)!;
            return ApiClientBridge.Convert<GameServerDetailDto, GameServerDetail>(created);
        }
        catch (GameServersApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameServerDetail> UpdateAsync(string serverId, SaveGameServerRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var dto = ApiClientBridge.Convert<SaveGameServerRequest, SaveGameServerRequestDto>(request);
            var updated = await api.UpdateAsync(serverId, dto, cancellationToken).ConfigureAwait(false);
            return ApiClientBridge.Convert<GameServerDetailDto, GameServerDetail>(updated);
        }
        catch (GameServersApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameServerDetail> StartAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var result = await api.StartAsync(serverId, cancellationToken).ConfigureAwait(false);
            return ApiClientBridge.Convert<GameServerDetailDto, GameServerDetail>(result);
        }
        catch (GameServersApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameServerDetail> StopAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var result = await api.StopAsync(serverId, cancellationToken).ConfigureAwait(false);
            return ApiClientBridge.Convert<GameServerDetailDto, GameServerDetail>(result);
        }
        catch (GameServersApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameServerDetail> RestartAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var result = await api.RestartAsync(serverId, cancellationToken).ConfigureAwait(false);
            return ApiClientBridge.Convert<GameServerDetailDto, GameServerDetail>(result);
        }
        catch (GameServersApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameServerDetail> RedeployAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var result = await api.RedeployAsync(serverId, cancellationToken).ConfigureAwait(false);
            return ApiClientBridge.Convert<GameServerDetailDto, GameServerDetail>(result);
        }
        catch (GameServersApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task DeleteAsync(string serverId, bool softDelete = true, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            await api.DeleteAsync(serverId, softDelete, cancellationToken).ConfigureAwait(false);
        }
        catch (GameServersApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameServerCalculatedResourceHistory> GetResourceHistoryAsync(
        string serverId,
        DateTime? from = null,
        DateTime? to = null,
        int maxDataPoints = 5000,
        string calculation = "avg",
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            DateTimeOffset? fromOffset = from.HasValue ? new DateTimeOffset(DateTime.SpecifyKind(from.Value, DateTimeKind.Utc)) : null;
            DateTimeOffset? toOffset = to.HasValue ? new DateTimeOffset(DateTime.SpecifyKind(to.Value, DateTimeKind.Utc)) : null;

            var result = await api.GetResourceHistoryAsync(serverId, fromOffset, toOffset, maxDataPoints, calculation, cancellationToken).ConfigureAwait(false);
            return result is null
                ? new GameServerCalculatedResourceHistory { ServerId = serverId }
                : ApiClientBridge.Convert<GameServerCalculatedResourceHistoryDto, GameServerCalculatedResourceHistory>(result);
        }
        catch (GameServersApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<IReadOnlyList<ServerGroupAccessRow>> GetServerGroupAccessAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var rows = await api.GetGroupAccessAsync(serverId, cancellationToken).ConfigureAwait(false);
            return rows is null ? [] : ApiClientBridge.Convert<ICollection<ServerGroupAccessRowDto>, List<ServerGroupAccessRow>>(rows);
        }
        catch (GameServersApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<IReadOnlyList<ServerGroupAccessRow>> SetServerGroupAccessAsync(string serverId, SetServerGroupAccessRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var dto = ApiClientBridge.Convert<SetServerGroupAccessRequest, SetServerGroupAccessRequestDto>(request);
            var rows = await api.SetGroupAccessAsync(serverId, dto, cancellationToken).ConfigureAwait(false);
            return rows is null ? [] : ApiClientBridge.Convert<ICollection<ServerGroupAccessRowDto>, List<ServerGroupAccessRow>>(rows);
        }
        catch (GameServersApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<IReadOnlyList<GameServerInstanceInfo>> GetInstancesAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var instances = await api.GetInstancesAsync(serverId, cancellationToken).ConfigureAwait(false);
            return instances is null ? [] : ApiClientBridge.Convert<ICollection<GameServerInstanceInfoDto>, List<GameServerInstanceInfo>>(instances);
        }
        catch (GameServersApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<string> GetLogsAsync(string serverId, string? instanceId = null, int tail = 200, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            return await api.GetRawLogsAsync(serverId, instanceId, tail, cancellationToken).ConfigureAwait(false)
                ?? string.Empty;
        }
        catch (GameServersApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<ContainerImageUpdateStatus> CheckImageUpdateAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var status = await api.CheckImageUpdateAsync(serverId, cancellationToken).ConfigureAwait(false);
            return status is null
                ? new ContainerImageUpdateStatus { ServerId = serverId }
                : ApiClientBridge.Convert<ContainerImageUpdateStatusDto, ContainerImageUpdateStatus>(status);
        }
        catch (GameServersApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameServerDetail> UpdateContainerImageAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var detail = await api.UpdateContainerImageAsync(serverId, cancellationToken).ConfigureAwait(false);
            return ApiClientBridge.Convert<GameServerDetailDto, GameServerDetail>(detail);
        }
        catch (GameServersApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    private async Task<IGameServersApi> ResolveClientAsync()
    {
        if (gameServersApi is not null)
        {
            return gameServersApi;
        }

        var client = await ApiClientBridge
            .CreateAuthorizedHttpClientAsync(httpClientFactory, apiOptions.BaseUri, authStateProvider)
            .ConfigureAwait(false);

        return new GameServersApi(client);
    }
}
