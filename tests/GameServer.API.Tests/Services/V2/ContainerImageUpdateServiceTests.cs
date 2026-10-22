using GameServer.API.Configurations;
using GameServer.API.Dtos.V2;
using GameServer.API.Interfaces;
using GameServer.API.Models.V2;
using GameServer.API.Repositories.V2;
using GameServer.API.Services.V2;
using GameServer.API.Services.V2.MountTypeHandlers;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using GameServerModel = GameServer.API.Models.V2.GameServer;
using GameTypeModel = GameServer.API.Models.V2.GameType;
using GameTypeRevisionModel = GameServer.API.Models.V2.GameTypeRevision;

namespace GameServer.API.Tests.Services.V2;

public sealed class ContainerImageUpdateServiceTests
{
    private readonly Mock<IGameServerRepository> _serverRepoMock = new();
    private readonly Mock<IGameTypeRepository> _gameTypeRepoMock = new();
    private readonly Mock<IDockerRegistryService> _registryServiceMock = new();
    private readonly Mock<IServiceOperations> _serviceOperationsMock = new();
    private readonly Mock<IVolumeSetupResolver> _volumeSetupResolverMock = new();
    private readonly Mock<IMountTypeHandlerFactory> _mountTypeHandlerFactoryMock = new();

    private ContainerImageUpdateService CreateService()
    {
        var gameType = new GameTypeModel
        {
            Id = 1,
            Key = "valheim",
            DisplayName = "Valheim",
            Revisions =
            [
                new GameTypeRevisionModel
                {
                    Id = 10,
                    VersionTag = "latest",
                    ImageReference = "lloesche/valheim-server",
                    ImageDigest = "sha256:1111111111111111111111111111111111111111111111111111111111111111"
                }
            ]
        };

        _gameTypeRepoMock.Setup(g => g.GetAllAsync(true))
            .ReturnsAsync([gameType]);

        _serviceOperationsMock.Setup(s => s.ListServicesAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var mountTypeConfigRepo = Mock.Of<IMountTypeConfigRepository>();
        var validationService = new GameServerValidationService(
            _gameTypeRepoMock.Object,
            _serviceOperationsMock.Object,
            new PortAllocation(),
            _volumeSetupResolverMock.Object,
            mountTypeConfigRepo);

        var specBuilder = new GameServerSpecBuilder(new NetworkOptions());

        var deploymentService = new GameServerDeploymentService(
            _serverRepoMock.Object,
            _gameTypeRepoMock.Object,
            _volumeSetupResolverMock.Object,
            _mountTypeHandlerFactoryMock.Object,
            _serviceOperationsMock.Object,
            validationService,
            specBuilder,
            NullLogger<GameServerDeploymentService>.Instance);

        var queryService = new GameServerQueryService(
            _serverRepoMock.Object,
            _gameTypeRepoMock.Object);

        return new ContainerImageUpdateService(
            _serverRepoMock.Object,
            _gameTypeRepoMock.Object,
            _registryServiceMock.Object,
            deploymentService,
            queryService,
            NullLogger<ContainerImageUpdateService>.Instance);
    }

    [Fact]
    public async Task CheckImageUpdateAsync_WhenRemoteDigestDiffersFromCurrent_ShouldReturnUpdateAvailable()
    {
        // Arrange
        var server = new GameServerModel
        {
            ServerId = "srv-valheim",
            Name = "Valheim Server",
            GameTypeRevisionId = 10,
            ServiceName = "gameserver-srv-valheim",
            Status = "Running"
        };

        _serverRepoMock.Setup(r => r.GetByServerIdAsync("srv-valheim"))
            .ReturnsAsync(server);

        // Current digest in revision is sha256:1111...
        // Remote digest from registry is sha256:2222... (new release)
        _registryServiceMock.Setup(r => r.GetRemoteDigestAsync("lloesche/valheim-server", "latest", It.IsAny<CancellationToken>()))
            .ReturnsAsync("sha256:2222222222222222222222222222222222222222222222222222222222222222");

        var service = CreateService();

        // Act
        var result = await service.CheckImageUpdateAsync("srv-valheim");

        // Assert
        Assert.NotNull(result);
        Assert.True(result.IsUpdateAvailable);
        Assert.Equal("sha256:1111111111111111111111111111111111111111111111111111111111111111", result.CurrentDigest);
        Assert.Equal("sha256:2222222222222222222222222222222222222222222222222222222222222222", result.LatestDigest);
    }

    [Fact]
    public async Task CheckImageUpdateAsync_WhenRemoteDigestMatchesCurrent_ShouldReturnNoUpdate()
    {
        // Arrange
        var server = new GameServerModel
        {
            ServerId = "srv-valheim",
            Name = "Valheim Server",
            GameTypeRevisionId = 10,
            ServiceName = "gameserver-srv-valheim",
            Status = "Running"
        };

        _serverRepoMock.Setup(r => r.GetByServerIdAsync("srv-valheim"))
            .ReturnsAsync(server);

        // Remote digest matches current
        _registryServiceMock.Setup(r => r.GetRemoteDigestAsync("lloesche/valheim-server", "latest", It.IsAny<CancellationToken>()))
            .ReturnsAsync("sha256:1111111111111111111111111111111111111111111111111111111111111111");

        var service = CreateService();

        // Act
        var result = await service.CheckImageUpdateAsync("srv-valheim");

        // Assert
        Assert.NotNull(result);
        Assert.False(result.IsUpdateAvailable);
        Assert.Equal(result.CurrentDigest, result.LatestDigest);
    }

    [Fact]
    public async Task UpdateContainerImageAsync_WhenCalled_UpdatesDigestAndRedeploys()
    {
        // Arrange
        var service = CreateService();

        var server = new GameServerModel
        {
            ServerId = "srv-valheim",
            Name = "Valheim Server",
            GameTypeRevisionId = 10,
            ServiceName = "gameserver-srv-valheim",
            Status = "Running"
        };

        _serverRepoMock.Setup(r => r.GetByServerIdAsync("srv-valheim"))
            .ReturnsAsync(server);
        _serverRepoMock.Setup(r => r.UpdateAsync(It.IsAny<GameServerModel>()))
            .ReturnsAsync((GameServerModel s) => s);

        _serviceOperationsMock.Setup(s => s.ListServicesAsync(It.IsAny<string?>(), "gameserver-srv-valheim", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new global::Docker.DotNet.Models.SwarmService
            {
                Spec = new global::Docker.DotNet.Models.ServiceSpec
                {
                    Name = "gameserver-srv-valheim",
                    TaskTemplate = new global::Docker.DotNet.Models.TaskSpec
                    {
                        ContainerSpec = new global::Docker.DotNet.Models.ContainerSpec
                        {
                            Image = "lloesche/valheim-server:latest"
                        }
                    }
                }
            }]);

        _serviceOperationsMock.Setup(s => s.UpdateServiceAsync("gameserver-srv-valheim", It.IsAny<global::Docker.DotNet.Models.ServiceUpdateParameters>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _volumeSetupResolverMock.Setup(v => v.ResolveForUpdateAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<IReadOnlyList<GameTypeVolume>>(),
                It.IsAny<IReadOnlyList<GameServerVolume>>(),
                It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<IReadOnlyDictionary<string, string?>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        _volumeSetupResolverMock.Setup(v => v.ResolveForCreateAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<IReadOnlyList<GameTypeVolume>>(),
                It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<IReadOnlyDictionary<string, string?>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        _registryServiceMock.Setup(r => r.GetRemoteDigestAsync("lloesche/valheim-server", "latest", It.IsAny<CancellationToken>()))
            .ReturnsAsync("sha256:2222222222222222222222222222222222222222222222222222222222222222");

        _gameTypeRepoMock.Setup(g => g.UpdateRevisionAsync(It.IsAny<string>(), It.IsAny<GameTypeRevisionModel>()))
            .ReturnsAsync((string key, GameTypeRevisionModel rev) => rev);

        // Act
        var result = await service.UpdateContainerImageAsync("srv-valheim");

        // Assert
        Assert.NotNull(result);
        Assert.Equal("srv-valheim", result.ServerId);

        // Verify that UpdateServiceAsync was invoked with force update
        _serviceOperationsMock.Verify(s => s.UpdateServiceAsync(
            "gameserver-srv-valheim",
            It.Is<global::Docker.DotNet.Models.ServiceUpdateParameters>(p => p.Service.TaskTemplate != null && p.Service.TaskTemplate.ForceUpdate > 0),
            It.IsAny<CancellationToken>()), Times.Once);

        // Verify that the revision digest was updated in repo
        _gameTypeRepoMock.Verify(g => g.UpdateRevisionAsync(
            "valheim",
            It.Is<GameTypeRevisionModel>(r => r.ImageDigest == "sha256:2222222222222222222222222222222222222222222222222222222222222222")), Times.Once);

        // Verify cache now shows update is not available
        var cached = service.GetCachedUpdateStatus("srv-valheim");
        Assert.NotNull(cached);
        Assert.False(cached.IsUpdateAvailable);
        Assert.Equal("sha256:2222222222222222222222222222222222222222222222222222222222222222", cached.CurrentDigest);
    }

    [Fact]
    public async Task UpdateContainerImageAsync_WhenServerNotFound_ThrowsKeyNotFoundException()
    {
        // Arrange
        _serverRepoMock.Setup(r => r.GetByServerIdAsync("non-existent"))
            .ReturnsAsync((GameServerModel?)null);

        var service = CreateService();

        // Act & Assert
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.UpdateContainerImageAsync("non-existent"));
    }
}
