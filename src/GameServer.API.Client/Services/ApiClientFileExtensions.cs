using System;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GameServer.API.Client
{
    public partial interface IBackupsApi
    {
        Task<byte[]> DownloadBytesAsync(int id, CancellationToken cancellationToken = default);
    }

    public partial class BackupsApi
    {
        public async Task<byte[]> DownloadBytesAsync(int id, CancellationToken cancellationToken = default)
        {
            var url = $"api/v2/backups/{Uri.EscapeDataString(id.ToString(System.Globalization.CultureInfo.InvariantCulture))}/download";
            using var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public partial interface IGameServersFilesApi
    {
        Task<byte[]> DownloadBytesAsync(string serverId, string volumePath, string subPath, CancellationToken cancellationToken = default);
    }

    public partial class GameServersFilesApi
    {
        public async Task<byte[]> DownloadBytesAsync(
            string serverId,
            string volumePath,
            string subPath,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(serverId))
                throw new ArgumentException("Server ID is required.", nameof(serverId));

            var urlBuilder = new StringBuilder();
            urlBuilder.Append("api/v2/gameservers/");
            urlBuilder.Append(Uri.EscapeDataString(serverId));
            urlBuilder.Append("/files/download?");

            if (volumePath != null)
            {
                urlBuilder.Append("volumePath=").Append(Uri.EscapeDataString(volumePath)).Append('&');
            }

            if (subPath != null)
            {
                urlBuilder.Append("subPath=").Append(Uri.EscapeDataString(subPath)).Append('&');
            }

            urlBuilder.Length--;

            using var response = await _httpClient.GetAsync(urlBuilder.ToString(), cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public partial interface IGameServersApi
    {
        Task<string> GetRawLogsAsync(string serverId, string? instanceId = null, int tail = 200, CancellationToken cancellationToken = default);
    }

    public partial class GameServersApi
    {
        public async Task<string> GetRawLogsAsync(
            string serverId,
            string? instanceId = null,
            int tail = 200,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(serverId))
                throw new ArgumentException("Server ID is required.", nameof(serverId));

            var url = $"api/v2/gameservers/{Uri.EscapeDataString(serverId)}/logs?tail={tail}";
            if (!string.IsNullOrWhiteSpace(instanceId))
            {
                url += $"&instanceId={Uri.EscapeDataString(instanceId)}";
            }

            using var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public partial interface IAuthApi
    {
        Task<(bool Success, string? Error, string? Message)> RegisterWithMessageAsync(
            RegisterRequestDto request,
            CancellationToken cancellationToken = default);
    }

    public partial class AuthApi
    {
        public async Task<(bool Success, string? Error, string? Message)> RegisterWithMessageAsync(
            RegisterRequestDto request,
            CancellationToken cancellationToken = default)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));

            var json = Newtonsoft.Json.JsonConvert.SerializeObject(request);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var response = await _httpClient.PostAsync("api/v2/auth/register", content, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            string? ExtractField(string field)
            {
                if (string.IsNullOrWhiteSpace(body)) return null;
                try
                {
                    var obj = Newtonsoft.Json.Linq.JObject.Parse(body);
                    return obj[field]?.ToString();
                }
                catch
                {
                    return null;
                }
            }

            if (response.IsSuccessStatusCode)
            {
                return (true, null, ExtractField("message") ?? "Account created successfully. Your account is pending activation by an administrator before you can log in.");
            }

            return (false, ExtractField("error") ?? "Could not complete registration.", null);
        }
    }
}
