using GameServer.API.Client;
using GameServer.Web.Models.V2;

namespace GameServer.Web.Services.V2;

public sealed class GameTypeV2ApiService(
    IHttpClientFactory httpClientFactory,
    Configurations.GameServerDockerApi apiOptions,
    Services.Auth.JwtAuthenticationStateProvider? authStateProvider = null,
    IGameTypesApi? gameTypesApi = null) : IGameTypeV2ApiService
{
    public async Task<IReadOnlyList<GameTypeListItem>> GetListAsync(bool includeInactive, CancellationToken cancellationToken = default)
    {
        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var items = await api.GetAllAsync(includeInactive, cancellationToken).ConfigureAwait(false);
            return items is null ? [] : ApiClientBridge.Convert<ICollection<GameTypeListItemDto>, List<GameTypeListItem>>(items);
        }
        catch (GameTypesApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameTypeDetail?> GetByKeyAsync(string key, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("A game type key is required.", nameof(key));
        }

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var dto = await api.GetByKeyAsync(key, cancellationToken).ConfigureAwait(false);
            return dto is null ? null : ApiClientBridge.Convert<GameTypeDetailDto, GameTypeDetail>(dto);
        }
        catch (GameTypesApiException ex) when (ex.StatusCode == 404)
        {
            return null;
        }
        catch (GameTypesApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameTypeDetail> CreateAsync(SaveGameTypeRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var dto = ApiClientBridge.Convert<SaveGameTypeRequest, SaveGameTypeRequestDto>(request);
            var created = await api.CreateAsync(dto, cancellationToken).ConfigureAwait(false);
            return ApiClientBridge.Convert<GameTypeDetailDto, GameTypeDetail>(created);
        }
        catch (GameTypesApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameTypeDetail> UpdateAsync(string key, SaveGameTypeRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var dto = ApiClientBridge.Convert<SaveGameTypeRequest, SaveGameTypeRequestDto>(request);
            var updated = await api.UpdateAsync(key, dto, cancellationToken).ConfigureAwait(false);
            return ApiClientBridge.Convert<GameTypeDetailDto, GameTypeDetail>(updated);
        }
        catch (GameTypesApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            await api.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
        }
        catch (GameTypesApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<PortableGameTypePackage> ExportAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var dto = await api.ExportAsync(key, cancellationToken).ConfigureAwait(false);
            return ApiClientBridge.Convert<PortableGameTypePackageDto, PortableGameTypePackage>(dto);
        }
        catch (GameTypesApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameTypeDetail> ImportAsync(PortableGameTypePackage package, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(package);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var dto = ApiClientBridge.Convert<PortableGameTypePackage, PortableGameTypePackageDto>(package);
            var imported = await api.ImportAsync(dto, cancellationToken).ConfigureAwait(false);
            return ApiClientBridge.Convert<GameTypeDetailDto, GameTypeDetail>(imported);
        }
        catch (GameTypesApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameTypeRevision> AddRevisionAsync(string key, SaveGameTypeRevisionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var dto = ApiClientBridge.Convert<SaveGameTypeRevisionRequest, SaveGameTypeRevisionRequestDto>(request);
            var added = await api.AddRevisionAsync(key, dto, cancellationToken).ConfigureAwait(false);
            return ApiClientBridge.Convert<GameTypeRevisionDto, GameTypeRevision>(added);
        }
        catch (GameTypesApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameTypeRevision> UpdateRevisionAsync(string key, int revisionId, SaveGameTypeRevisionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var dto = ApiClientBridge.Convert<SaveGameTypeRevisionRequest, SaveGameTypeRevisionRequestDto>(request);
            var updated = await api.UpdateRevisionAsync(key, revisionId, dto, cancellationToken).ConfigureAwait(false);
            return ApiClientBridge.Convert<GameTypeRevisionDto, GameTypeRevision>(updated);
        }
        catch (GameTypesApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameTypeRevision> PublishRevisionAsync(string key, int revisionId, bool setAsCurrentRevision, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var published = await api.PublishRevisionAsync(
                key,
                revisionId,
                new PublishRevisionRequestDto { SetAsCurrentRevision = setAsCurrentRevision },
                cancellationToken).ConfigureAwait(false);

            return ApiClientBridge.Convert<GameTypeRevisionDto, GameTypeRevision>(published);
        }
        catch (GameTypesApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task SetCurrentRevisionAsync(string key, int revisionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            await api.SetCurrentRevisionAsync(key, revisionId, cancellationToken).ConfigureAwait(false);
        }
        catch (GameTypesApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameTypeSetupDetectionResult> DetectSetupAsync(string imageReference, string? versionTag, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(imageReference);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var result = await api.ScanTagAsync(
                new DetectGameTypeSetupRequestDto { ImageReference = imageReference, VersionTag = versionTag },
                cancellationToken).ConfigureAwait(false);

            return ApiClientBridge.Convert<GameTypeSetupDetectionResultDto, GameTypeSetupDetectionResult>(result);
        }
        catch (GameTypesApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameTypeSetupDetectionResult> DetectSetupAsync(string key, string imageReference, string? versionTag, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(imageReference);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var result = await api.ScanTag2Async(
                key,
                new DetectGameTypeSetupRequestDto { ImageReference = imageReference, VersionTag = versionTag },
                cancellationToken).ConfigureAwait(false);

            return ApiClientBridge.Convert<GameTypeSetupDetectionResultDto, GameTypeSetupDetectionResult>(result);
        }
        catch (GameTypesApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    public async Task<GameTypeSetupComparisonResult> CompareSetupAsync(string key, string imageReference, string? versionTag, int revisionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(imageReference);

        try
        {
            var api = await ResolveClientAsync().ConfigureAwait(false);
            var result = await api.CompareDetectionAsync(
                key,
                new CompareGameTypeSetupRequestDto
                {
                    ImageReference = imageReference,
                    VersionTag = versionTag,
                    RevisionId = revisionId
                },
                cancellationToken).ConfigureAwait(false);

            return ApiClientBridge.Convert<GameTypeSetupComparisonResultDto, GameTypeSetupComparisonResult>(result);
        }
        catch (GameTypesApiException ex)
        {
            throw ApiClientBridge.ToHttpRequestException(ex.StatusCode, ex.Response, ex);
        }
    }

    private async Task<IGameTypesApi> ResolveClientAsync()
    {
        if (gameTypesApi is not null)
        {
            return gameTypesApi;
        }

        var client = await ApiClientBridge
            .CreateAuthorizedHttpClientAsync(httpClientFactory, apiOptions.BaseUri, authStateProvider)
            .ConfigureAwait(false);

        return new GameTypesApi(client);
    }
}
