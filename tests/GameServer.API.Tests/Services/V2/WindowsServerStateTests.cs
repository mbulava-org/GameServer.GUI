using GameServer.API.Interfaces;
using GameServer.API.Models;
using GameServer.API.Models.V2;
using GameServer.API.Repositories.V2;
using GameServer.API.Services.V2;
using Moq;
using Xunit;
using GameServerModel = GameServer.API.Models.V2.GameServer;

namespace GameServer.API.Tests.Services.V2;

public class WindowsServerStateTests
{
    [Fact]
    public void ParseWindowsStatsSnapshot_WhenIsRunningFalse_ReturnsStoppedWithZeroReplicas()
    {
        const string json = """
        {
            "serverId": "win-srv-1",
            "processId": null,
            "status": "Stopped",
            "isRunning": false,
            "cpuPercent": 0,
            "memoryWorkingSetBytes": 0,
            "processCount": 0,
            "threadCount": 0
        }
        """;

        var usage = ServerResourceMonitor.ParseWindowsStatsSnapshot("win-srv-1", json);

        Assert.Equal("Stopped", usage.ServiceStatus);
        Assert.Equal(0, usage.DesiredReplicas);
        Assert.Equal(0, usage.RunningReplicas);
        Assert.Null(usage.RealTimeStats);
        Assert.False(usage.HasRealTimeStats);
    }

    [Fact]
    public void ParseWindowsStatsSnapshot_WhenLegacyPayloadHasNoProcess_ReturnsStopped()
    {
        const string json = """
        {
            "serverId": "win-srv-1",
            "processId": null,
            "cpuPercent": 0,
            "memoryWorkingSetBytes": 0,
            "processCount": 0,
            "threadCount": 0
        }
        """;

        var usage = ServerResourceMonitor.ParseWindowsStatsSnapshot("win-srv-1", json);

        Assert.Equal("Stopped", usage.ServiceStatus);
        Assert.Equal(0, usage.DesiredReplicas);
        Assert.Equal(0, usage.RunningReplicas);
        Assert.Null(usage.RealTimeStats);
    }

    [Fact]
    public void ParseWindowsStatsSnapshot_WhenIsRunningTrue_ReturnsRunningWithRealTimeStats()
    {
        const string json = """
        {
            "serverId": "win-srv-1",
            "processId": 4321,
            "status": "Running",
            "isRunning": true,
            "cpuPercent": 12.5,
            "memoryWorkingSetBytes": 536870912,
            "blockReadBytes": 1024,
            "blockWriteBytes": 2048,
            "networkRxBytes": 4096,
            "networkTxBytes": 8192,
            "processCount": 2,
            "threadCount": 24
        }
        """;

        var usage = ServerResourceMonitor.ParseWindowsStatsSnapshot("win-srv-1", json);

        Assert.Equal("Running", usage.ServiceStatus);
        Assert.Equal(1, usage.DesiredReplicas);
        Assert.Equal(1, usage.RunningReplicas);
        Assert.True(usage.HasRealTimeStats);
        Assert.Equal(12.5, usage.CpuUsagePercent);
        Assert.Equal(536870912, usage.MemoryUsageBytes);
        Assert.Equal(1024, usage.RealTimeStats!.BlockReadBytes);
        Assert.Equal(2048, usage.RealTimeStats!.BlockWriteBytes);
        Assert.Equal(4096, usage.RealTimeStats!.NetworkRxBytes);
        Assert.Equal(8192, usage.RealTimeStats!.NetworkTxBytes);
    }

    [Fact]
    public async Task GameServerQueryService_WhenServerStopped_DoesNotReturnStaleAvailableStatus()
    {
        var serverRepo = new Mock<IGameServerRepository>();
        serverRepo.Setup(r => r.GetByServerIdAsync("win-srv-1"))
            .ReturnsAsync(new GameServerModel
            {
                Id = 1,
                ServerId = "win-srv-1",
                Name = "ASKA Windows",
                Status = "Stopped",
                GameTypeRevisionId = 10
            });

        var gameTypeRepo = new Mock<IGameTypeRepository>();
        gameTypeRepo.Setup(r => r.GetAllAsync(true))
            .ReturnsAsync([
                new GameType
                {
                    Id = 1,
                    Key = "aska-window",
                    DisplayName = "ASKA (Windows)",
                    Type = "windows",
                    Revisions = [new GameTypeRevision { Id = 10, VersionTag = "1.0" }]
                }
            ]);

        var readinessWatcher = new Mock<IGameServerReadinessWatcherService>();
        readinessWatcher.Setup(w => w.IsServerReady("win-srv-1")).Returns(true);

        var collector = new Mock<IGameServerResourceCollector>();
        collector.Setup(c => c.GetCachedUsage("win-srv-1")).Returns((ServerResourceUsage?)null);

        var queryService = new GameServerQueryService(
            serverRepo.Object,
            gameTypeRepo.Object,
            collector.Object,
            readinessWatcher.Object);

        var detail = await queryService.GetByServerIdAsync("win-srv-1");

        Assert.NotNull(detail);
        Assert.Equal("Stopped", detail!.Status);
    }
}
