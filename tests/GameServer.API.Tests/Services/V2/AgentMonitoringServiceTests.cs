using System.Net;
using System.Net.Http.Json;
using GameServer.API.Controllers.V2;
using GameServer.API.Dtos.V2;
using GameServer.API.Interfaces;
using GameServer.API.Models;
using GameServer.API.Repositories.V2;
using GameServer.API.Services;
using GameServer.API.Services.V2;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;
using GameServerModel = GameServer.API.Models.V2.GameServer;

namespace GameServer.API.Tests.Services.V2;

public sealed class AgentMonitoringServiceTests
{
    [Fact]
    public void AgentRegistryService_HeartbeatWithMetrics_UpdatesLatestAndCapsHistory()
    {
        var registry = new AgentRegistryService(Mock.Of<ILogger<AgentRegistryService>>());
        registry.RegisterAgent(new AgentRegistrationInfo
        {
            NodeId = "node-1",
            NodeName = "swarm-01",
            InternalUrl = "http://10.0.0.10:8080",
            HostType = "docker",
            IsManagerNode = true,
            AgentVersion = "0.0.1.0"
        }, "conn-1");

        var baseTime = DateTime.UtcNow.AddMinutes(-70);
        for (var i = 0; i < 65; i++)
        {
            registry.UpdateAgentHeartbeat("conn-1", new AgentHeartbeatInfo
            {
                NodeId = "node-1",
                Health = "healthy",
                ServerIds = ["srv-mc-1"],
                SystemMetrics = new AgentSystemMetrics
                {
                    CollectedAtUtc = baseTime.AddSeconds(i * 15),
                    CpuUsagePercent = i,
                    MemoryUsagePercent = 50.0,
                    TotalMemoryBytes = 16L * 1024 * 1024 * 1024,
                    UsedMemoryBytes = 8L * 1024 * 1024 * 1024
                }
            });
        }

        var agent = registry.GetAgentByNodeId("node-1");
        Assert.NotNull(agent);
        Assert.NotNull(agent!.LatestMetrics);
        Assert.Equal(64, agent.LatestMetrics!.CpuUsagePercent);
        Assert.Contains("srv-mc-1", agent.ManagedServerIds);

        var history = registry.GetAgentMetricsHistory("node-1");
        Assert.Equal(60, history.Count);
        Assert.Equal(5, history[0].CpuUsagePercent);
        Assert.Equal(64, history[^1].CpuUsagePercent);
    }

    [Fact]
    public async Task GetAgentsOverviewAsync_PollsLiveMetrics_FallsBackToCache_AndAggregatesClusterTotals()
    {
        var registry = new AgentRegistryService(Mock.Of<ILogger<AgentRegistryService>>());
        registry.RegisterAgent(new AgentRegistrationInfo
        {
            NodeId = "docker-1",
            NodeName = "swarm-mgr-01",
            InternalUrl = "http://10.0.1.10:8080",
            HostType = "docker",
            IsManagerNode = true,
            Capabilities = ["containers", "services"]
        }, "conn-docker");

        registry.RegisterAgent(new AgentRegistrationInfo
        {
            NodeId = "win-1",
            NodeName = "win-host-01",
            InternalUrl = "http://192.168.1.50:5190",
            HostType = "windows",
            Capabilities = ["steamcmd", "windows"]
        }, "conn-win");

        // Pre-seed cached heartbeat metrics on Windows agent (simulate live HTTP poll failing)
        registry.UpdateAgentHeartbeat("conn-win", new AgentHeartbeatInfo
        {
            NodeId = "win-1",
            Health = "healthy",
            ContainerIds = ["srv-aska-win"],
            SystemMetrics = new AgentSystemMetrics
            {
                CollectedAtUtc = DateTime.UtcNow.AddSeconds(-10),
                HostName = "win-host-01",
                OsDescription = "Microsoft Windows 11",
                ProcessorCount = 8,
                CpuUsagePercent = 40.0,
                TotalMemoryBytes = 16L * 1024 * 1024 * 1024,
                UsedMemoryBytes = 8L * 1024 * 1024 * 1024,
                AvailableMemoryBytes = 8L * 1024 * 1024 * 1024,
                MemoryUsagePercent = 50.0,
                Drives =
                [
                    new AgentDriveMetrics
                    {
                        Name = "C:\\",
                        TotalBytes = 1000L * 1024 * 1024 * 1024,
                        UsedBytes = 400L * 1024 * 1024 * 1024,
                        AvailableFreeBytes = 600L * 1024 * 1024 * 1024,
                        UsedPercent = 40.0
                    }
                ]
            }
        });

        registry.UpdateManagedContainers("conn-docker", new AgentManagedContainerSnapshot
        {
            NodeId = "docker-1",
            Containers =
            [
                new AgentManagedContainerInfo
                {
                    ContainerId = "cont-1",
                    ServerId = "srv-valheim-1",
                    ManagedLabelValue = "true"
                }
            ]
        });

        var udpRegistry = new Mock<IUdpAgentRegistry>();
        udpRegistry.Setup(u => u.GetAllAgents()).Returns(Array.Empty<NodeAgentEndpoint>());

        var serverRepo = new Mock<IGameServerRepository>();
        serverRepo.Setup(r => r.GetAllAsync(false)).ReturnsAsync(
        [
            new GameServerModel { ServerId = "srv-valheim-1", Name = "Valheim Main", Status = "Running" },
            new GameServerModel { ServerId = "srv-aska-win", Name = "ASKA Windows", Status = "Running" }
        ]);

        var dockerLiveMetrics = new AgentSystemMetrics
        {
            CollectedAtUtc = DateTime.UtcNow,
            HostName = "swarm-mgr-01",
            OsDescription = "Ubuntu 24.04.1 LTS",
            DockerVersion = "27.3.1",
            ProcessorCount = 16,
            CpuUsagePercent = 20.0,
            TotalMemoryBytes = 32L * 1024 * 1024 * 1024,
            UsedMemoryBytes = 16L * 1024 * 1024 * 1024,
            AvailableMemoryBytes = 16L * 1024 * 1024 * 1024,
            MemoryUsagePercent = 50.0,
            TotalContainers = 10,
            RunningContainers = 8,
            Drives =
            [
                new AgentDriveMetrics
                {
                    Name = "/",
                    TotalBytes = 1000L * 1024 * 1024 * 1024,
                    UsedBytes = 600L * 1024 * 1024 * 1024,
                    AvailableFreeBytes = 400L * 1024 * 1024 * 1024,
                    UsedPercent = 60.0
                }
            ]
        };

        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req => req.RequestUri!.ToString().EndsWith("/system/metrics", StringComparison.Ordinal)),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(dockerLiveMetrics)
            });

        handlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req => req.RequestUri!.ToString().EndsWith("/api/system/metrics", StringComparison.Ordinal)),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(handlerMock.Object));

        var service = new AgentMonitoringService(
            registry,
            udpRegistry.Object,
            serverRepo.Object,
            httpClientFactory.Object,
            Mock.Of<ILogger<AgentMonitoringService>>());

        var overview = await service.GetAgentsOverviewAsync(refreshLiveMetrics: true);

        Assert.Equal(2, overview.TotalAgents);
        Assert.Equal(2, overview.HealthyAgents);
        Assert.Equal(1, overview.DockerAgents);
        Assert.Equal(1, overview.WindowsAgents);
        Assert.Equal(24, overview.TotalProcessors);
        Assert.Equal(30.0, overview.AverageCpuUsagePercent);
        Assert.Equal(48L * 1024 * 1024 * 1024, overview.TotalMemoryBytes);
        Assert.Equal(24L * 1024 * 1024 * 1024, overview.UsedMemoryBytes);
        Assert.Equal(50.0, overview.AggregateMemoryUsagePercent);
        Assert.Equal(50.0, overview.AggregateStorageUsagePercent);
        Assert.Equal(2, overview.TotalManagedServers);

        var dockerNode = Assert.Single(overview.Agents, a => a.NodeId == "docker-1");
        Assert.NotNull(dockerNode.Metrics);
        Assert.Null(dockerNode.MetricsError);
        Assert.Equal("Valheim Main", Assert.Single(dockerNode.ManagedServers).Name);

        var winNode = Assert.Single(overview.Agents, a => a.NodeId == "win-1");
        Assert.NotNull(winNode.Metrics);
        Assert.Contains("503", winNode.MetricsError);
        Assert.Equal("ASKA Windows", Assert.Single(winNode.ManagedServers).Name);
    }

    [Fact]
    public async Task AgentsController_ReturnsOverviewAnd404ForMissingNode()
    {
        var service = new Mock<IAgentMonitoringService>();
        service.Setup(s => s.GetAgentsOverviewAsync(true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentsOverviewDto { TotalAgents = 1, HealthyAgents = 1 });
        service.Setup(s => s.GetAgentDetailsAsync("missing", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync((AgentNodeSummaryDto?)null);

        var controller = new AgentsController(service.Object);

        var overviewResult = await controller.GetOverviewAsync(refresh: true);
        var ok = Assert.IsType<OkObjectResult>(overviewResult.Result);
        var dto = Assert.IsType<AgentsOverviewDto>(ok.Value);
        Assert.Equal(1, dto.TotalAgents);

        var missingResult = await controller.GetAgentAsync("missing", refresh: true);
        Assert.IsType<NotFoundResult>(missingResult.Result);
    }
}
