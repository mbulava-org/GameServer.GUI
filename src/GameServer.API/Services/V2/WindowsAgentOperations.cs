using System.Net.Http.Json;
using GameServer.API.Interfaces;

namespace GameServer.API.Services.V2;

/// <summary>
/// Implements HTTP operations against Windows Host Agent endpoints.
/// </summary>
public sealed class WindowsAgentOperations(
    IHttpClientFactory httpClientFactory,
    ILogger<WindowsAgentOperations> logger) : IWindowsAgentOperations
{
    public async Task<WindowsProcessInfo?> StartServerAsync(string agentUrl, WindowsStartServerRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentUrl);
        ArgumentNullException.ThrowIfNull(request);

        using var client = CreateClient(agentUrl);
        var response = await client.PostAsJsonAsync("api/servers/start", request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            logger.LogWarning("Failed to start server {ServerId} on Windows agent {Url}. Status={StatusCode}, Error={Error}",
                request.ServerId, agentUrl, response.StatusCode, error);
            return null;
        }

        return await response.Content.ReadFromJsonAsync<WindowsProcessInfo>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<WindowsProcessInfo?> StopServerAsync(string agentUrl, string serverId, WindowsStopServerRequest? request = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        var gracefulSeconds = request?.GracefulTimeoutSeconds ?? 30;
        var httpTimeout = TimeSpan.FromSeconds(Math.Max(90, gracefulSeconds + 30));
        using var client = CreateClient(agentUrl, httpTimeout);
        var response = await client.PostAsJsonAsync($"api/servers/{Uri.EscapeDataString(serverId)}/stop", request ?? new WindowsStopServerRequest(), cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            logger.LogInformation("Server {ServerId} is not active on Windows agent {Url}; treating as already stopped.",
                serverId, agentUrl);
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            logger.LogWarning("Failed to stop server {ServerId} on Windows agent {Url}. Status={StatusCode}, Error={Error}",
                serverId, agentUrl, response.StatusCode, error);
            return null;
        }

        return await response.Content.ReadFromJsonAsync<WindowsProcessInfo>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<WindowsProcessInfo?> RestartServerAsync(string agentUrl, string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        using var client = CreateClient(agentUrl, TimeSpan.FromSeconds(90));
        var response = await client.PostAsync($"api/servers/{Uri.EscapeDataString(serverId)}/restart", null, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            logger.LogWarning("Failed to restart server {ServerId} on Windows agent {Url}. Status={StatusCode}, Error={Error}",
                serverId, agentUrl, response.StatusCode, error);
            return null;
        }

        return await response.Content.ReadFromJsonAsync<WindowsProcessInfo>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<WindowsProcessInfo?> GetServerInfoAsync(string agentUrl, string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        using var client = CreateClient(agentUrl);
        var response = await client.GetAsync($"api/servers/{Uri.EscapeDataString(serverId)}", cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        return await response.Content.ReadFromJsonAsync<WindowsProcessInfo>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<WindowsProcessStats?> GetServerStatsAsync(string agentUrl, string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        using var client = CreateClient(agentUrl);
        var response = await client.GetAsync($"api/servers/{Uri.EscapeDataString(serverId)}/stats", cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        return await response.Content.ReadFromJsonAsync<WindowsProcessStats>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>?> GetServerLogsAsync(string agentUrl, string serverId, int tail = 100, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);

        using var client = CreateClient(agentUrl);
        var response = await client.GetAsync($"api/servers/{Uri.EscapeDataString(serverId)}/logs?tail={Math.Max(1, tail)}", cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var payload = await response.Content.ReadFromJsonAsync<WindowsProcessLogsResponse>(cancellationToken).ConfigureAwait(false);
        return payload?.Logs;
    }

    private sealed record WindowsProcessLogsResponse
    {
        public string ServerId { get; init; } = string.Empty;
        public List<string> Logs { get; init; } = [];
    }

    public async Task<WindowsSteamCmdJobResult?> InstallOrUpdateSteamAppAsync(
        string agentUrl,
        WindowsSteamAppInstallRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentUrl);
        ArgumentNullException.ThrowIfNull(request);

        using var client = CreateClient(agentUrl, TimeSpan.FromMinutes(30));
        var response = await client.PostAsJsonAsync("api/steamcmd/install", request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            logger.LogWarning("Failed to install/update Steam app {AppId} for server {ServerId} on Windows agent {Url}. Status={StatusCode}, Error={Error}",
                request.AppId, request.ServerId, agentUrl, response.StatusCode, error);
            return null;
        }

        return await response.Content.ReadFromJsonAsync<WindowsSteamCmdJobResult>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<WindowsBepInExInstallResult?> InstallBepInExAsync(
        string agentUrl,
        WindowsBepInExInstallRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentUrl);
        ArgumentNullException.ThrowIfNull(request);

        using var client = CreateClient(agentUrl, timeout: TimeSpan.FromMinutes(5));
        var response = await client.PostAsJsonAsync("api/mods/bepinex/install", request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            logger.LogWarning("Failed to install/configure BepInEx for server {ServerId} on Windows agent {Url}. Status={StatusCode}, Error={Error}",
                request.ServerId, agentUrl, response.StatusCode, error);
            return new WindowsBepInExInstallResult
            {
                Success = false,
                Enabled = request.Enabled,
                Message = $"Windows Agent returned {(int)response.StatusCode}: {error}"
            };
        }

        return await response.Content.ReadFromJsonAsync<WindowsBepInExInstallResult>(cancellationToken).ConfigureAwait(false);
    }

    public async Task<WindowsBepInExInstallResult?> InstallBepInExArchiveAsync(
        string agentUrl,
        WindowsBepInExInstallRequest request,
        Stream archiveStream,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentUrl);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(archiveStream);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        using var client = CreateClient(agentUrl, timeout: TimeSpan.FromMinutes(5));
        using var form = new MultipartFormDataContent();
        if (!string.IsNullOrWhiteSpace(request.ServerId))
        {
            form.Add(new StringContent(request.ServerId), "serverId");
        }
        if (!string.IsNullOrWhiteSpace(request.InstallDirectory))
        {
            form.Add(new StringContent(request.InstallDirectory), "installDirectory");
        }
        if (!string.IsNullOrWhiteSpace(request.DownloadUrl))
        {
            form.Add(new StringContent(request.DownloadUrl), "sourceKey");
        }
        form.Add(new StringContent(request.ForceReinstall.ToString().ToLowerInvariant()), "forceReinstall");
        form.Add(new StreamContent(archiveStream), "archive", Path.GetFileName(fileName));

        var response = await client.PostAsync("api/mods/bepinex/install-archive", form, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            logger.LogWarning("Failed to upload BepInEx archive '{FileName}' for server {ServerId} to Windows agent {Url}. Status={StatusCode}, Error={Error}",
                fileName, request.ServerId, agentUrl, response.StatusCode, error);
            return new WindowsBepInExInstallResult
            {
                Success = false,
                Enabled = request.Enabled,
                Message = $"Windows Agent returned {(int)response.StatusCode}: {error}"
            };
        }

        return await response.Content.ReadFromJsonAsync<WindowsBepInExInstallResult>(cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> WriteServerFileAsync(
        string agentUrl,
        string serverId,
        string subPath,
        string content,
        CancellationToken cancellationToken = default)
    {
        return WriteServerFileAsync(agentUrl, serverId, subPath, content, rootPath: null, cancellationToken);
    }

    public async Task<bool> WriteServerFileAsync(
        string agentUrl,
        string serverId,
        string subPath,
        string content,
        string? rootPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        ArgumentException.ThrowIfNullOrWhiteSpace(subPath);

        using var client = CreateClient(agentUrl);
        var url = $"api/files/servers/{Uri.EscapeDataString(serverId)}/content?subPath={Uri.EscapeDataString(subPath)}";
        if (!string.IsNullOrWhiteSpace(rootPath))
        {
            url += $"&rootPath={Uri.EscapeDataString(rootPath)}";
        }
        var response = await client.PutAsJsonAsync(url, new { Content = content }, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            logger.LogWarning("Failed to write file '{SubPath}' for server {ServerId} on Windows agent {Url}. Status={StatusCode}, Error={Error}",
                subPath, serverId, agentUrl, response.StatusCode, error);
            return false;
        }

        return true;
    }

    public async Task<IReadOnlyList<WindowsPortUsage>> CheckPortsBatchAsync(
        string agentUrl,
        IEnumerable<(int Port, string Protocol)> ports,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentUrl);
        ArgumentNullException.ThrowIfNull(ports);

        var payload = ports.Select(p => new { port = p.Port, protocol = p.Protocol }).ToList();
        if (payload.Count == 0)
        {
            return [];
        }

        using var client = CreateClient(agentUrl);
        var response = await client.PostAsJsonAsync("api/ports/check-batch", payload, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Failed to check batch ports on Windows agent {Url}. Status={StatusCode}", agentUrl, response.StatusCode);
            return [];
        }

        return await response.Content.ReadFromJsonAsync<List<WindowsPortUsage>>(cancellationToken).ConfigureAwait(false) ?? [];
    }

    public async Task<int?> AllocateLocalPortAsync(
        string agentUrl,
        string protocol = "tcp",
        int preferredPort = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentUrl);

        var normalizedProtocol = string.Equals(protocol, "udp", StringComparison.OrdinalIgnoreCase) ? "udp" : "tcp";
        using var client = CreateClient(agentUrl);
        var url = $"api/ports/allocate?protocol={Uri.EscapeDataString(normalizedProtocol)}&preferredPort={preferredPort}";
        var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Failed to allocate local {Protocol} port on Windows agent {Url}. Status={StatusCode}", normalizedProtocol, agentUrl, response.StatusCode);
            return null;
        }

        var result = await response.Content.ReadFromJsonAsync<AllocatedPortDto>(cancellationToken).ConfigureAwait(false);
        return result?.Port > 0 ? result.Port : null;
    }

    private sealed class AllocatedPortDto
    {
        public int Port { get; set; }
    }

    private HttpClient CreateClient(string agentUrl, TimeSpan? timeout = null)
    {
        var client = httpClientFactory.CreateClient();
        client.BaseAddress = new Uri(agentUrl.TrimEnd('/') + "/");
        client.Timeout = timeout ?? TimeSpan.FromSeconds(30);
        return client;
    }
}
