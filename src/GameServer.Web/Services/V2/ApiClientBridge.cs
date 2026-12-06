using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using GameServer.API.Client;
using Newtonsoft.Json;

namespace GameServer.Web.Services.V2;

internal static class ApiClientBridge
{
    private static readonly JsonSerializerSettings ConvertSettings = new()
    {
        NullValueHandling = NullValueHandling.Ignore
    };

    public static TTarget Convert<TSource, TTarget>(TSource source)
    {
        var json = JsonConvert.SerializeObject(source, ConvertSettings);
        return JsonConvert.DeserializeObject<TTarget>(json, ConvertSettings)
            ?? throw new InvalidOperationException($"Failed to convert {typeof(TSource).Name} to {typeof(TTarget).Name}.");
    }

    public static async Task<HttpClient> CreateAuthorizedHttpClientAsync(
        IHttpClientFactory httpClientFactory,
        string? baseUri,
        Services.Auth.JwtAuthenticationStateProvider? authStateProvider)
    {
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
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
        }

        return client;
    }

    public static HttpRequestException ToHttpRequestException(int statusCode, string? responseBody, Exception innerException)
    {
        var message = ExtractErrorMessage(responseBody);
        if (string.IsNullOrWhiteSpace(message))
        {
            message = $"Response status code does not indicate success: {statusCode}.";
        }

        return new HttpRequestException(message, innerException, (HttpStatusCode)statusCode);
    }

    private static string? ExtractErrorMessage(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var propName in new[] { "error", "detail", "title", "message" })
                {
                    if (doc.RootElement.TryGetProperty(propName, out var prop) &&
                        prop.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(prop.GetString()))
                    {
                        return prop.GetString();
                    }
                }
            }
        }
        catch
        {
            // Non-JSON error body
        }

        return responseBody;
    }
}
