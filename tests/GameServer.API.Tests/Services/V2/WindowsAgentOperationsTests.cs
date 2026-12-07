using System.Net;
using System.Text;
using GameServer.API.Services.V2;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace GameServer.API.Tests.Services.V2;

public class WindowsAgentOperationsTests
{
    [Theory]
    [InlineData("2", "Running")]
    [InlineData("0", "Stopped")]
    [InlineData("\"Running\"", "Running")]
    [InlineData("\"Starting\"", "Starting")]
    public async Task GetServerInfoAsync_DeserializesBothNumericAndStringStatusValues(string rawStatusJson, string expectedStatus)
    {
        var json = $$"""{"serverId":"srv-01","name":"ASKA","status":{{rawStatusJson}},"processId":1234}""";
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler));

        var ops = new WindowsAgentOperations(factory.Object, NullLogger<WindowsAgentOperations>.Instance);

        var info = await ops.GetServerInfoAsync("http://192.168.54.130:5180", "srv-01");

        Assert.NotNull(info);
        Assert.Equal("srv-01", info!.ServerId);
        Assert.Equal(expectedStatus, info.Status);
        Assert.Equal(1234, info.ProcessId);
    }

    [Fact]
    public async Task GetServerLogsAsync_CallsWindowsServerLogsEndpointAndReturnsLines()
    {
        Uri? requestedUri = null;
        var handler = new StubHttpMessageHandler(req =>
        {
            requestedUri = req.RequestUri;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"serverId":"srv-01","logs":["[SteamCMD] Downloading...","[SYSTEM] Started"]}""",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler));

        var ops = new WindowsAgentOperations(factory.Object, NullLogger<WindowsAgentOperations>.Instance);

        var logs = await ops.GetServerLogsAsync("http://192.168.54.130:5180", "srv-01", tail: 250);

        Assert.NotNull(requestedUri);
        Assert.Equal("http://192.168.54.130:5180/api/servers/srv-01/logs?tail=250", requestedUri!.ToString());
        Assert.NotNull(logs);
        Assert.Equal(2, logs!.Count);
        Assert.Contains("[SteamCMD] Downloading...", logs);
    }

    [Fact]
    public async Task GetServerStatsAsync_DeserializesProcessScopedCpuMemoryDiskAndNetworkIo()
    {
        const string json = """
            {
              "serverId": "srv-01",
              "processId": 4321,
              "cpuPercent": 12.5,
              "memoryWorkingSetBytes": 536870912,
              "memoryPrivateBytes": 268435456,
              "blockReadBytes": 1048576,
              "blockWriteBytes": 2097152,
              "networkRxBytes": 4096,
              "networkTxBytes": 8192,
              "processCount": 2,
              "threadCount": 24
            }
            """;

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });

        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler));

        var ops = new WindowsAgentOperations(factory.Object, NullLogger<WindowsAgentOperations>.Instance);

        var stats = await ops.GetServerStatsAsync("http://192.168.54.130:5180", "srv-01");

        Assert.NotNull(stats);
        Assert.Equal(12.5, stats!.CpuPercent);
        Assert.Equal(536870912, stats.MemoryWorkingSetBytes);
        Assert.Equal(1048576, stats.BlockReadBytes);
        Assert.Equal(2097152, stats.BlockWriteBytes);
        Assert.Equal(4096, stats.NetworkRxBytes);
        Assert.Equal(8192, stats.NetworkTxBytes);
        Assert.Equal(2, stats.ProcessCount);
        Assert.Equal(24, stats.ThreadCount);
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
