using System.Net;
using System.Text;
using GameServer.Web.Configurations;
using GameServer.Web.Services.Auth;
using GameServer.Web.Services.V2;
using Microsoft.JSInterop;
using Moq;

namespace GameServer.Web.Tests.Components.Layout;

public class MainLayoutRegressionTests
{
    [Fact]
    public void MainLayout_DoesNotDuplicateRadzenDialogAlongsideRadzenComponents()
    {
        var layoutPath = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "GameServer.Web", "Components", "Layout", "MainLayout.razor"));

        Assert.True(File.Exists(layoutPath), $"Expected MainLayout.razor at {layoutPath}");

        var content = File.ReadAllText(layoutPath);
        Assert.Contains("<RadzenComponents", content, StringComparison.Ordinal);
        Assert.DoesNotContain("<RadzenDialog", content, StringComparison.Ordinal);
        Assert.DoesNotContain("<RadzenNotification", content, StringComparison.Ordinal);
    }

    [Fact]
    public void AddonFitMinJs_HasBalancedParenthesesAndBraces()
    {
        var jsPath = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "GameServer.Web", "wwwroot", "js", "addon-fit.min.js"));

        Assert.True(File.Exists(jsPath), $"Expected addon-fit.min.js at {jsPath}");

        var content = File.ReadAllText(jsPath);
        Assert.Equal(content.Count(c => c == '('), content.Count(c => c == ')'));
        Assert.Equal(content.Count(c => c == '{'), content.Count(c => c == '}'));
    }

    [Fact]
    public async Task GameServerV2ApiService_AttachesBearerTokenFromScopedJwtAuthProvider()
    {
        var jsRuntime = new Mock<IJSRuntime>();
        jsRuntime
            .Setup(j => j.InvokeAsync<string?>("localStorage.getItem", It.IsAny<object?[]>()))
            .ReturnsAsync("test-jwt-token-value");

        var authProvider = new JwtAuthenticationStateProvider(jsRuntime.Object);

        string? capturedScheme = null;
        string? capturedParam = null;

        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(new StubHandler(req =>
            {
                capturedScheme = req.Headers.Authorization?.Scheme;
                capturedParam = req.Headers.Authorization?.Parameter;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"serverId":"srv-01","name":"ASKA","status":"Running"}""", Encoding.UTF8, "application/json")
                };
            })));

        var service = new GameServerV2ApiService(
            httpClientFactory.Object,
            new GameServerDockerApi { BaseUri = "http://localhost:5164/" },
            authProvider);

        var detail = await service.GetByServerIdAsync("srv-01");

        Assert.NotNull(detail);
        Assert.Equal("Bearer", capturedScheme);
        Assert.Equal("test-jwt-token-value", capturedParam);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
