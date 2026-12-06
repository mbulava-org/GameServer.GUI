using System.Net;
using System.Text.Json;
using GameServer.API.Dtos.V2;
using GameServer.API.Interfaces;
using GameServer.API.Models;
using GameServer.API.Models.V2;
using GameServer.API.Repositories.V2;
using GameServer.API.Services.V2;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;
using Xunit;

namespace GameServer.API.Tests.Services.V2;

public class GameServerFilesServiceTests
{
    private readonly Mock<IGameServerRepository> _gameServerRepoMock;
    private readonly Mock<IMountTypeConfigRepository> _mountTypeConfigRepoMock;
    private readonly Mock<INodeAgentDiscovery> _nodeAgentDiscoveryMock;
    private readonly Mock<IServerResourceMonitor> _serverResourceMonitorMock;
    private readonly Mock<IHttpClientFactory> _httpClientFactoryMock;
    private readonly Mock<HttpMessageHandler> _httpHandlerMock;
    private readonly GameServerFilesService _service;

    public GameServerFilesServiceTests()
    {
        _gameServerRepoMock = new Mock<IGameServerRepository>();
        _mountTypeConfigRepoMock = new Mock<IMountTypeConfigRepository>();
        _nodeAgentDiscoveryMock = new Mock<INodeAgentDiscovery>();
        _serverResourceMonitorMock = new Mock<IServerResourceMonitor>();
        _httpClientFactoryMock = new Mock<IHttpClientFactory>();
        _httpHandlerMock = new Mock<HttpMessageHandler>();

        var httpClient = new HttpClient(_httpHandlerMock.Object);
        _httpClientFactoryMock.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(httpClient);

        _service = new GameServerFilesService(
            _gameServerRepoMock.Object,
            _mountTypeConfigRepoMock.Object,
            _nodeAgentDiscoveryMock.Object,
            _httpClientFactoryMock.Object,
            new MemoryCache(new MemoryCacheOptions()),
            NullLogger<GameServerFilesService>.Instance,
            _serverResourceMonitorMock.Object);
    }

    private void SetupActiveServer(string serverId, string containerId, string agentUrl)
    {
        var usage = new ServerResourceUsage
        {
            ServerId = serverId,
            ContainerIds = [containerId]
        };

        _serverResourceMonitorMock.Setup(m => m.GetSnapshotAsync(serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(usage);

        var endpoint = new NodeAgentEndpoint
        {
            NodeId = "node-1",
            NodeName = "worker-1",
            InternalUrl = agentUrl
        };

        _nodeAgentDiscoveryMock.Setup(d => d.GetAgentForContainerAsync(containerId))
            .ReturnsAsync(endpoint);
        _nodeAgentDiscoveryMock.Setup(d => d.GetAgentForServerAsync(serverId))
            .ReturnsAsync(endpoint);
    }

    [Fact]
    public async Task ListFilesAsync_WhenServerIsRunning_QueriesAgentAndReturnsFiles()
    {
        const string serverId = "srv-123";
        const string containerId = "cnt-123";
        const string agentUrl = "http://node1:5000";
        SetupActiveServer(serverId, containerId, agentUrl);

        var expectedFiles = new List<FileItemDto>
        {
            new() { Name = "server.properties", Path = "/data/server.properties", IsDirectory = false, Size = 128 },
            new() { Name = "worlds", Path = "/data/worlds", IsDirectory = true }
        };

        _httpHandlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req => req.Method == HttpMethod.Get && req.RequestUri!.ToString().Contains("/containers/cnt-123/files")),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent(JsonSerializer.Serialize(expectedFiles))
            });

        var result = await _service.ListFilesAsync(serverId, "/data");

        Assert.NotNull(result);
        Assert.Equal(2, result.TotalCount);
        Assert.Equal(2, result.Items.Count);
        var propItem = Assert.Single(result.Items, i => i.Name == "server.properties");
        Assert.Equal("server.properties", propItem.Path);
        var worldItem = Assert.Single(result.Items, i => i.Name == "worlds" && i.IsDirectory);
        Assert.Equal("worlds", worldItem.Path);
    }

    [Fact]
    public async Task ListFilesAsync_WhenInSubfolder_RelativizesPathsAgainstVolumeRoot()
    {
        const string serverId = "srv-123";
        const string containerId = "cnt-123";
        const string agentUrl = "http://node1:5000";
        SetupActiveServer(serverId, containerId, agentUrl);

        var expectedFiles = new List<FileItemDto>
        {
            new() { Name = "world1.db", Path = "/home/steam/server/worlds/world1.db", IsDirectory = false, Size = 2048 },
            new() { Name = "backup", Path = "/home/steam/server/worlds/backup", IsDirectory = true }
        };

        _httpHandlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req => req.Method == HttpMethod.Get && req.RequestUri!.ToString().Contains("/containers/cnt-123/files")),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent(JsonSerializer.Serialize(expectedFiles))
            });

        var result = await _service.ListFilesAsync(serverId, "/home/steam/server", "worlds");

        Assert.NotNull(result);
        Assert.Equal(2, result.TotalCount);
        Assert.Equal(2, result.Items.Count);
        var dbItem = Assert.Single(result.Items, i => i.Name == "world1.db");
        Assert.Equal("worlds/world1.db", dbItem.Path);
        var backupItem = Assert.Single(result.Items, i => i.Name == "backup");
        Assert.Equal("worlds/backup", backupItem.Path);
    }

    [Theory]
    [InlineData("/data", null, "/data")]
    [InlineData("/data", "", "/data")]
    [InlineData("/data", "server.properties", "/data/server.properties")]
    [InlineData("/data", "worlds/world1", "/data/worlds/world1")]
    [InlineData("/data", "/data/worlds/world1", "/data/worlds/world1")]
    [InlineData("/data", "data/worlds/world1", "/data/worlds/world1")]
    [InlineData("/data", "/data", "/data")]
    [InlineData("/home/steam/aska_server", "BepInEx", "/home/steam/aska_server/BepInEx")]
    [InlineData("/home/steam/aska_server", "home/steam/aska_server/BepInEx", "/home/steam/aska_server/BepInEx")]
    [InlineData("/home/steam/aska_server", "/home/steam/aska_server/BepInEx/core", "/home/steam/aska_server/BepInEx/core")]
    public void CombineContainerPath_HandlesVariousSubpathsCorrectly(string volumePath, string? subPath, string expected)
    {
        var result = GameServerFilesService.CombineContainerPath(volumePath, subPath);
        Assert.Equal(expected, result);
    }

    [Fact]
    public async Task ListFilesAsync_WhenServerIsNotRunning_ReturnsEmptyList()
    {
        const string serverId = "srv-stopped";
        _serverResourceMonitorMock.Setup(m => m.GetSnapshotAsync(serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ServerResourceUsage?)null);
        _nodeAgentDiscoveryMock.Setup(d => d.GetAgentForServerAsync(serverId))
            .ReturnsAsync((NodeAgentEndpoint?)null);

        var result = await _service.ListFilesAsync(serverId, "/data");

        Assert.NotNull(result);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task GetFileContentTextAsync_WhenServerIsRunning_ReturnsContent()
    {
        const string serverId = "srv-456";
        const string containerId = "cnt-456";
        const string agentUrl = "http://node1:5000";
        SetupActiveServer(serverId, containerId, agentUrl);

        _httpHandlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req => req.Method == HttpMethod.Get && req.RequestUri!.ToString().Contains("/content")),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent("motd=Welcome")
            });

        var content = await _service.GetFileContentTextAsync(serverId, "/data", "server.properties");
        Assert.Equal("motd=Welcome", content);
    }

    [Fact]
    public async Task GetFileContentTextAsync_WhenServerIsNotRunning_ThrowsInvalidOperationException()
    {
        const string serverId = "srv-stopped";
        _serverResourceMonitorMock.Setup(m => m.GetSnapshotAsync(serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ServerResourceUsage?)null);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.GetFileContentTextAsync(serverId, "/data", "server.properties"));
    }

    [Fact]
    public async Task SaveFileContentTextAsync_WhenServerIsRunning_PutsToAgent()
    {
        const string serverId = "srv-789";
        const string containerId = "cnt-789";
        const string agentUrl = "http://node1:5000";
        SetupActiveServer(serverId, containerId, agentUrl);

        _httpHandlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req => req.Method == HttpMethod.Put && req.RequestUri!.ToString().Contains("/content")),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage { StatusCode = HttpStatusCode.OK });

        await _service.SaveFileContentTextAsync(serverId, "/data", "config.yml", "test: true");
    }

    [Fact]
    public async Task CreateDirectoryAsync_WhenServerIsRunning_PostsToAgent()
    {
        const string serverId = "srv-dir";
        const string containerId = "cnt-dir";
        const string agentUrl = "http://node1:5000";
        SetupActiveServer(serverId, containerId, agentUrl);

        _httpHandlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req => req.Method == HttpMethod.Post && req.RequestUri!.ToString().Contains("/directory")),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage { StatusCode = HttpStatusCode.OK });

        await _service.CreateDirectoryAsync(serverId, "/data", "plugins");
    }

    [Fact]
    public async Task ListAndReadFiles_WhenWindowsAgentHostsServer_RoutesToWindowsAgentFilesApi()
    {
        const string serverId = "aska-01";
        var winAgent = new NodeAgentEndpoint
        {
            NodeId = "win-node",
            InternalUrl = "http://win-host:5180",
            HostType = "windows",
            IsHealthy = true
        };

        _nodeAgentDiscoveryMock.Setup(d => d.GetAgentForServerAsync(serverId))
            .ReturnsAsync(winAgent);

        _httpHandlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req =>
                    req.Method == HttpMethod.Get &&
                    req.RequestUri!.ToString().StartsWith("http://win-host:5180/api/files/servers/aska-01?subPath=", StringComparison.OrdinalIgnoreCase)),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent("[{\"name\":\"server properties.txt\",\"relativePath\":\"server properties.txt\",\"isDirectory\":false,\"sizeBytes\":128}]", System.Text.Encoding.UTF8, "application/json")
            });

        _httpHandlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req =>
                    req.Method == HttpMethod.Get &&
                    req.RequestUri!.ToString().Contains("/api/files/servers/aska-01/content?subPath=")),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent("display name = Viking Clan", System.Text.Encoding.UTF8, "text/plain")
            });

        var listResult = await _service.ListFilesAsync(serverId, "/");
        var text = await _service.GetFileContentTextAsync(serverId, "/", "server properties.txt");

        var item = Assert.Single(listResult.Items);
        Assert.Equal("server properties.txt", item.Name);
        Assert.Equal("display name = Viking Clan", text);
    }

    [Fact]
    public async Task ListFilesAsync_WhenWindowsServerHasMappedSavesVolume_PassesRootPathToWindowsAgent()
    {
        const string serverId = "aska-saves-01";
        const string expectedSaveDir = @"%USERPROFILE%\AppData\LocalLow\Sand Sailor Studio\Aska\data\server";

        var winAgent = new NodeAgentEndpoint
        {
            NodeId = "win-node",
            InternalUrl = "http://win-host:5180",
            HostType = "windows",
            IsHealthy = true
        };

        _nodeAgentDiscoveryMock.Setup(d => d.GetAgentForServerAsync(serverId))
            .ReturnsAsync(winAgent);

        _gameServerRepoMock.Setup(r => r.GetByServerIdAsync(serverId))
            .ReturnsAsync(new GameServer.API.Models.V2.GameServer
            {
                ServerId = serverId,
                Name = "ASKA Saves Test",
                Volumes =
                [
                    new GameServerVolume
                    {
                        ContainerPath = "/saves",
                        Usage = "saves",
                        MountType = WindowsServerVolumeResolver.WindowsPathMountType,
                        VolumeName = expectedSaveDir,
                        IsProvisioned = true
                    }
                ]
            });

        string? capturedUri = null;
        _httpHandlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req => req.Method == HttpMethod.Get),
                ItExpr.IsAny<CancellationToken>())
            .Callback<HttpRequestMessage, CancellationToken>((req, _) => capturedUri = req.RequestUri?.AbsoluteUri)
            .ReturnsAsync(new HttpResponseMessage
            {
                StatusCode = HttpStatusCode.OK,
                Content = new StringContent("[{\"name\":\"savegame_12345\",\"relativePath\":\"savegame_12345\",\"isDirectory\":true,\"sizeBytes\":0}]", System.Text.Encoding.UTF8, "application/json")
            });

        var listResult = await _service.ListFilesAsync(serverId, "/saves");

        Assert.NotNull(capturedUri);
        Assert.Contains("subPath=&rootPath=", capturedUri);
        Assert.Contains(Uri.EscapeDataString(expectedSaveDir), capturedUri);

        var item = Assert.Single(listResult.Items);
        Assert.Equal("savegame_12345", item.Name);
        Assert.True(item.IsDirectory);
    }
}
