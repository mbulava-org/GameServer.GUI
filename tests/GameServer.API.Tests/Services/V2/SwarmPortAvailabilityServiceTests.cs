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
}
