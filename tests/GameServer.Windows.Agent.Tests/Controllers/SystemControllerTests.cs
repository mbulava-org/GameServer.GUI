using GameServer.Windows.Agent.Controllers;
using GameServer.Windows.Agent.Interfaces;
using GameServer.Windows.Agent.Models;
using GameServer.Windows.Agent.Services;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace GameServer.Windows.Agent.Tests.Controllers;

public sealed class SystemControllerTests
{
    [Fact]
    public void CalculateSystemCpuPercent_ComputesAccurateBusyPercentage()
    {
        // Kernel includes idle on Windows:
        // kernelDelta = 700, userDelta = 300 => totalDelta = 1000
        // idleDelta = 650 => busyDelta = 350 => 35.0%
        var cpu = WindowsResourceMonitor.CalculateSystemCpuPercent(
            prevIdle: 1000,
            prevKernel: 2000,
            prevUser: 500,
            currIdle: 1650,
            currKernel: 2700,
            currUser: 800);

        Assert.Equal(35.0, cpu);
    }

    [Fact]
    public void CalculateSystemCpuPercent_WhenZeroDelta_ReturnsZero()
    {
        var cpu = WindowsResourceMonitor.CalculateSystemCpuPercent(100, 200, 300, 100, 200, 300);
        Assert.Equal(0.0, cpu);
    }

    [Fact]
    public void GetMetrics_ReturnsUnifiedHostAndManagedServerMetrics()
    {
        var resourceMonitor = new Mock<IWindowsResourceMonitor>();
        resourceMonitor.Setup(m => m.GetHostSnapshot()).Returns(new HostResourceSnapshot
        {
            HostName = "WIN-GAME-01",
            OsDescription = "Microsoft Windows Server 2022",
            Architecture = "X64",
            AgentVersion = "0.0.1.0",
            ProcessorCount = 12,
            TotalMemoryBytes = 32L * 1024 * 1024 * 1024,
            FreeMemoryBytes = 12L * 1024 * 1024 * 1024,
            HostCpuPercent = 27.5,
            UptimeSeconds = 42000,
            Drives =
            [
                new DriveResourceSnapshot
                {
                    Name = "C:\\",
                    VolumeLabel = "System",
                    FileSystem = "NTFS",
                    TotalBytes = 500L * 1024 * 1024 * 1024,
                    AvailableFreeBytes = 200L * 1024 * 1024 * 1024
                }
            ]
        });

        var processManager = new Mock<IGameProcessManager>();
        processManager.Setup(p => p.GetAllServers()).Returns(
        [
            new GameServerProcessInfo { ServerId = "srv-aska-1", Status = ServerProcessStatus.Running },
            new GameServerProcessInfo { ServerId = "srv-valheim-1", Status = ServerProcessStatus.Stopped }
        ]);

        var controller = new SystemController(resourceMonitor.Object, processManager.Object);
        var result = controller.GetMetrics();

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var payload = Assert.IsType<WindowsSystemMetricsResponse>(ok.Value);

        Assert.Equal("WIN-GAME-01", payload.HostName);
        Assert.Equal("Microsoft Windows Server 2022", payload.OsDescription);
        Assert.Equal(12, payload.ProcessorCount);
        Assert.Equal(27.5, payload.CpuUsagePercent);
        Assert.Equal(20L * 1024 * 1024 * 1024, payload.UsedMemoryBytes);
        Assert.Equal(62.5, payload.MemoryUsagePercent);
        Assert.Equal(1, payload.RunningManagedServers);
        Assert.Equal(2, payload.TotalManagedServers);
        var drive = Assert.Single(payload.Drives);
        Assert.Equal("C:\\", drive.Name);
        Assert.Equal(60.0, drive.UsedPercent);
    }
}
