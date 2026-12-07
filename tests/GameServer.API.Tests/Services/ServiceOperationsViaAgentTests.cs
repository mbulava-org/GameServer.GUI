using System.Net;
using System.Text;
using System.Text.Json;
using Docker.DotNet.Models;
using GameServer.API.Interfaces;
using GameServer.API.Models;
using GameServer.API.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace GameServer.API.Tests.Services;

public class ServiceOperationsViaAgentTests
{
    [Fact]
    public async Task CreateServiceAsync_WithoutMounts_SendsEmptyMountsArrayAndForwardsCommandAndArgs()
    {
        string? capturedBody = null;
        var handler = new CaptureHandler(async req =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"success":true,"serviceId":"svc-proxy-1"}""", Encoding.UTF8, "application/json")
            };
        });

        var service = CreateService(handler);

        var parameters = new ServiceCreateParameters
        {
            Service = new ServiceSpec
            {
                Name = "winproxy-srv-01",
                TaskTemplate = new TaskSpec
                {
                    ContainerSpec = new ContainerSpec
                    {
                        Image = "nginx:alpine",
                        Command = ["/bin/sh", "-c", "exec nginx -g 'daemon off;'"],
                        Args = ["--flag"],
                        Env = ["NGINX_CONF=stream {}"]
                    }
                },
                EndpointSpec = new EndpointSpec
                {
                    Ports = [new PortConfig { Protocol = "udp", TargetPort = 7777, PublishedPort = 7777, PublishMode = "ingress" }]
                }
            }
        };

        var response = await service.CreateServiceAsync(parameters);

        Assert.Equal("svc-proxy-1", response.ID);
        Assert.NotNull(capturedBody);

        using var doc = JsonDocument.Parse(capturedBody!);
        var root = doc.RootElement;

        Assert.True(root.TryGetProperty("mounts", out var mountsProp));
        Assert.Equal(JsonValueKind.Array, mountsProp.ValueKind);
        Assert.Equal(0, mountsProp.GetArrayLength());

        Assert.True(root.TryGetProperty("command", out var cmdProp));
        Assert.Equal(JsonValueKind.Array, cmdProp.ValueKind);
        Assert.Equal("/bin/sh", cmdProp[0].GetString());

        Assert.True(root.TryGetProperty("args", out var argsProp));
        Assert.Equal("--flag", argsProp[0].GetString());
    }

    [Fact]
    public async Task UpdateServiceAsync_ForwardsCommandAndArgs()
    {
        string? capturedBody = null;
        var handler = new CaptureHandler(async req =>
        {
            capturedBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"success":true,"serviceId":"svc-proxy-1"}""", Encoding.UTF8, "application/json")
            };
        });

        var service = CreateService(handler);

        await service.UpdateServiceAsync(
            "svc-proxy-1",
            new ServiceUpdateParameters
            {
                Version = 1,
                Service = new ServiceSpec
                {
                    Name = "winproxy-srv-01",
                    TaskTemplate = new TaskSpec
                    {
                        ContainerSpec = new ContainerSpec
                        {
                            Image = "nginx:alpine",
                            Command = ["/bin/sh", "-c", "updated"],
                            Args = ["--arg1"]
                        }
                    }
                }
            });

        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody!);
        var root = doc.RootElement;
        Assert.Equal("/bin/sh", root.GetProperty("command")[0].GetString());
        Assert.Equal("--arg1", root.GetProperty("args")[0].GetString());
    }

    private static ServiceOperationsViaAgent CreateService(HttpMessageHandler handler)
    {
        var manager = new NodeAgentEndpoint
        {
            NodeId = "mgr-1",
            NodeName = "dev-docker-202",
            InternalUrl = "http://10.0.4.199:8080",
            IsManagerNode = true,
            IsHealthy = true,
            LastHeartbeat = DateTime.UtcNow
        };

        var agentRegistry = new Mock<IAgentRegistry>();
        agentRegistry.Setup(r => r.GetHealthyManagerAgent()).Returns(manager);

        var udpRegistry = new Mock<IUdpAgentRegistry>();

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler));

        return new ServiceOperationsViaAgent(
            agentRegistry.Object,
            udpRegistry.Object,
            factory.Object,
            NullLogger<ServiceOperationsViaAgent>.Instance);
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request);
    }
}
