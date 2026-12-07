using Docker.DotNet.Models;
using GameServer.API.Configurations;
using GameServer.API.Interfaces;
using GameServer.API.Services.V2;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace GameServer.API.Tests.Services.V2;

public class SwarmWindowsProxyNlbServiceTests
{
    [Fact]
    public void BuildNginxStreamConfig_IncludesTcpAndUdpServerBlocks()
    {
        var service = new SwarmWindowsProxyNlbService(
            new NetworkOptions(),
            NullLogger<SwarmWindowsProxyNlbService>.Instance);

        var spec = new WindowsNlbRouteSpec(
            ServerId: "srv-aska-01",
            ServiceName: "aska-window-srv",
            AgentHost: "192.168.54.130",
            Ports:
            [
                new WindowsNlbPortForward(27017, 27017, "udp"),
                new WindowsNlbPortForward(7777, 7777, "udp"),
                new WindowsNlbPortForward(25575, 25576, "tcp")
            ]);

        var config = service.BuildNginxStreamConfig(spec);

        Assert.Contains("stream {", config);
        Assert.Contains("listen 25575;", config);
        Assert.Contains("proxy_pass 192.168.54.130:25576;", config);
        Assert.Contains("listen 7777 udp reuseport;", config);
        Assert.Contains("proxy_pass 192.168.54.130:7777;", config);
        Assert.Contains("listen 27017 udp reuseport;", config);
        Assert.Contains("proxy_pass 192.168.54.130:27017;", config);
    }

    [Fact]
    public async Task ApplyRouteAsync_CreatesPerServerSwarmProxyService_AndIsIdempotent()
    {
        var serviceOps = new Mock<IServiceOperations>();
        ServiceSpec? createdSpec = null;

        serviceOps
            .Setup(s => s.ListServicesAsync(null, "winproxy-srv-aska-01", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => createdSpec is null
                ? []
                : [new SwarmService { ID = "proxy-id-1", Version = new global::Docker.DotNet.Models.Version { Index = 42 }, Spec = createdSpec }]);

        serviceOps
            .Setup(s => s.CreateServiceAsync(It.IsAny<ServiceCreateParameters>(), It.IsAny<CancellationToken>()))
            .Callback<ServiceCreateParameters, CancellationToken>((p, _) => createdSpec = p.Service)
            .ReturnsAsync(new ServiceCreateResponse { ID = "proxy-id-1" });

        var nlb = new SwarmWindowsProxyNlbService(
            new NetworkOptions(),
            NullLogger<SwarmWindowsProxyNlbService>.Instance,
            serviceOps.Object);

        var spec = new WindowsNlbRouteSpec(
            ServerId: "srv-aska-01",
            ServiceName: "aska-window-srv",
            AgentHost: "192.168.54.130",
            Ports:
            [
                new WindowsNlbPortForward(7777, 7777, "udp"),
                new WindowsNlbPortForward(27017, 27017, "udp")
            ]);

        var proxyName = await nlb.ApplyRouteAsync(spec);

        Assert.Equal("winproxy-srv-aska-01", proxyName);
        Assert.NotNull(createdSpec);
        Assert.Equal("nginx:alpine", createdSpec!.TaskTemplate!.ContainerSpec!.Image);
        Assert.Equal("srv-aska-01", createdSpec.Labels![SwarmWindowsProxyNlbService.ProxyServerIdLabelKey]);
        Assert.Equal(2, createdSpec.EndpointSpec!.Ports!.Count);
        Assert.Contains(createdSpec.EndpointSpec.Ports, p => p.PublishedPort == 7777 && p.TargetPort == 7777 && p.Protocol == "udp");
        Assert.Contains(createdSpec.EndpointSpec.Ports, p => p.PublishedPort == 27017 && p.TargetPort == 27017 && p.Protocol == "udp");

        // Second call with identical spec should be a no-op (no Create or Update)
        await nlb.ApplyRouteAsync(spec);

        serviceOps.Verify(s => s.CreateServiceAsync(It.IsAny<ServiceCreateParameters>(), It.IsAny<CancellationToken>()), Times.Once);
        serviceOps.Verify(s => s.UpdateServiceAsync(It.IsAny<string>(), It.IsAny<ServiceUpdateParameters>(), It.IsAny<CancellationToken>()), Times.Never);

        // Changing target host should trigger UpdateServiceAsync
        await nlb.ApplyRouteAsync(spec with { AgentHost = "192.168.54.131" });
        serviceOps.Verify(s => s.UpdateServiceAsync("proxy-id-1", It.IsAny<ServiceUpdateParameters>(), It.IsAny<CancellationToken>()), Times.Once);

        // Active ports tracked and RestartTraefikServiceAsync never touches Traefik
        Assert.Contains("7777/udp", nlb.GetServerNlbPortKeys("srv-aska-01"));
        Assert.Empty(nlb.GetActiveNlbPortKeys(excludeServerId: "srv-aska-01"));
        Assert.False(await nlb.RestartTraefikServiceAsync());
    }

    [Fact]
    public async Task RemoveRouteAsync_RemovesOnlyThatServersProxyService()
    {
        var serviceOps = new Mock<IServiceOperations>();
        serviceOps
            .Setup(s => s.ListServicesAsync(null, "winproxy-srv-aska-01", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new SwarmService { ID = "proxy-id-1", Spec = new ServiceSpec { Name = "winproxy-srv-aska-01" } }]);

        var nlb = new SwarmWindowsProxyNlbService(
            new NetworkOptions(),
            NullLogger<SwarmWindowsProxyNlbService>.Instance,
            serviceOps.Object);

        await nlb.RemoveRouteAsync("srv-aska-01");

        serviceOps.Verify(s => s.RemoveServiceAsync("proxy-id-1", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Empty(nlb.GetServerNlbPortKeys("srv-aska-01"));
    }

    [Theory]
    [InlineData("http://192.168.54.130:5180", "192.168.54.130")]
    [InlineData("https://192.168.54.130:5180/", "192.168.54.130")]
    [InlineData("192.168.54.130:5180", "192.168.54.130")]
    [InlineData("192.168.54.130", "192.168.54.130")]
    [InlineData("http://[fd00::10]:5180", "[fd00::10]")]
    [InlineData("fd00::10", "[fd00::10]")]
    public void BuildNginxStreamConfig_ExtractsBareHostFromAgentUrl(string rawAgentHost, string expectedNginxHost)
    {
        var service = new SwarmWindowsProxyNlbService(
            new NetworkOptions(),
            NullLogger<SwarmWindowsProxyNlbService>.Instance);

        var spec = new WindowsNlbRouteSpec(
            ServerId: "srv-aska-01",
            ServiceName: "aska-window-srv",
            AgentHost: rawAgentHost,
            Ports: [new WindowsNlbPortForward(7777, 7777, "udp")]);

        var config = service.BuildNginxStreamConfig(spec);

        Assert.Contains($"proxy_pass {expectedNginxHost}:7777;", config);
        Assert.DoesNotContain("http://", config);
        Assert.DoesNotContain("https://", config);
        Assert.DoesNotContain(":5180", config);
    }
}
