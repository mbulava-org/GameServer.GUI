using Docker.DotNet;
using Docker.DotNet.Models;
using GameServer.Docker.Agent.Controllers;
using GameServer.Docker.Agent.Interfaces;
using GameServer.Docker.Agent.Models;
using GameServer.Docker.Agent.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;

namespace GameServer.Docker.Agent.Tests.Services;

public sealed class HostSystemMetricsServiceTests
{
    [Fact]
    public void TryParseProcStatCpu_AndCalculateCpuPercent_ComputesAccurateDelta()
    {
        const string sample1 = """
            cpu  1000 100 400 8000 500 0 0 0 0 0
            cpu0 500 50 200 4000 250 0 0 0 0 0
            """;
        const string sample2 = """
            cpu  1300 100 500 8500 600 0 0 0 0 0
            cpu0 650 50 250 4250 300 0 0 0 0 0
            """;

        Assert.True(HostSystemMetricsService.TryParseProcStatCpu(sample1, out var first));
        Assert.True(HostSystemMetricsService.TryParseProcStatCpu(sample2, out var second));

        // Total delta = 300 + 0 + 100 + 500 + 100 = 1000, Idle+IOWait delta = 500 + 100 = 600, Busy = 400 => 40.0%
        var cpuPercent = HostSystemMetricsService.CalculateCpuPercent(first, second);
        Assert.Equal(40.0, cpuPercent);
    }

    [Fact]
    public void TryParseProcMemInfo_PrefersMemAvailable_AndFallsBackWhenMissing()
    {
        const string withAvailable = """
            MemTotal:       16384000 kB
            MemFree:         2048000 kB
            MemAvailable:    6144000 kB
            Buffers:          512000 kB
            Cached:          3072000 kB
            """;

        Assert.True(HostSystemMetricsService.TryParseProcMemInfo(withAvailable, out var total, out var avail));
        Assert.Equal(16384000L * 1024L, total);
        Assert.Equal(6144000L * 1024L, avail);

        const string legacyWithoutAvailable = """
            MemTotal:       8192000 kB
            MemFree:        1024000 kB
            Buffers:         256000 kB
            Cached:         2048000 kB
            """;

        Assert.True(HostSystemMetricsService.TryParseProcMemInfo(legacyWithoutAvailable, out var legacyTotal, out var legacyAvail));
        Assert.Equal(8192000L * 1024L, legacyTotal);
        Assert.Equal((1024000L + 256000L + 2048000L) * 1024L, legacyAvail);
    }

    [Fact]
    public void TryParseProcLoadAvg_AndUptime_ParseExpectedValues()
    {
        Assert.True(HostSystemMetricsService.TryParseProcLoadAvg("1.42 1.18 0.95 2/410 9123", out var l1, out var l5, out var l15));
        Assert.Equal(1.42, l1);
        Assert.Equal(1.18, l5);
        Assert.Equal(0.95, l15);

        Assert.True(HostSystemMetricsService.TryParseProcUptime("86400.75 345600.12", out var uptime));
        Assert.Equal(86400L, uptime);
    }

    [Fact]
    public async Task GetMetricsAsync_CombinesProcFsAndDockerSystemInfo()
    {
        var tempProcDir = Path.Combine(Path.GetTempPath(), $"proc-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempProcDir);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(tempProcDir, "stat"), "cpu  1000 0 200 8800 0 0 0 0 0 0\n");
            await File.WriteAllTextAsync(Path.Combine(tempProcDir, "meminfo"),
                "MemTotal: 10000000 kB\nMemAvailable: 4000000 kB\n");
            await File.WriteAllTextAsync(Path.Combine(tempProcDir, "loadavg"), "0.50 0.75 1.00 1/200 1234\n");
            await File.WriteAllTextAsync(Path.Combine(tempProcDir, "uptime"), "3600.5 7200.0\n");

            var systemOps = new Mock<ISystemOperations>();
            systemOps.Setup(s => s.GetSystemInfoAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new SystemInfoResponse
                {
                    Name = "swarm-node-01",
                    OperatingSystem = "Ubuntu 24.04.1 LTS",
                    KernelVersion = "6.8.0-45-generic",
                    Architecture = "x86_64",
                    ServerVersion = "27.3.1",
                    NCPU = 16,
                    MemTotal = 10000000L * 1024L,
                    Containers = 12,
                    ContainersRunning = 9,
                    ContainersPaused = 1,
                    ContainersStopped = 2,
                    Images = 22
                });

            var dockerClient = new Mock<IDockerClient>();
            dockerClient.SetupGet(c => c.System).Returns(systemOps.Object);

            var service = new HostSystemMetricsService(
                dockerClient.Object,
                Mock.Of<ILogger<HostSystemMetricsService>>(),
                procRootOverride: tempProcDir);

            var metrics = await service.GetMetricsAsync();

            Assert.Equal("Ubuntu 24.04.1 LTS", metrics.OsDescription);
            Assert.Equal("6.8.0-45-generic", metrics.KernelVersion);
            Assert.Equal("27.3.1", metrics.DockerVersion);
            Assert.Equal(16, metrics.ProcessorCount);
            Assert.Equal(10000000L * 1024L, metrics.TotalMemoryBytes);
            Assert.Equal(6000000L * 1024L, metrics.UsedMemoryBytes);
            Assert.Equal(60.0, metrics.MemoryUsagePercent);
            Assert.Equal(0.50, metrics.LoadAverage1m);
            Assert.Equal(3600L, metrics.UptimeSeconds);
            Assert.Equal(12, metrics.TotalContainers);
            Assert.Equal(9, metrics.RunningContainers);
            Assert.Equal(22, metrics.ImagesCount);
        }
        finally
        {
            Directory.Delete(tempProcDir, recursive: true);
        }
    }

    [Fact]
    public async Task SystemController_GetMetrics_ReturnsOkWithPayload()
    {
        var expected = new HostSystemMetrics
        {
            HostName = "docker-01",
            CpuUsagePercent = 31.4,
            MemoryUsagePercent = 52.8
        };

        var metricsService = new Mock<IHostSystemMetricsService>();
        metricsService.Setup(m => m.GetMetricsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(expected);

        var controller = new SystemController(metricsService.Object, Mock.Of<ILogger<SystemController>>());
        var result = await controller.GetMetricsAsync(CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var actual = Assert.IsType<HostSystemMetrics>(ok.Value);
        Assert.Same(expected, actual);
    }
}
