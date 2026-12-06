using GameServer.API.Client;
using GameServer.Web.Models.V2;

namespace GameServer.Web.Services.V2;

public sealed class MountTypeConfigApiService(
    IHttpClientFactory httpClientFactory,
    Configurations.GameServerDockerApi apiOptions,
    Services.Auth.JwtAuthenticationStateProvider? authStateProvider = null,
    IMountTypeConfigApi? mountTypeConfigApi = null) : IMountTypeConfigApiService
{
    public async Task<IReadOnlyList<MountTypeConfig>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        var api = await ResolveClientAsync().ConfigureAwait(false);
        var configs = await api.GetAllAsync(cancellationToken).ConfigureAwait(false);
        return configs?.Select(MapToModel).ToList()
            ?? throw new InvalidOperationException("The mount type config response did not contain a payload.");
    }

    public async Task<MountTypeConfig> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        var api = await ResolveClientAsync().ConfigureAwait(false);
        var config = await api.GetAsync(key, cancellationToken).ConfigureAwait(false);
        return config is not null
            ? MapToModel(config)
            : throw new InvalidOperationException("The mount type config response did not contain a payload.");
    }

    public async Task<MountTypeConfig> SaveAsync(MountTypeConfig config, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(config);

        var api = await ResolveClientAsync().ConfigureAwait(false);
        var dto = new MountTypeConfigDto
        {
            Key = config.Key,
            DisplayName = config.DisplayName,
            Description = config.Description,
            VolumeNameFormat = config.VolumeNameFormat,
            Options = config.Options,
            IsActive = config.IsActive,
            CreatedAt = config.CreatedAt,
            UpdatedAt = config.UpdatedAt
        };

        var saved = await api.SaveAsync(config.Key, dto, cancellationToken).ConfigureAwait(false);
        return saved is not null
            ? MapToModel(saved)
            : throw new InvalidOperationException("The save response did not contain a payload.");
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        var api = await ResolveClientAsync().ConfigureAwait(false);
        await api.DeleteAsync(key, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IMountTypeConfigApi> ResolveClientAsync()
    {
        if (mountTypeConfigApi is not null)
        {
            return mountTypeConfigApi;
        }

        var baseUri = apiOptions.BaseUri;
        if (string.IsNullOrWhiteSpace(baseUri))
        {
            throw new InvalidOperationException("GameServerDockerApi:BaseUri must be configured.");
        }

        var client = httpClientFactory.CreateClient("GameServerApi");
        if (!baseUri.EndsWith('/'))
        {
            baseUri += "/";
        }

        client.BaseAddress = new Uri(baseUri);

        if (authStateProvider is not null)
        {
            var token = await authStateProvider.GetTokenAsync().ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(token))
            {
                client.DefaultRequestHeaders.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            }
        }

        return new MountTypeConfigApi(client);
    }

    private static MountTypeConfig MapToModel(MountTypeConfigDto dto)
    {
        return new MountTypeConfig
        {
            Key = dto.Key ?? string.Empty,
            DisplayName = dto.DisplayName ?? string.Empty,
            Description = dto.Description,
            VolumeNameFormat = dto.VolumeNameFormat,
            Options = dto.Options is not null
                ? new Dictionary<string, string>(dto.Options)
                : null,
            IsActive = dto.IsActive,
            CreatedAt = dto.CreatedAt.UtcDateTime,
            UpdatedAt = dto.UpdatedAt.UtcDateTime
        };
    }
}
