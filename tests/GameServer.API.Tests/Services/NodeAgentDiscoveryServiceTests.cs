using GameServer.API.Configurations;
using GameServer.API.Interfaces;
using GameServer.API.Models;
using GameServer.API.Services;
using Microsoft.Extensions.Logging;
using Moq;

namespace GameServer.API.Tests.Services;

public class NodeAgentDiscoveryServiceTests
{
    [Fact]
    public async Task GetAgentForServerAsync_WhenMissingRepeatedly_ThrottlesWarningsAndResetsWhenFound()
    {
        var logger = new Mock<ILogger<NodeAgentDiscoveryService>>();
        var httpClientFactory = new Mock<IHttpClientFactory>();
        var serviceProvider = new Mock<IServiceProvider>();
        var agentRegistry = new Mock<IAgentRegistry>();
        var udpAgentRegistry = new Mock<IUdpAgentRegistry>();

        agentRegistry.Setup(r => r.GetAllAgents()).Returns([]);
        udpAgentRegistry.Setup(r => r.GetAllAgents()).Returns([]);
        agentRegistry.Setup(r => r.GetAgentForServer("srv-missing")).Returns((NodeAgentEndpoint?)null);

        var service = new NodeAgentDiscoveryService(
            logger.Object,
            httpClientFactory.Object,
            serviceProvider.Object,
            new NodeAgentOptions(),
            agentRegistry.Object,
            udpAgentRegistry.Object);

        for (var i = 0; i < 11; i++)
        {
            var result = await service.GetAgentForServerAsync("srv-missing");
            Assert.Null(result);
        }

        // Expect warnings only on miss #1 and miss #10
        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, _) => v.ToString()!.Contains("No running container/agent found for server srv-missing")),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Exactly(2));

        // Now find the agent once -> counter resets
        agentRegistry.Setup(r => r.GetAgentForServer("srv-missing")).Returns(new NodeAgentEndpoint
        {
            NodeId = "node-1",
            NodeName = "DEV-WIN-GAMES01",
            InternalUrl = "http://192.168.54.130:5180",
            IsHealthy = true,
            LastHeartbeat = DateTime.UtcNow
        });

        var found = await service.GetAgentForServerAsync("srv-missing");
        Assert.NotNull(found);

        // Missing again -> logs warning immediately on new miss #1 (3rd warning total)
        agentRegistry.Setup(r => r.GetAllAgents()).Returns([]);
        udpAgentRegistry.Setup(r => r.GetAllAgents()).Returns([]);
        agentRegistry.Setup(r => r.GetAgentForServer("srv-missing")).Returns((NodeAgentEndpoint?)null);
        Assert.Null(await service.GetAgentForServerAsync("srv-missing"));

        logger.Verify(
            l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, _) => v.ToString()!.Contains("No running container/agent found for server srv-missing")),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Exactly(3));
    }

    [Fact]
    public async Task GetAgentForServerAsync_WhenOnlyWindowsAgentConnected_DoesNotCallDockerContainersEndpoint()
    {
        var logger = new Mock<ILogger<NodeAgentDiscoveryService>>();
        var httpClientFactory = new Mock<IHttpClientFactory>(MockBehavior.Strict);
        var serviceProvider = new Mock<IServiceProvider>();
        var agentRegistry = new Mock<IAgentRegistry>();
        var udpAgentRegistry = new Mock<IUdpAgentRegistry>();

        var winAgent = new NodeAgentEndpoint
        {
            NodeId = "win-1",
            NodeName = "DEV-WIN-GAMES01",
            HostType = "windows",
            InternalUrl = "http://192.168.54.130:5180",
            IsHealthy = true,
            LastHeartbeat = DateTime.UtcNow
        };

        agentRegistry.Setup(r => r.GetAllAgents()).Returns([winAgent]);
        udpAgentRegistry.Setup(r => r.GetAllAgents()).Returns([]);
        agentRegistry.Setup(r => r.GetAgentForServer("srv-win")).Returns((NodeAgentEndpoint?)null);

        var service = new NodeAgentDiscoveryService(
            logger.Object,
            httpClientFactory.Object,
            serviceProvider.Object,
            new NodeAgentOptions(),
            agentRegistry.Object,
            udpAgentRegistry.Object);

        var result = await service.GetAgentForServerAsync("srv-win");
        Assert.Null(result);

        // Strict mock guarantees httpClientFactory.CreateClient was never called for /containers
        httpClientFactory.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetContainerLogsAsync_WhenAgentIsWindows_CallsWindowsServerLogsEndpoint()
    {
        Uri? requestedUri = null;
        var handler = new StubHandler(req =>
        {
            requestedUri = req.RequestUri;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"serverId":"srv-win","logs":["line 1","line 2"]}""", System.Text.Encoding.UTF8, "application/json")
            };
        });

        var logger = new Mock<ILogger<NodeAgentDiscoveryService>>();
        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler));

        var serviceProvider = new Mock<IServiceProvider>();
        var agentRegistry = new Mock<IAgentRegistry>();
        var udpAgentRegistry = new Mock<IUdpAgentRegistry>();

        var winAgent = new NodeAgentEndpoint
        {
            NodeId = "win-1",
            NodeName = "DEV-WIN-GAMES01",
            HostType = "windows",
            InternalUrl = "http://192.168.54.130:5180",
            IsHealthy = true,
            LastHeartbeat = DateTime.UtcNow
        };

        agentRegistry.Setup(r => r.GetAgentForContainer("srv-win")).Returns((NodeAgentEndpoint?)null);
        udpAgentRegistry.Setup(r => r.GetAgentForContainer("srv-win")).Returns((NodeAgentEndpoint?)null);
        agentRegistry.Setup(r => r.GetAllAgents()).Returns([winAgent]);
        udpAgentRegistry.Setup(r => r.GetAllAgents()).Returns([]);
        agentRegistry.Setup(r => r.GetAgentForServer("srv-win")).Returns(winAgent);

        var service = new NodeAgentDiscoveryService(
            logger.Object,
            httpClientFactory.Object,
            serviceProvider.Object,
            new NodeAgentOptions(),
            agentRegistry.Object,
            udpAgentRegistry.Object);

        var logs = await service.GetContainerLogsAsync("srv-win", tailLines: 50);

        Assert.NotNull(requestedUri);
        Assert.Equal("http://192.168.54.130:5180/api/servers/srv-win/logs?tail=50", requestedUri!.ToString());
        Assert.NotNull(logs);
        Assert.Equal(["line 1", "line 2"], logs);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
