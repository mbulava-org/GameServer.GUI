using GameServer.API.Data.V2;
using GameServer.API.Interfaces;
using GameServer.API.Models;
using GameServer.API.Repositories.V2;
using GameServer.API.Services;
using GameServer.API.Services.V2;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;

namespace GameServer.API.Tests.Services.V2;

public class GameServerResourceCollectorServiceTests
{
    [Fact]
    public async Task TriggerImmediateCollectionAsync_WhenServerFound_ShouldCacheUsageAndBufferForDatabase()
    {
        var services = new ServiceCollection();
        var mockMonitor = new Mock<IServerResourceMonitor>();
        var mockRepo = new Mock<IGameServerResourceUtilizationRepository>();
        var readinessGate = new DatabaseReadinessGate();
        readinessGate.MarkReady();

        var testUsage = new ServerResourceUsage
        {
            ServerId = "srv-101",
            Timestamp = DateTime.UtcNow,
            RealTimeStats = new ContainerStats
            {
                CpuUsagePercent = 45.5,
                MemoryUsageBytes = 1024 * 1024 * 512,
                MemoryLimitBytes = 1024 * 1024 * 1024,
                MemoryUsagePercent = 50.0,
                NetworkRxBytes = 1000,
                NetworkTxBytes = 2000,
                BlockReadBytes = 3000,
                BlockWriteBytes = 4000
            },
            DesiredReplicas = 1,
            RunningReplicas = 1
        };

        mockMonitor
            .Setup(m => m.GetSnapshotAsync("srv-101", It.IsAny<CancellationToken>()))
            .ReturnsAsync(testUsage);

        services.AddScoped(_ => mockMonitor.Object);
        services.AddScoped(_ => mockRepo.Object);
        var serviceProvider = services.BuildServiceProvider();

        var collector = new GameServerResourceCollectorService(
            serviceProvider,
            readinessGate,
            Mock.Of<IGameServerReadinessWatcherService>(),
            Mock.Of<ILogger<GameServerResourceCollectorService>>());

        await collector.TriggerImmediateCollectionAsync("srv-101");

        var cached = collector.GetCachedUsage("srv-101");
        Assert.NotNull(cached);
        Assert.Equal("srv-101", cached!.ServerId);
        Assert.Equal(45.5, cached.CpuUsagePercent);

        // Now trigger flush
        List<GameServerResourceUtilizationEntity>? savedRecords = null;
        mockRepo
            .Setup(r => r.BatchInsertAsync(It.IsAny<IEnumerable<GameServerResourceUtilizationEntity>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<GameServerResourceUtilizationEntity>, CancellationToken>((recs, _) =>
            {
                savedRecords = recs.ToList();
            })
            .Returns(Task.CompletedTask);

        await collector.FlushAsync();

        Assert.NotNull(savedRecords);
        Assert.Single(savedRecords!);
        Assert.Equal("srv-101", savedRecords![0].ServerId);
        Assert.Equal(45.5, savedRecords![0].CpuUsagePercent);
    }

    [Fact]
    public async Task StopAsync_WhenBufferContainsRecords_ShouldFlushToDatabaseBeforeCompleting()
    {
        var services = new ServiceCollection();
        var mockMonitor = new Mock<IServerResourceMonitor>();
        var mockRepo = new Mock<IGameServerResourceUtilizationRepository>();
        var readinessGate = new DatabaseReadinessGate();
        readinessGate.MarkReady();

        mockMonitor
            .Setup(m => m.GetSnapshotAsync("srv-shutdown", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerResourceUsage
            {
                ServerId = "srv-shutdown",
                Timestamp = DateTime.UtcNow,
                RealTimeStats = new ContainerStats { CpuUsagePercent = 20.0 },
                DesiredReplicas = 1,
                RunningReplicas = 1
            });

        var flushed = false;
        mockRepo
            .Setup(r => r.BatchInsertAsync(It.IsAny<IEnumerable<GameServerResourceUtilizationEntity>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<GameServerResourceUtilizationEntity>, CancellationToken>((recs, _) =>
            {
                if (recs.Any(r => r.ServerId == "srv-shutdown"))
                {
                    flushed = true;
                }
            })
            .Returns(Task.CompletedTask);

        services.AddScoped(_ => mockMonitor.Object);
        services.AddScoped(_ => mockRepo.Object);
        var serviceProvider = services.BuildServiceProvider();

        var collector = new GameServerResourceCollectorService(
            serviceProvider,
            readinessGate,
            Mock.Of<IGameServerReadinessWatcherService>(),
            Mock.Of<ILogger<GameServerResourceCollectorService>>());

        await collector.TriggerImmediateCollectionAsync("srv-shutdown");

        // Stop the service
        await collector.StopAsync(CancellationToken.None);

        Assert.True(flushed, "StopAsync should have flushed the remaining buffered metrics to the repository.");
    }

    [Fact]
    public async Task TriggerImmediateCollectionAsync_WhenServerIsStopped_ShouldCacheUsageButNotBufferForDatabase()
    {
        var services = new ServiceCollection();
        var mockMonitor = new Mock<IServerResourceMonitor>();
        var mockRepo = new Mock<IGameServerResourceUtilizationRepository>();
        var readinessGate = new DatabaseReadinessGate();
        readinessGate.MarkReady();

        var stoppedUsage = new ServerResourceUsage
        {
            ServerId = "srv-stopped",
            Timestamp = DateTime.UtcNow,
            RealTimeStats = null,
            DesiredReplicas = 0,
            RunningReplicas = 0
        };

        mockMonitor
            .Setup(m => m.GetSnapshotAsync("srv-stopped", It.IsAny<CancellationToken>()))
            .ReturnsAsync(stoppedUsage);

        services.AddScoped(_ => mockMonitor.Object);
        services.AddScoped(_ => mockRepo.Object);
        var serviceProvider = services.BuildServiceProvider();

        var collector = new GameServerResourceCollectorService(
            serviceProvider,
            readinessGate,
            Mock.Of<IGameServerReadinessWatcherService>(),
            Mock.Of<ILogger<GameServerResourceCollectorService>>());

        await collector.TriggerImmediateCollectionAsync("srv-stopped");

        var cached = collector.GetCachedUsage("srv-stopped");
        Assert.NotNull(cached);
        Assert.Equal("srv-stopped", cached!.ServerId);
        Assert.Equal(0, cached.RunningReplicas);

        var batchCalled = false;
        mockRepo
            .Setup(r => r.BatchInsertAsync(It.IsAny<IEnumerable<GameServerResourceUtilizationEntity>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<GameServerResourceUtilizationEntity>, CancellationToken>((recs, _) =>
            {
                if (recs.Any())
                {
                    batchCalled = true;
                }
            })
            .Returns(Task.CompletedTask);

        await collector.FlushAsync();

        Assert.False(batchCalled, "Stopped servers without active container stats should not be saved to the database.");
    }

    [Fact]
    public async Task TriggerImmediateCollectionAsync_WhenNoRealTimeStats_ShouldNotBufferForDatabase()
    {
        var services = new ServiceCollection();
        var mockMonitor = new Mock<IServerResourceMonitor>();
        var mockRepo = new Mock<IGameServerResourceUtilizationRepository>();
        var readinessGate = new DatabaseReadinessGate();
        readinessGate.MarkReady();

        var emptyMetricsUsage = new ServerResourceUsage
        {
            ServerId = "srv-no-stats",
            Timestamp = DateTime.UtcNow,
            RealTimeStats = null,
            DesiredReplicas = 1,
            RunningReplicas = 1
        };

        mockMonitor
            .Setup(m => m.GetSnapshotAsync("srv-no-stats", It.IsAny<CancellationToken>()))
            .ReturnsAsync(emptyMetricsUsage);

        services.AddScoped(_ => mockMonitor.Object);
        services.AddScoped(_ => mockRepo.Object);
        var serviceProvider = services.BuildServiceProvider();

        var collector = new GameServerResourceCollectorService(
            serviceProvider,
            readinessGate,
            Mock.Of<IGameServerReadinessWatcherService>(),
            Mock.Of<ILogger<GameServerResourceCollectorService>>());

        await collector.TriggerImmediateCollectionAsync("srv-no-stats");

        var batchCalled = false;
        mockRepo
            .Setup(r => r.BatchInsertAsync(It.IsAny<IEnumerable<GameServerResourceUtilizationEntity>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<GameServerResourceUtilizationEntity>, CancellationToken>((recs, _) =>
            {
                if (recs.Any())
                {
                    batchCalled = true;
                }
            })
            .Returns(Task.CompletedTask);

        await collector.FlushAsync();

        Assert.False(batchCalled, "Server without real-time stats should not be saved to the database.");
    }

    [Fact]
    public async Task TriggerImmediateCollectionAsync_WhenRestartLoopDetectedBeforeAvailable_ShouldRemoveServiceAndMarkInitializationError()
    {
        var services = new ServiceCollection();
        var mockMonitor = new Mock<IServerResourceMonitor>();
        var mockServerRepo = new Mock<IGameServerRepository>();
        var mockDeployment = new Mock<IGameServerDeploymentService>();
        var mockReadiness = new Mock<IGameServerReadinessWatcherService>();
        var readinessGate = new DatabaseReadinessGate();
        readinessGate.MarkReady();

        var server = new GameServer.API.Models.V2.GameServer
        {
            Id = 1,
            ServerId = "srv-loop",
            ServiceName = "gameserver-srv-loop",
            Status = "Starting"
        };

        mockServerRepo.Setup(r => r.GetByServerIdAsync("srv-loop")).ReturnsAsync(server);
        mockReadiness.Setup(r => r.IsServerReady("srv-loop")).Returns(false);

        mockMonitor
            .Setup(m => m.GetSnapshotAsync("srv-loop", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerResourceUsage
            {
                ServerId = "srv-loop",
                ServiceId = "svc-loop",
                Timestamp = DateTime.UtcNow,
                DesiredReplicas = 1,
                RunningReplicas = 0,
                StartingTasks = 1,
                RecentRestartTaskCount = GameServerResourceCollectorService.RestartLoopThreshold
            });

        services.AddScoped(_ => mockMonitor.Object);
        services.AddScoped(_ => mockServerRepo.Object);
        services.AddScoped(_ => mockDeployment.Object);
        var serviceProvider = services.BuildServiceProvider();

        var collector = new GameServerResourceCollectorService(
            serviceProvider,
            readinessGate,
            mockReadiness.Object,
            Mock.Of<ILogger<GameServerResourceCollectorService>>());

        await collector.TriggerImmediateCollectionAsync("srv-loop");

        mockDeployment.Verify(d => d.RemoveAsync("srv-loop", It.IsAny<CancellationToken>()), Times.Once);
        mockReadiness.Verify(r => r.ResetReadiness("srv-loop"), Times.Once);
        mockServerRepo.Verify(r => r.UpdateStatusAsync("srv-loop", GameServerResourceCollectorService.InitializationErrorStatus), Times.Once);
        Assert.Null(collector.GetCachedUsage("srv-loop"));
    }

    [Fact]
    public async Task TriggerImmediateCollectionAsync_WhenServerIsAlreadyAvailable_ShouldNotTerminateOnRestartCount()
    {
        var services = new ServiceCollection();
        var mockMonitor = new Mock<IServerResourceMonitor>();
        var mockServerRepo = new Mock<IGameServerRepository>();
        var mockDeployment = new Mock<IGameServerDeploymentService>();
        var mockReadiness = new Mock<IGameServerReadinessWatcherService>();
        var readinessGate = new DatabaseReadinessGate();
        readinessGate.MarkReady();

        var server = new GameServer.API.Models.V2.GameServer
        {
            Id = 2,
            ServerId = "srv-avail",
            ServiceName = "gameserver-srv-avail",
            Status = "Available"
        };

        mockServerRepo.Setup(r => r.GetByServerIdAsync("srv-avail")).ReturnsAsync(server);
        mockReadiness.Setup(r => r.IsServerReady("srv-avail")).Returns(true);

        mockMonitor
            .Setup(m => m.GetSnapshotAsync("srv-avail", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerResourceUsage
            {
                ServerId = "srv-avail",
                ServiceId = "svc-avail",
                Timestamp = DateTime.UtcNow,
                DesiredReplicas = 1,
                RunningReplicas = 1,
                RecentRestartTaskCount = 4
            });

        services.AddScoped(_ => mockMonitor.Object);
        services.AddScoped(_ => mockServerRepo.Object);
        services.AddScoped(_ => mockDeployment.Object);
        var serviceProvider = services.BuildServiceProvider();

        var collector = new GameServerResourceCollectorService(
            serviceProvider,
            readinessGate,
            mockReadiness.Object,
            Mock.Of<ILogger<GameServerResourceCollectorService>>());

        await collector.TriggerImmediateCollectionAsync("srv-avail");

        mockDeployment.Verify(d => d.RemoveAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        mockServerRepo.Verify(r => r.UpdateStatusAsync(It.IsAny<string>(), GameServerResourceCollectorService.InitializationErrorStatus), Times.Never);
    }

    [Fact]
    public async Task TriggerImmediateCollectionAsync_WhenRemoveAsyncThrows_ShouldNotMarkInitializationError()
    {
        var services = new ServiceCollection();
        var mockMonitor = new Mock<IServerResourceMonitor>();
        var mockServerRepo = new Mock<IGameServerRepository>();
        var mockDeployment = new Mock<IGameServerDeploymentService>();
        var mockReadiness = new Mock<IGameServerReadinessWatcherService>();
        var readinessGate = new DatabaseReadinessGate();
        readinessGate.MarkReady();

        var server = new GameServer.API.Models.V2.GameServer
        {
            Id = 3,
            ServerId = "srv-err",
            ServiceName = "gameserver-srv-err",
            Status = "Starting"
        };

        mockServerRepo.Setup(r => r.GetByServerIdAsync("srv-err")).ReturnsAsync(server);
        mockReadiness.Setup(r => r.IsServerReady("srv-err")).Returns(false);
        mockDeployment
            .Setup(d => d.RemoveAsync("srv-err", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Swarm temporarily unreachable"));

        mockMonitor
            .Setup(m => m.GetSnapshotAsync("srv-err", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerResourceUsage
            {
                ServerId = "srv-err",
                ServiceId = "svc-err",
                Timestamp = DateTime.UtcNow,
                DesiredReplicas = 1,
                RunningReplicas = 0,
                StartingTasks = 1,
                RecentRestartTaskCount = GameServerResourceCollectorService.RestartLoopThreshold
            });

        services.AddScoped(_ => mockMonitor.Object);
        services.AddScoped(_ => mockServerRepo.Object);
        services.AddScoped(_ => mockDeployment.Object);
        var serviceProvider = services.BuildServiceProvider();

        var collector = new GameServerResourceCollectorService(
            serviceProvider,
            readinessGate,
            mockReadiness.Object,
            Mock.Of<ILogger<GameServerResourceCollectorService>>());

        await collector.TriggerImmediateCollectionAsync("srv-err");

        mockDeployment.Verify(d => d.RemoveAsync("srv-err", It.IsAny<CancellationToken>()), Times.Once);
        mockServerRepo.Verify(r => r.UpdateStatusAsync("srv-err", GameServerResourceCollectorService.InitializationErrorStatus), Times.Never);
    }

    [Fact]
    public async Task TriggerImmediateCollectionAsync_WhenAlreadyInitializationError_ShouldPreserveStatus()
    {
        var services = new ServiceCollection();
        var mockMonitor = new Mock<IServerResourceMonitor>();
        var mockServerRepo = new Mock<IGameServerRepository>();
        var mockDeployment = new Mock<IGameServerDeploymentService>();
        var mockReadiness = new Mock<IGameServerReadinessWatcherService>();
        var readinessGate = new DatabaseReadinessGate();
        readinessGate.MarkReady();

        var server = new GameServer.API.Models.V2.GameServer
        {
            Id = 4,
            ServerId = "srv-init-err",
            ServiceName = "gameserver-srv-init-err",
            Status = GameServerResourceCollectorService.InitializationErrorStatus
        };

        mockServerRepo.Setup(r => r.GetByServerIdAsync("srv-init-err")).ReturnsAsync(server);
        mockMonitor
            .Setup(m => m.GetSnapshotAsync("srv-init-err", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerResourceUsage
            {
                ServerId = "srv-init-err",
                ServiceId = "svc-init-err",
                Timestamp = DateTime.UtcNow,
                DesiredReplicas = 0,
                RunningReplicas = 0
            });

        services.AddScoped(_ => mockMonitor.Object);
        services.AddScoped(_ => mockServerRepo.Object);
        services.AddScoped(_ => mockDeployment.Object);
        var serviceProvider = services.BuildServiceProvider();

        var collector = new GameServerResourceCollectorService(
            serviceProvider,
            readinessGate,
            mockReadiness.Object,
            Mock.Of<ILogger<GameServerResourceCollectorService>>());

        await collector.TriggerImmediateCollectionAsync("srv-init-err");

        mockServerRepo.Verify(r => r.UpdateStatusAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        Assert.Null(collector.GetCachedUsage("srv-init-err"));
    }
}
