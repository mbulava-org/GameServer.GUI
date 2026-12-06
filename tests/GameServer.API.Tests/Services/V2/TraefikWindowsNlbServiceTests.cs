using GameServer.API.Configurations;
using GameServer.API.Interfaces;
using GameServer.API.Services.V2;
using Microsoft.Extensions.Logging.Abstractions;

namespace GameServer.API.Tests.Services.V2;

public class TraefikWindowsNlbServiceTests
{
    [Fact]
    public void BuildDynamicYaml_WithTcpAndUdpPorts_GeneratesValidTraefikTcpAndUdpSections()
    {
        var options = new NetworkOptions
        {
            TraefikTcpEntryPointFormat = "tcp-{port}",
            TraefikUdpEntryPointFormat = "udp-{port}"
        };
        var service = new TraefikWindowsNlbService(options, NullLogger<TraefikWindowsNlbService>.Instance);

        var spec = new WindowsNlbRouteSpec(
            ServerId: "aska-01",
            ServiceName: "aska-01",
            AgentHost: "http://192.168.1.150:5180",
            Ports:
            [
                new WindowsNlbPortForward(NlbPort: 7777, TargetPort: 7777, Protocol: "udp"),
                new WindowsNlbPortForward(NlbPort: 27015, TargetPort: 27015, Protocol: "udp"),
                new WindowsNlbPortForward(NlbPort: 25575, TargetPort: 25576, Protocol: "tcp")
            ]);

        var yaml = service.BuildDynamicYaml(spec);

        Assert.Contains("tcp:", yaml);
        Assert.Contains("win-aska-01-tcp-25575:", yaml);
        Assert.Contains("- tcp-25575", yaml);
        Assert.Contains("rule: \"HostSNI(`*`)\"", yaml);
        Assert.Contains("address: \"192.168.1.150:25576\"", yaml);

        Assert.Contains("udp:", yaml);
        Assert.Contains("win-aska-01-udp-7777:", yaml);
        Assert.Contains("- udp-7777", yaml);
        Assert.Contains("address: \"192.168.1.150:7777\"", yaml);
        Assert.Contains("win-aska-01-udp-27015:", yaml);
        Assert.Contains("- udp-27015", yaml);
        Assert.Contains("address: \"192.168.1.150:27015\"", yaml);
    }

    [Fact]
    public async Task ApplyRouteAsync_AndRemoveRouteAsync_WritesTracksAndDeletesYamlFile()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"traefik-nlb-test-{Guid.NewGuid():N}");
        try
        {
            var options = new NetworkOptions
            {
                EnableWindowsNlbForwarding = true,
                TraefikDynamicConfigDirectory = tempDir
            };
            var service = new TraefikWindowsNlbService(options, NullLogger<TraefikWindowsNlbService>.Instance);

            var spec = new WindowsNlbRouteSpec(
                ServerId: "aska-01",
                ServiceName: "aska-01",
                AgentHost: "http://10.0.5.20:5180",
                Ports:
                [
                    new WindowsNlbPortForward(7777, 7777, "udp"),
                    new WindowsNlbPortForward(27015, 27015, "udp"),
                    new WindowsNlbPortForward(25575, 25580, "tcp")
                ]);

            var writtenPath = await service.ApplyRouteAsync(spec);

            Assert.NotNull(writtenPath);
            Assert.True(File.Exists(writtenPath));

            var activePorts = service.GetActiveNlbPortKeys();
            Assert.Contains("7777/udp", activePorts);
            Assert.Contains("27015/udp", activePorts);
            Assert.Contains("25575/tcp", activePorts);

            var excludingSelf = service.GetActiveNlbPortKeys(excludeServerId: "aska-01");
            Assert.Empty(excludingSelf);

            await service.RemoveRouteAsync("aska-01");
            Assert.False(File.Exists(writtenPath));
            Assert.Empty(service.GetActiveNlbPortKeys());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
