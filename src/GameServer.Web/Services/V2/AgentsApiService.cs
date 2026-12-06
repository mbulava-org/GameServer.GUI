using System.Net;
using System.Net.Http.Json;
using GameServer.Web.Models.V2;

namespace GameServer.Web.Services.V2;

public sealed class AgentsApiService(
    IHttpClientFactory httpClientFactory,
    Configurations.GameServerDockerApi apiOptions,
    Services.Auth.JwtAuthenticationStateProvider? authStateProvider = null) : IAgentsApiService
{
    public async Task<AgentsOverview> GetOverviewAsync(bool refresh = true, CancellationToken cancellationToken = default)
    {
        using var client = await CreateClientAsync().ConfigureAwait(false);
        var url = $"api/v2/agents?refresh={(refresh ? "true" : "false")}";
        using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadFromJsonAsync<AgentsOverview>(cancellationToken).ConfigureAwait(false)
            ?? new AgentsOverview();
    }

    public async Task<AgentNodeSummary?> GetAgentAsync(string nodeId, bool refresh = true, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);

        using var client = await CreateClientAsync().ConfigureAwait(false);
        var url = $"api/v2/agents/{Uri.EscapeDataString(nodeId)}?refresh={(refresh ? "true" : "false")}";
        using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<AgentNodeSummary>(cancellationToken).ConfigureAwait(false);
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
            var token = await authStateProvider.GetTokenAsync().ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(token))
            {
                client.DefaultRequestHeaders.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            }
        }

        return client;
    }
}
