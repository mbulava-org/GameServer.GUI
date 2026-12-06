using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using GameServer.Web.Configurations;
using GameServer.Web.Models.V2;
using GameServer.Web.Services.V2;
using Moq;

namespace GameServer.Web.Tests.Services.V2;

public class GameServerV2ApiServiceTests
{
    [Fact]
    public async Task GetListAsync_WhenApiReturnsPayload_ShouldDeserializeServers()
    {
        // Arrange
        var service = CreateService(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/v2/gameservers")
            {
                return CreateJsonResponse(new List<GameServerListItem>
                {
                    new()
                    {
                        ServerId = "srv-1",
                        Name = "Minecraft Survival",
                        Status = "Running"
                    }
                });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        // Act
        var result = await service.GetListAsync();

        // Assert
        var server = Assert.Single(result);
        Assert.Equal("srv-1", server.ServerId);
        Assert.Equal("Running", server.Status);
    }

    [Fact]
    public async Task GetByServerIdAsync_WhenApiReturnsNotFound_ShouldReturnNull()
    {
        // Arrange
        var service = CreateService(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        // Act
        var result = await service.GetByServerIdAsync("missing");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task ValidateAsync_WhenApiReturnsPayload_ShouldDeserializeValidationResult()
    {
        // Arrange
        var service = CreateService(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/v2/gameservers/validate")
            {
                return CreateJsonResponse(new GameServerValidationResult
                {
                    IsValid = true,
                    ResolvedPorts = [ new GameServerResolvedPort { ContainerPort = 25565, Protocol = "tcp" } ]
                });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        // Act
        var result = await service.ValidateAsync(new SaveGameServerRequest
        {
            Name = "Minecraft Survival",
            GameTypeRevisionId = 10
        });

        // Assert
        Assert.True(result.IsValid);
        Assert.Equal(25565, Assert.Single(result.ResolvedPorts).ContainerPort);
    }

    [Fact]
    public async Task CreateAsync_WhenApiReturnsPayload_ShouldDeserializeDetail()
    {
        // Arrange
        var service = CreateService(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/v2/gameservers")
            {
                return CreateJsonResponse(new GameServerDetail
                {
                    ServerId = "srv-1",
                    Name = "Minecraft Survival",
                    ServiceName = "gameserver-srv-1",
                    Status = "Stopped"
                });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        // Act
        var result = await service.CreateAsync(new SaveGameServerRequest
        {
            Name = "Minecraft Survival",
            GameTypeRevisionId = 10
        });

        // Assert
        Assert.Equal("srv-1", result.ServerId);
        Assert.Equal("Stopped", result.Status);
    }

    [Fact]
    public async Task DeleteAsync_WhenApiReturnsNoContent_ShouldSucceed()
    {
        // Arrange
        var requestUriCaptured = string.Empty;
        var service = CreateService(request =>
        {
            if (request.Method == HttpMethod.Delete && request.RequestUri?.AbsolutePath == "/api/v2/gameservers/srv-1")
            {
                requestUriCaptured = request.RequestUri.ToString();
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        // Act
        await service.DeleteAsync("srv-1", softDelete: true);

        // Assert
        Assert.Contains("/api/v2/gameservers/srv-1?softDelete=true", requestUriCaptured, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StartAsync_WhenApiReturnsPayload_ShouldDeserializeDetail()
    {
        var service = CreateService(request =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/api/v2/gameservers/srv-1/start")
            {
                return CreateJsonResponse(new GameServerDetail
                {
                    ServerId = "srv-1",
                    Name = "Minecraft Survival",
                    Status = "Running"
                });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var result = await service.StartAsync("srv-1");
        Assert.Equal("srv-1", result.ServerId);
        Assert.Equal("Running", result.Status);
    }

    [Fact]
    public async Task StopAsync_WhenApiReturnsPayload_ShouldDeserializeDetail()
    {
        var service = CreateService(request =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/api/v2/gameservers/srv-1/stop")
            {
                return CreateJsonResponse(new GameServerDetail
                {
                    ServerId = "srv-1",
                    Name = "Minecraft Survival",
                    Status = "Stopped"
                });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var result = await service.StopAsync("srv-1");
        Assert.Equal("srv-1", result.ServerId);
        Assert.Equal("Stopped", result.Status);
    }

    [Fact]
    public async Task RestartAsync_WhenApiReturnsPayload_ShouldDeserializeDetail()
    {
        var service = CreateService(request =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/api/v2/gameservers/srv-1/restart")
            {
                return CreateJsonResponse(new GameServerDetail
                {
                    ServerId = "srv-1",
                    Name = "Minecraft Survival",
                    Status = "Running"
                });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var result = await service.RestartAsync("srv-1");
        Assert.Equal("srv-1", result.ServerId);
        Assert.Equal("Running", result.Status);
    }

    [Fact]
    public async Task RedeployAsync_WhenApiReturnsPayload_ShouldDeserializeDetail()
    {
        var service = CreateService(request =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == "/api/v2/gameservers/srv-1/redeploy")
            {
                return CreateJsonResponse(new GameServerDetail
                {
                    ServerId = "srv-1",
                    Name = "Minecraft Survival",
                    Status = "Running"
                });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var result = await service.RedeployAsync("srv-1");
        Assert.Equal("srv-1", result.ServerId);
        Assert.Equal("Running", result.Status);
    }

    [Fact]
    public async Task GetListAsync_WhenAuthenticated_ShouldSendBearerToken()
    {
        // Arrange
        string? capturedAuthHeader = null;
        var jsRuntimeMock = new Mock<Microsoft.JSInterop.IJSRuntime>();
        jsRuntimeMock.Setup(j => j.InvokeAsync<string?>("localStorage.getItem", It.Is<object[]>(a => (string)a[0] == "gs_auth_token")))
            .ReturnsAsync("test-jwt-token");

        var authStateProvider = new GameServer.Web.Services.Auth.JwtAuthenticationStateProvider(jsRuntimeMock.Object);

        var service = CreateService(request =>
        {
            capturedAuthHeader = request.Headers.Authorization?.ToString();
            return CreateJsonResponse(new List<GameServerListItem>());
        }, authStateProvider);

        // Act
        await service.GetListAsync();

        // Assert
        Assert.Equal("Bearer test-jwt-token", capturedAuthHeader);
    }

    [Fact]
    public async Task GetInstancesAsync_WhenApiReturnsPayload_ShouldDeserializeInstances()
    {
        // Arrange
        var service = CreateService(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/v2/gameservers/srv-1/instances")
            {
                return CreateJsonResponse(new List<GameServerInstanceInfo>
                {
                    new()
                    {
                        InstanceId = "cnt-1",
                        State = "running",
                        IsCurrent = true
                    }
                });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        // Act
        var result = await service.GetInstancesAsync("srv-1");

        // Assert
        var instance = Assert.Single(result);
        Assert.Equal("cnt-1", instance.InstanceId);
        Assert.Equal("running", instance.State);
        Assert.True(instance.IsCurrent);
    }

    [Fact]
    public async Task GetLogsAsync_WhenApiReturnsLogs_ShouldReturnString()
    {
        // Arrange
        var service = CreateService(request =>
        {
            if (request.RequestUri?.AbsolutePath == "/api/v2/gameservers/srv-1/logs")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("Server started successfully.\nReady for connections.", Encoding.UTF8, "text/plain")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        // Act
        var result = await service.GetLogsAsync("srv-1", tail: 100);

        // Assert
        Assert.Contains("Server started successfully", result);
    }

    private static GameServerV2ApiService CreateService(
        Func<HttpRequestMessage, HttpResponseMessage> handler,
        GameServer.Web.Services.Auth.JwtAuthenticationStateProvider? authStateProvider = null)
    {
        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory
            .Setup(factory => factory.CreateClient(It.IsAny<string>()))
            .Returns(new HttpClient(new StubHttpMessageHandler(handler))
            {
                BaseAddress = new Uri("http://localhost/")
            });

        var options = new GameServerDockerApi
        {
            BaseUri = "http://localhost/"
        };

        return new GameServerV2ApiService(httpClientFactory.Object, options, authStateProvider);
    }

    private static HttpResponseMessage CreateJsonResponse<T>(T payload)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(handler(request));
        }
    }
}
