using Docker.DotNet.Models;
using GameServer.API.Configurations;
using GameServer.API.Interfaces;
using GameServer.API.Services.V2;
using GameServer.Docker.Constants;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace GameServer.API.Tests.Services.V2;

public class SwarmPortAvailabilityServiceTests
{
    [Fact]
    public async Task CheckPortsAsync_EvaluatesRangeReservedSwarmAndWindowsNlbConflicts()
    {
        var serviceOps = new Mock<IServiceOperations>();
        serviceOps.Setup(s => s.ListServicesAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new SwarmService
                {
                    ID = "svc-1",
                    Spec = new ServiceSpec
                    {
                        Name = "existing-mc",
                        Labels = new Dictionary<string, string> { [ServiceLabels.ServerId] = "mc-01" }
                    },
                    Endpoint = new Endpoint
                    {
                        Ports =
                        [
                            new PortConfig { PublishedPort = 25565, Protocol = "tcp" }
                        ]
                    }
                }
            ]);

        var nlb = new Mock<ITraefikWindowsNlbService>();
        nlb.Setup(n => n.GetActiveNlbPortKeys("aska-01"))
            .Returns(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "7777/udp" });

        var portAllocation = new PortAllocation
        {
            StartPort = 2000,
            EndPort = 40000,
            ReservedPortRanges = ["8000-8010"]
        };

        var service = new SwarmPortAvailabilityService(
            serviceOps.Object,
            portAllocation,
            nlb.Object,
            NullLogger<SwarmPortAvailabilityService>.Instance);

        var results = await service.CheckPortsAsync(
            [
                new SwarmPortCheckRequest(1500, "tcp"),   // out of range
                new SwarmPortCheckRequest(8005, "tcp"),   // reserved
                new SwarmPortCheckRequest(25565, "tcp"),  // in use on Swarm
                new SwarmPortCheckRequest(7777, "udp"),   // in use by another Windows NLB route
                new SwarmPortCheckRequest(27015, "udp")   // available
            ],
            excludeServerId: "aska-01");

        Assert.Equal(5, results.Count);

        Assert.False(results[0].IsAvailable);
        Assert.False(results[0].IsInRange);

        Assert.False(results[1].IsAvailable);
        Assert.True(results[1].IsReserved);

        Assert.False(results[2].IsAvailable);
        Assert.True(results[2].IsInUseOnSwarm);

        Assert.False(results[3].IsAvailable);
        Assert.True(results[3].IsInUseByWindowsNlb);

        Assert.True(results[4].IsAvailable);
        Assert.Null(results[4].Reason);
    }

    [Fact]
    public async Task CheckPortsAsync_ExcludesTraefikPortsOwnedExclusivelyByExcludedServer()
    {
        var serviceOps = new Mock<IServiceOperations>();
        serviceOps.Setup(s => s.ListServicesAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new SwarmService
                {
                    ID = "svc-traefik",
                    Spec = new ServiceSpec { Name = "traefik_traefik" },
                    Endpoint = new Endpoint
                    {
                        Ports =
                        [
                            new PortConfig { PublishedPort = 443, Protocol = "tcp" },
                            new PortConfig { PublishedPort = 7777, Protocol = "udp" }
                        ]
                    }
                }
            ]);

        var nlb = new Mock<ITraefikWindowsNlbService>();
        nlb.Setup(n => n.GetServerNlbPortKeys("aska-01"))
            .Returns(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "7777/udp" });
        nlb.Setup(n => n.GetActiveNlbPortKeys("aska-01"))
            .Returns(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        nlb.Setup(n => n.GetServerNlbPortKeys("aska-02"))
            .Returns(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        nlb.Setup(n => n.GetActiveNlbPortKeys("aska-02"))
            .Returns(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "7777/udp" });

        var networkOptions = new NetworkOptions { TraefikServiceName = "traefik_traefik" };
        var portAllocation = new PortAllocation { StartPort = 2000, EndPort = 40000 };

        var service = new SwarmPortAvailabilityService(
            serviceOps.Object,
            portAllocation,
            nlb.Object,
            NullLogger<SwarmPortAvailabilityService>.Instance,
            networkOptions);

        var selfResults = await service.CheckPortsAsync([new SwarmPortCheckRequest(7777, "udp")], excludeServerId: "aska-01");
        var otherResults = await service.CheckPortsAsync([new SwarmPortCheckRequest(7777, "udp")], excludeServerId: "aska-02");

        Assert.True(Assert.Single(selfResults).IsAvailable);
        Assert.False(Assert.Single(otherResults).IsAvailable);
    }

    [Fact]
    public async Task CheckPortsAsync_ExcludesOwnWindowsProxyServicePorts_AndFlagsOtherServersProxyPorts()
    {
        var serviceOps = new Mock<IServiceOperations>();
        serviceOps.Setup(s => s.ListServicesAsync(It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new SwarmService
                {
                    ID = "svc-proxy-1",
                    Spec = new ServiceSpec
                    {
                        Name = "winproxy-aska-01",
                        Labels = new Dictionary<string, string>
                        {
                            [SwarmWindowsProxyNlbService.ProxyLabelKey] = "true",
                            [SwarmWindowsProxyNlbService.ProxyServerIdLabelKey] = "aska-01"
                        }
                    },
                    Endpoint = new Endpoint
                    {
                        Ports =
                        [
                            new PortConfig { PublishedPort = 7777, Protocol = "udp" }
                        ]
                    }
                },
                new SwarmService
                {
                    ID = "svc-proxy-2",
                    Spec = new ServiceSpec
                    {
                        Name = "winproxy-aska-02",
                        Labels = new Dictionary<string, string>
                        {
                            [SwarmWindowsProxyNlbService.ProxyLabelKey] = "true",
                            [SwarmWindowsProxyNlbService.ProxyServerIdLabelKey] = "aska-02"
                        }
                    },
                    Endpoint = new Endpoint
                    {
                        Ports =
                        [
                            new PortConfig { PublishedPort = 7778, Protocol = "udp" }
                        ]
                    }
                }
            ]);

        var nlb = new Mock<ITraefikWindowsNlbService>();
        nlb.Setup(n => n.GetActiveNlbPortKeys(It.IsAny<string?>()))
            .Returns(new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var service = new SwarmPortAvailabilityService(
            serviceOps.Object,
            new PortAllocation { StartPort = 2000, EndPort = 40000 },
            nlb.Object,
            NullLogger<SwarmPortAvailabilityService>.Instance);

        var results = await service.CheckPortsAsync(
            [
                new SwarmPortCheckRequest(7777, "udp"),
                new SwarmPortCheckRequest(7778, "udp")
            ],
            excludeServerId: "aska-01");

        Assert.True(results[0].IsAvailable);
        Assert.False(results[0].IsInUseOnSwarm);
        Assert.False(results[1].IsAvailable);
        Assert.True(results[1].IsInUseOnSwarm);
    }
}
