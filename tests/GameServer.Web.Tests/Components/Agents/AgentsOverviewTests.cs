using System.Net;
using System.Net.Http.Json;
using Bunit;
using GameServer.Web.Components.Pages.Agents;
using GameServer.Web.Configurations;
using GameServer.Web.Models.V2;
using GameServer.Web.Services;
using GameServer.Web.Services.V2;
using GameServer.Web.Tests.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Moq.Protected;
using Radzen;
using Radzen.Blazor.Rendering;

namespace GameServer.Web.Tests.Components.Agents;

public sealed class AgentsOverviewTests : BunitContext
{
    private readonly Mock<IAgentsApiService> _mockAgentsApi = new();

    public AgentsOverviewTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.Setup<Rect>(inv => inv.Identifier.Contains("createChart"))
            .SetResult(new Rect { Width = 600, Height = 300 });
        Services.AddTestAuthServices("admin", "Admin");
        Services.AddSingleton<DialogService>();
        Services.AddSingleton<NotificationService>();
        Services.AddSingleton<TooltipService>();
        Services.AddSingleton<ContextMenuService>();
        Services.AddScoped<IUserTimeZoneService, UserTimeZoneService>();
        Services.AddSingleton(_mockAgentsApi.Object);
    }

    [Fact]
    public void AgentsOverview_WhenLoaded_ShouldRenderClusterKpisAndNodeUtilizationCards()
    {
        var overview = new AgentsOverview
        {
            TotalAgents = 2,
            HealthyAgents = 2,
            DockerAgents = 1,
            WindowsAgents = 1,
            TotalProcessors = 24,
            AverageCpuUsagePercent = 31.5,
            TotalMemoryBytes = 48L * 1024 * 1024 * 1024,
            UsedMemoryBytes = 24L * 1024 * 1024 * 1024,
            AggregateMemoryUsagePercent = 50.0,
            TotalStorageBytes = 2000L * 1024 * 1024 * 1024,
            UsedStorageBytes = 800L * 1024 * 1024 * 1024,
            AggregateStorageUsagePercent = 40.0,
            TotalManagedServers = 2,
            Agents =
            [
                new AgentNodeSummary
                {
                    NodeId = "docker-01",
                    NodeName = "swarm-manager-01",
                    HostType = "docker",
                    IsManagerNode = true,
                    IsHealthy = true,
                    HealthStatus = "Healthy",
                    InternalUrl = "http://10.0.4.12:8080",
                    AgentVersion = "0.0.1.0",
                    LastHeartbeatUtc = DateTime.UtcNow,
                    Capabilities = ["containers", "services"],
                    NodeLabels = new Dictionary<string, string> { ["glusterfs"] = "primary" },
                    ManagedServers =
                    [
                        new AgentManagedServer { ServerId = "srv-valheim", Name = "Valheim Dedicated", Status = "Running" }
                    ],
                    Metrics = new AgentSystemMetrics
                    {
                        OsDescription = "Ubuntu 24.04.1 LTS",
                        Architecture = "x86_64",
                        DockerVersion = "27.3.1",
                        ProcessorCount = 16,
                        CpuUsagePercent = 25.0,
                        LoadAverage1m = 1.15,
                        LoadAverage5m = 0.95,
                        LoadAverage15m = 0.80,
                        TotalMemoryBytes = 32L * 1024 * 1024 * 1024,
                        UsedMemoryBytes = 16L * 1024 * 1024 * 1024,
                        AvailableMemoryBytes = 16L * 1024 * 1024 * 1024,
                        MemoryUsagePercent = 50.0,
                        UptimeSeconds = 90000,
                        TotalContainers = 10,
                        RunningContainers = 8,
                        ImagesCount = 15,
                        Drives =
                        [
                            new AgentDriveMetrics
                            {
                                Name = "/",
                                FileSystem = "ext4",
                                TotalBytes = 1000L * 1024 * 1024 * 1024,
                                UsedBytes = 400L * 1024 * 1024 * 1024,
                                AvailableFreeBytes = 600L * 1024 * 1024 * 1024,
                                UsedPercent = 40.0
                            }
                        ]
                    },
                    History =
                    [
                        new AgentMetricSample { TimestampUtc = DateTime.UtcNow.AddSeconds(-30), CpuUsagePercent = 22.0, MemoryUsagePercent = 49.0 },
                        new AgentMetricSample { TimestampUtc = DateTime.UtcNow, CpuUsagePercent = 25.0, MemoryUsagePercent = 50.0 }
                    ]
                },
                new AgentNodeSummary
                {
                    NodeId = "win-01",
                    NodeName = "win-game-host",
                    HostType = "windows",
                    IsHealthy = true,
                    HealthStatus = "Healthy",
                    InternalUrl = "http://192.168.1.50:5190",
                    AgentVersion = "0.0.1.0",
                    LastHeartbeatUtc = DateTime.UtcNow,
                    ManagedServers =
                    [
                        new AgentManagedServer { ServerId = "srv-aska", Name = "ASKA Windows", Status = "Running" }
                    ],
                    Metrics = new AgentSystemMetrics
                    {
                        OsDescription = "Microsoft Windows 11 Pro",
                        Architecture = "X64",
                        ProcessorCount = 8,
                        CpuUsagePercent = 38.0,
                        TotalMemoryBytes = 16L * 1024 * 1024 * 1024,
                        UsedMemoryBytes = 8L * 1024 * 1024 * 1024,
                        AvailableMemoryBytes = 8L * 1024 * 1024 * 1024,
                        MemoryUsagePercent = 50.0,
                        RunningManagedServers = 1,
                        TotalManagedServers = 1,
                        Drives =
                        [
                            new AgentDriveMetrics
                            {
                                Name = "C:\\",
                                VolumeLabel = "OS",
                                FileSystem = "NTFS",
                                TotalBytes = 1000L * 1024 * 1024 * 1024,
                                UsedBytes = 400L * 1024 * 1024 * 1024,
                                AvailableFreeBytes = 600L * 1024 * 1024 * 1024,
                                UsedPercent = 40.0
                            }
                        ]
                    }
                }
            ]
        };

        _mockAgentsApi.Setup(a => a.GetOverviewAsync(true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(overview);

        var cut = Render<AgentsManager>();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Agents &amp; Nodes", cut.Markup);
            Assert.Contains("swarm-manager-01", cut.Markup);
            Assert.Contains("Docker Manager", cut.Markup);
            Assert.Contains("Ubuntu 24.04.1 LTS", cut.Markup);
            Assert.Contains("Valheim Dedicated", cut.Markup);
            Assert.Contains("win-game-host", cut.Markup);
            Assert.Contains("Windows Agent", cut.Markup);
            Assert.Contains("ASKA Windows", cut.Markup);
            Assert.Contains("31.5%", cut.Markup);
            Assert.Contains("24 total logical cores", cut.Markup);
        });

        // Expand details on the first node card
        var toggleButton = cut.FindAll("button").First(b => b.TextContent.Contains("Trends & Details"));
        toggleButton.Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Recent CPU %", cut.Markup);
            Assert.Contains("glusterfs=primary", cut.Markup);
            Assert.Contains("containers", cut.Markup);
        });
    }

    [Fact]
    public void AgentsOverview_WhenNoAgentsRegistered_ShouldRenderEmptyState()
    {
        _mockAgentsApi.Setup(a => a.GetOverviewAsync(true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AgentsOverview());

        var cut = Render<AgentsManager>();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("No Agents Registered", cut.Markup);
        });
    }

    [Fact]
    public async Task AgentsApiService_FetchesOverviewAndHandles404ForSingleNode()
    {
        var handlerMock = new Mock<HttpMessageHandler>();
        handlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(r => r.RequestUri!.ToString().EndsWith("/api/v2/agents?refresh=true", StringComparison.Ordinal)),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new AgentsOverview { TotalAgents = 3, HealthyAgents = 2 })
            });

        handlerMock.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(r => r.RequestUri!.ToString().Contains("/api/v2/agents/missing", StringComparison.Ordinal)),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync(() => new HttpResponseMessage(HttpStatusCode.NotFound));

        var httpFactory = new Mock<IHttpClientFactory>();
        httpFactory.Setup(f => f.CreateClient("GameServerApi"))
            .Returns(() => new HttpClient(handlerMock.Object));

        var service = new AgentsApiService(
            httpFactory.Object,
            new GameServerDockerApi { BaseUri = "http://localhost:5164" });

        var overview = await service.GetOverviewAsync(refresh: true);
        Assert.Equal(3, overview.TotalAgents);
        Assert.Equal(2, overview.HealthyAgents);

        var missing = await service.GetAgentAsync("missing");
        Assert.Null(missing);
    }
}
