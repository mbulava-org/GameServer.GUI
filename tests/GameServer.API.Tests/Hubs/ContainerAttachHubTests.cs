using DockerModels = Docker.DotNet.Models;
using GameServer.API.Hubs;
using GameServer.API.Interfaces;
using GameServer.API.Models;
using GameServer.API.Repositories.V2;
using GameServer.API.Services.V2;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace GameServer.API.Tests.Hubs;

public class ContainerAttachHubTests
{
    [Fact]
    public async Task ResolveContainerIdFromServerAsync_WhenResourceMonitorHasStartingContainer_ReturnsContainerId()
    {
        // Arrange
        var serverId = "test-srv-starting-1";
        var attachAggregator = new Mock<IContainerAttachAggregator>();
        var resourceMonitor = new Mock<IServerResourceMonitor>();

        resourceMonitor
            .Setup(r => r.GetSnapshotAsync(serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerResourceUsage
            {
                ServerId = serverId,
                StartingTasks = 1,
                RunningReplicas = 0,
                ContainerIds = ["container-starting-xyz"]
            });

        var hub = new ContainerAttachHub(
            NullLogger<ContainerAttachHub>.Instance,
            attachAggregator.Object,
            resourceMonitor.Object);

        // Act
        var resolved = await hub.ResolveContainerIdFromServerAsync(serverId, CancellationToken.None);

        // Assert
        Assert.Equal("container-starting-xyz", resolved);
    }

    [Fact]
    public async Task ResolveContainerIdFromServerAsync_WhenResourceMonitorEmpty_FallsBackToServiceOperationsStartingTask()
    {
        // Arrange
        var serverId = "test-srv-fallback-1";
        var attachAggregator = new Mock<IContainerAttachAggregator>();
        var resourceMonitor = new Mock<IServerResourceMonitor>();
        resourceMonitor
            .Setup(r => r.GetSnapshotAsync(serverId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ServerResourceUsage?)null);

        var serverRepo = new Mock<IGameServerRepository>();
        serverRepo.Setup(r => r.GetByServerIdAsync(serverId)).ReturnsAsync(new Models.V2.GameServer
        {
            Id = 1,
            ServerId = serverId,
            Name = "Fallback Server",
            ServiceName = "gameserver-fallback-1",
            Status = "Starting",
            GameTypeRevisionId = 1,
            Settings = [],
            Ports = []
        });

        var gameTypeRepo = new Mock<IGameTypeRepository>();
        gameTypeRepo.Setup(r => r.GetAllAsync(It.IsAny<bool>())).ReturnsAsync([]);
        var queryService = new GameServerQueryService(serverRepo.Object, gameTypeRepo.Object);

        var serviceOperations = new Mock<IServiceOperations>();
        serviceOperations
            .Setup(s => s.ListServicesAsync(null, "gameserver-fallback-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new DockerModels.SwarmService
                {
                    ID = "swarm-svc-fb",
                    Spec = new DockerModels.ServiceSpec { Name = "gameserver-fallback-1" }
                }
            ]);

        serviceOperations
            .Setup(s => s.ListTasksAsync(It.IsAny<DockerModels.TasksListParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new DockerModels.TaskResponse
                {
                    ID = "task-start-fallback",
                    Status = new DockerModels.TaskStatus
                    {
                        State = DockerModels.TaskState.Starting,
                        ContainerStatus = new DockerModels.ContainerStatus
                        {
                            ContainerID = "container-fallback-456"
                        }
                    }
                }
            ]);

        var hub = new ContainerAttachHub(
            NullLogger<ContainerAttachHub>.Instance,
            attachAggregator.Object,
            resourceMonitor.Object,
            nodeAgentDiscovery: null,
            serviceOperations: serviceOperations.Object,
            gameServerQueryService: queryService);

        // Act
        var resolved = await hub.ResolveContainerIdFromServerAsync(serverId, CancellationToken.None);

        // Assert
        Assert.Equal("container-fallback-456", resolved);
    }
}
