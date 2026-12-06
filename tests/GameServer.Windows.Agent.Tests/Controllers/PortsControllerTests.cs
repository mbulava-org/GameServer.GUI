using GameServer.Windows.Agent.Controllers;
using GameServer.Windows.Agent.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace GameServer.Windows.Agent.Tests.Controllers;

public class PortsControllerTests
{
    private readonly Mock<IWindowsPortService> _portServiceMock;
    private readonly PortsController _controller;

    public PortsControllerTests()
    {
        _portServiceMock = new Mock<IWindowsPortService>();
        _controller = new PortsController(_portServiceMock.Object);
    }

    [Fact]
    public void CheckPort_CallsService_AndReturnsAvailability()
    {
        // Arrange
        _portServiceMock.Setup(s => s.IsPortAvailable(7777, "udp")).Returns(true);

        // Act
        var result = _controller.CheckPort(7777, "udp");

        // Assert
        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(true, okResult.Value);
        _portServiceMock.Verify(s => s.IsPortAvailable(7777, "udp"), Times.Once);
    }

    [Fact]
    public void CheckPort_WhenPortInUse_ReturnsFalse()
    {
        // Arrange
        _portServiceMock.Setup(s => s.IsPortAvailable(27015, "udp")).Returns(false);

        // Act
        var result = _controller.CheckPort(27015, "udp");

        // Assert
        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(false, okResult.Value);
    }

    [Fact]
    public void CheckBatch_ReturnsBatchResults()
    {
        // Arrange
        var requests = new List<PortsController.PortCheckRequest>
        {
            new() { Port = 7777, Protocol = "udp" },
            new() { Port = 7778, Protocol = "udp" },
            new() { Port = 27015, Protocol = "udp" }
        };

        var expectedUsage = new List<HostPortUsage>
        {
            new() { Port = 7777, Protocol = "udp", InUse = false },
            new() { Port = 7778, Protocol = "udp", InUse = false },
            new() { Port = 27015, Protocol = "udp", InUse = true }
        };

        _portServiceMock.Setup(s => s.CheckPortsAvailability(It.IsAny<IEnumerable<(int Port, string Protocol)>>()))
            .Returns(expectedUsage);

        // Act
        var result = _controller.CheckBatch(requests);

        // Assert
        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var list = Assert.IsAssignableFrom<IReadOnlyList<HostPortUsage>>(okResult.Value);
        Assert.Equal(3, list.Count);
        Assert.True(list[2].InUse);
    }

    [Fact]
    public void AllocateLocalPort_WhenAvailable_ReturnsAllocatedPort()
    {
        _portServiceMock.Setup(s => s.FindAvailablePort("tcp", 25575, 1024, 65535)).Returns(25576);

        var result = _controller.AllocateLocalPort("tcp", 25575);

        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var allocated = Assert.IsType<PortsController.AllocatedPortResponse>(okResult.Value);
        Assert.Equal(25576, allocated.Port);
        Assert.Equal("tcp", allocated.Protocol);
    }

    [Fact]
    public async Task CheckCombinedAsync_EnforcesSwarmAndWindowsRules_MatchingUdpAndFlexibleTcp()
    {
        var swarmCheckerMock = new Mock<ISwarmPortChecker>();
        swarmCheckerMock.Setup(c => c.CheckSwarmPortsAsync(It.IsAny<IEnumerable<SwarmPortCheckItem>>(), "aska-01", It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new SwarmPortCheckResult { Port = 7777, Protocol = "udp", IsAvailable = true },
                new SwarmPortCheckResult { Port = 27015, Protocol = "udp", IsAvailable = false, IsInUseOnSwarm = true, Reason = "In use on Swarm" },
                new SwarmPortCheckResult { Port = 25575, Protocol = "tcp", IsAvailable = true }
            ]);

        _portServiceMock.Setup(p => p.IsPortAvailable(7777, "udp")).Returns(true);
        _portServiceMock.Setup(p => p.IsPortAvailable(27015, "udp")).Returns(true);
        _portServiceMock.Setup(p => p.IsPortAvailable(25575, "tcp")).Returns(false);
        _portServiceMock.Setup(p => p.FindAvailablePort("tcp", 25576, 1024, 65535)).Returns(25576);

        var controller = new PortsController(_portServiceMock.Object, swarmCheckerMock.Object);

        var actionResult = await controller.CheckCombinedAsync(new PortsController.CombinedPortBatchCheckRequest
        {
            ExcludeServerId = "aska-01",
            AutoMapTcpTargetPort = true,
            Ports =
            [
                new() { Port = 7777, Protocol = "udp" },                        // free on both -> OK (7777 -> 7777)
                new() { Port = 27015, Protocol = "udp" },                       // busy on Swarm -> unavailable
                new() { Port = 7777, TargetPort = 7778, Protocol = "udp" },     // mismatched UDP -> unavailable
                new() { Port = 25575, Protocol = "tcp" }                        // free on Swarm, busy locally -> remaps TCP to 25576
            ]
        }, CancellationToken.None);

        var okResult = Assert.IsType<OkObjectResult>(actionResult.Result);
        var list = Assert.IsAssignableFrom<IReadOnlyList<PortsController.CombinedPortAvailabilityResult>>(okResult.Value);
        Assert.Equal(4, list.Count);

        Assert.True(list[0].IsAvailable);
        Assert.Equal(7777, list[0].NlbPort);
        Assert.Equal(7777, list[0].WindowsPort);

        Assert.False(list[1].IsAvailable);
        Assert.False(list[1].IsAvailableOnSwarm);

        Assert.False(list[2].IsAvailable);
        Assert.Contains("must match", list[2].Reason!, StringComparison.OrdinalIgnoreCase);

        Assert.True(list[3].IsAvailable);
        Assert.Equal(25575, list[3].NlbPort);
        Assert.Equal(25576, list[3].WindowsPort);
    }
}
