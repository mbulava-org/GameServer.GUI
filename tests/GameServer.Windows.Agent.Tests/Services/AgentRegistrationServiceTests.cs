using GameServer.API.Client;
using GameServer.API.Client.Interfaces;
using GameServer.Windows.Agent.Configurations;
using GameServer.Windows.Agent.Interfaces;
using GameServer.Windows.Agent.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace GameServer.Windows.Agent.Tests.Services;

public sealed class AgentRegistrationServiceTests
{
    [Fact]
    public async Task CheckSwarmPortsAsync_DelegatesToGameServerApiClientAndMapsResults()
    {
        var mockClient = new Mock<IAgentRegistrationClient>();
        mockClient.SetupGet(c => c.IsConnected).Returns(true);
        mockClient
            .Setup(c => c.CheckSwarmPortsAvailabilityAsync(
                It.IsAny<IEnumerable<SwarmPortCheckRequest>>(),
                "srv-aska-1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new SwarmPortAvailabilityResult
                {
                    Port = 27015,
                    Protocol = "udp",
                    IsAvailable = true,
                    IsInRange = true
                },
                new SwarmPortAvailabilityResult
                {
                    Port = 27016,
                    Protocol = "tcp",
                    IsAvailable = false,
                    IsInUseOnSwarm = true,
                    Reason = "Already bound on Swarm"
                }
            ]);

        var service = new AgentRegistrationService(
            Mock.Of<ILogger<AgentRegistrationService>>(),
            Options.Create(new WindowsAgentOptions()),
            Mock.Of<IGameProcessManager>(),
            Mock.Of<IWindowsResourceMonitor>(),
            mockClient.Object);

        var results = await service.CheckSwarmPortsAsync(
        [
            new SwarmPortCheckItem { Port = 27015, Protocol = "udp" },
            new SwarmPortCheckItem { Port = 27016, Protocol = "tcp" }
        ],
        excludeServerId: "srv-aska-1");

        Assert.Equal(2, results.Count);
        Assert.True(results[0].IsAvailable);
        Assert.Equal("udp", results[0].Protocol);
        Assert.False(results[1].IsAvailable);
        Assert.True(results[1].IsInUseOnSwarm);
        Assert.Equal("Already bound on Swarm", results[1].Reason);

        mockClient.Verify(
            c => c.CheckSwarmPortsAvailabilityAsync(
                It.Is<IEnumerable<SwarmPortCheckRequest>>(reqs => reqs.Count() == 2),
                "srv-aska-1",
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task CheckSwarmPortsAsync_WhenClientDisconnected_ReturnsUnavailableWithoutCallingHub()
    {
        var mockClient = new Mock<IAgentRegistrationClient>();
        mockClient.SetupGet(c => c.IsConnected).Returns(false);

        var service = new AgentRegistrationService(
            Mock.Of<ILogger<AgentRegistrationService>>(),
            Options.Create(new WindowsAgentOptions()),
            Mock.Of<IGameProcessManager>(),
            Mock.Of<IWindowsResourceMonitor>(),
            mockClient.Object);

        var results = await service.CheckSwarmPortsAsync(
        [
            new SwarmPortCheckItem { Port = 27015, Protocol = "udp" }
        ]);

        var item = Assert.Single(results);
        Assert.False(item.IsAvailable);
        Assert.Contains("not connected", item.Reason, StringComparison.OrdinalIgnoreCase);

        mockClient.Verify(
            c => c.CheckSwarmPortsAvailabilityAsync(
                It.IsAny<IEnumerable<SwarmPortCheckRequest>>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
