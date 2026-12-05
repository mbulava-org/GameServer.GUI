using System.Net.Http.Json;
using GameServer.Web.Models.V2;

namespace GameServer.Web.Services.V2;

public sealed class GameServerV2ApiService(
    IHttpClientFactory httpClientFactory,
    Configurations.GameServerDockerApi apiOptions,
    Services.Auth.JwtAuthenticationStateProvider? authStateProvider = null) : IGameServerV2ApiService
{
    /// <summary>
    /// Gets the V2 GameServer list.
    /// </summary>
    public async Task<IReadOnlyList<GameServerListItem>> GetListAsync(bool includeDeleted = false, CancellationToken cancellationToken = default)
    {
        using var client = await CreateClientAsync();
        using var response = await client.GetAsync($"api/v2/gameservers?includeDeleted={includeDeleted}", cancellationToken);
        response.EnsureSuccessStatusCode();

        var payload = await response.Content.ReadFromJsonAsync<List<GameServerListItem>>(cancellationToken);
        return payload ?? [];
    }

    /// <summary>
    /// Gets the V2 GameServer detail payload.
    /// </summary>
    public async Task<GameServerDetail?> GetByServerIdAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        using var client = await CreateClientAsync();
        using var response = await client.GetAsync($"api/v2/gameservers/{Uri.EscapeDataString(serverId)}", cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<GameServerDetail>(cancellationToken);
    }

    /// <summary>
    /// Validates a V2 GameServer request.
    /// </summary>
    public async Task<GameServerValidationResult> ValidateAsync(SaveGameServerRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var client = await CreateClientAsync();
        using var response = await client.PostAsJsonAsync("api/v2/gameservers/validate", request, cancellationToken);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<GameServerValidationResult>(cancellationToken)
            ?? throw new InvalidOperationException("The V2 GameServer validation response did not contain a payload.");
    }

    /// <summary>
    /// Produces a dry-run preview of the Swarm service that would be created for a request.
    /// </summary>
    public async Task<GameServerDeploymentPreview> PreviewAsync(SaveGameServerRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var client = await CreateClientAsync();
        using var response = await client.PostAsJsonAsync("api/v2/gameservers/preview", request, cancellationToken);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<GameServerDeploymentPreview>(cancellationToken)
            ?? throw new InvalidOperationException("The V2 GameServer preview response did not contain a payload.");
    }

    /// <summary>
    /// Checks whether the supplied published ports are available for the given server.
    /// </summary>
    public async Task<GameServerPortAvailabilityResult> CheckPortAvailabilityAsync(GameServerPortAvailabilityRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var client = await CreateClientAsync();
        using var response = await client.PostAsJsonAsync("api/v2/gameservers/ports/availability", request, cancellationToken);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<GameServerPortAvailabilityResult>(cancellationToken)
            ?? throw new InvalidOperationException("The V2 GameServer port availability response did not contain a payload.");
    }

    /// <summary>
    /// Creates a V2 GameServer.
    /// </summary>
    public async Task<GameServerDetail> CreateAsync(SaveGameServerRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        using var client = await CreateClientAsync();
        using var response = await client.PostAsJsonAsync("api/v2/gameservers", request, cancellationToken);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<GameServerDetail>(cancellationToken)
            ?? throw new InvalidOperationException("The V2 GameServer create response did not contain a payload.");
    }

    /// <summary>
    /// Updates a V2 GameServer.
    /// </summary>
    public async Task<GameServerDetail> UpdateAsync(string serverId, SaveGameServerRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        ArgumentNullException.ThrowIfNull(request);

        using var client = await CreateClientAsync();
        using var response = await client.PutAsJsonAsync($"api/v2/gameservers/{Uri.EscapeDataString(serverId)}", request, cancellationToken);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<GameServerDetail>(cancellationToken)
            ?? throw new InvalidOperationException("The V2 GameServer update response did not contain a payload.");
    }

    /// <summary>
    /// Starts the Swarm service for a V2 GameServer.
    /// </summary>
    public async Task<GameServerDetail> StartAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        using var client = await CreateClientAsync();
        using var response = await client.PostAsync($"api/v2/gameservers/{Uri.EscapeDataString(serverId)}/start", null, cancellationToken);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<GameServerDetail>(cancellationToken)
            ?? throw new InvalidOperationException("The V2 GameServer start response did not contain a payload.");
    }

    /// <summary>
    /// Stops the Swarm service for a V2 GameServer.
    /// </summary>
    public async Task<GameServerDetail> StopAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        using var client = await CreateClientAsync();
        using var response = await client.PostAsync($"api/v2/gameservers/{Uri.EscapeDataString(serverId)}/stop", null, cancellationToken);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<GameServerDetail>(cancellationToken)
            ?? throw new InvalidOperationException("The V2 GameServer stop response did not contain a payload.");
    }

    /// <summary>
    /// Restarts the Swarm service for a V2 GameServer.
    /// </summary>
    public async Task<GameServerDetail> RestartAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        using var client = await CreateClientAsync();
        using var response = await client.PostAsync($"api/v2/gameservers/{Uri.EscapeDataString(serverId)}/restart", null, cancellationToken);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<GameServerDetail>(cancellationToken)
            ?? throw new InvalidOperationException("The V2 GameServer restart response did not contain a payload.");
    }

    /// <summary>
    /// Redeploys and updates the Swarm service for a V2 GameServer.
    /// </summary>
    public async Task<GameServerDetail> RedeployAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        using var client = await CreateClientAsync();
        using var response = await client.PostAsync($"api/v2/gameservers/{Uri.EscapeDataString(serverId)}/redeploy", null, cancellationToken);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<GameServerDetail>(cancellationToken)
            ?? throw new InvalidOperationException("The V2 GameServer redeploy response did not contain a payload.");
    }

    /// <summary>
    /// Deletes a V2 GameServer.
    /// </summary>
    public async Task DeleteAsync(string serverId, bool softDelete = true, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        using var client = await CreateClientAsync();
        using var response = await client.DeleteAsync($"api/v2/gameservers/{Uri.EscapeDataString(serverId)}?softDelete={softDelete}", cancellationToken);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Gets the historical resource utilization records for a V2 GameServer.
    /// </summary>
    public async Task<GameServerCalculatedResourceHistory> GetResourceHistoryAsync(
        string serverId,
        DateTime? from = null,
        DateTime? to = null,
        int maxDataPoints = 5000,
        string calculation = "avg",
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        using var client = await CreateClientAsync();
        var url = $"api/v2/gameservers/{Uri.EscapeDataString(serverId)}/resources/history?maxDataPoints={maxDataPoints}&calculation={Uri.EscapeDataString(calculation)}";
        if (from.HasValue)
        {
            url += $"&from={Uri.EscapeDataString(from.Value.ToString("o"))}";
        }
        if (to.HasValue)
        {
            url += $"&to={Uri.EscapeDataString(to.Value.ToString("o"))}";
        }

        using var response = await client.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<GameServerCalculatedResourceHistory>(cancellationToken)
            ?? new GameServerCalculatedResourceHistory { ServerId = serverId };
    }

    /// <summary>
    /// Gets per-group access rows for a server, scoped to the current user's groups.
    /// </summary>
    public async Task<IReadOnlyList<ServerGroupAccessRow>> GetServerGroupAccessAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        using var client = await CreateClientAsync();
        using var response = await client.GetAsync($"api/v2/gameservers/{Uri.EscapeDataString(serverId)}/group-access", cancellationToken);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<List<ServerGroupAccessRow>>(cancellationToken) ?? [];
    }

    /// <summary>
    /// Sets per-group access for a server, scoped to the current user's groups.
    /// </summary>
    public async Task<IReadOnlyList<ServerGroupAccessRow>> SetServerGroupAccessAsync(string serverId, SetServerGroupAccessRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        ArgumentNullException.ThrowIfNull(request);

        using var client = await CreateClientAsync();
        using var response = await client.PutAsJsonAsync($"api/v2/gameservers/{Uri.EscapeDataString(serverId)}/group-access", request, cancellationToken);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<List<ServerGroupAccessRow>>(cancellationToken) ?? [];
    }

    /// <summary>
    /// Gets the list of Swarm task/container instances for a V2 GameServer.
    /// </summary>
    public async Task<IReadOnlyList<GameServerInstanceInfo>> GetInstancesAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        using var client = await CreateClientAsync();
        using var response = await client.GetAsync($"api/v2/gameservers/{Uri.EscapeDataString(serverId)}/instances", cancellationToken);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<List<GameServerInstanceInfo>>(cancellationToken) ?? [];
    }

    /// <summary>
    /// Gets logs for a specific instance or the active instance of a V2 GameServer.
    /// </summary>
    public async Task<string> GetLogsAsync(string serverId, string? instanceId = null, int tail = 200, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        using var client = await CreateClientAsync();
        var url = $"api/v2/gameservers/{Uri.EscapeDataString(serverId)}/logs?tail={tail}";
        if (!string.IsNullOrWhiteSpace(instanceId))
        {
            url += $"&instanceId={Uri.EscapeDataString(instanceId)}";
        }

        using var response = await client.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    /// <summary>
    /// Checks whether a new release/digest of the container image tag is available at the source registry.
    /// </summary>
    public async Task<ContainerImageUpdateStatus> CheckImageUpdateAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        using var client = await CreateClientAsync();
        using var response = await client.GetAsync($"api/v2/gameservers/{Uri.EscapeDataString(serverId)}/image-update", cancellationToken);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<ContainerImageUpdateStatus>(cancellationToken)
            ?? new ContainerImageUpdateStatus { ServerId = serverId };
    }

    /// <summary>
    /// Updates the container to the latest image tag release and redeploys the service.
    /// </summary>
    public async Task<GameServerDetail> UpdateContainerImageAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        using var client = await CreateClientAsync();
        using var response = await client.PostAsync($"api/v2/gameservers/{Uri.EscapeDataString(serverId)}/update-image", null, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException(!string.IsNullOrWhiteSpace(error) ? error : $"Failed to update container image (Status {(int)response.StatusCode}).");
        }

        return await response.Content.ReadFromJsonAsync<GameServerDetail>(cancellationToken)
            ?? throw new InvalidOperationException($"Empty response returned from update-image for server '{serverId}'.");
    }


    private async Task<HttpClient> CreateClientAsync()
    {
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
            var token = await authStateProvider.GetTokenAsync();
            if (!string.IsNullOrWhiteSpace(token))
            {
                client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            }
        }

        return client;
    }
}
