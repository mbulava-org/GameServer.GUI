using Docker.DotNet.Models;
using GameServer.API.Configurations;
using GameServer.API.Interfaces;
using GameServer.API.Services.V2;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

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

    [Fact]
    public async Task ApplyRouteAsync_WhenEntryPointAdded_UpdatesTraefikSwarmServiceAndTriggersRestart()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"traefik-swarm-add-{Guid.NewGuid():N}");
        try
        {
            var options = new NetworkOptions
            {
                EnableWindowsNlbForwarding = true,
                AutoManageTraefikEntryPoints = true,
                TraefikServiceName = "traefik_traefik",
                TraefikDynamicConfigDirectory = tempDir
            };

            var traefikService = CreateTraefikSwarmService(
                "svc-traefik-1",
                "traefik_traefik",
                args: ["--entrypoints.web.address=:80", "--entrypoints.websecure.address=:443"],
                ports:
                [
                    new PortConfig { Protocol = "tcp", TargetPort = 80, PublishedPort = 80, PublishMode = "ingress" },
                    new PortConfig { Protocol = "tcp", TargetPort = 443, PublishedPort = 443, PublishMode = "ingress" }
                ],
                forceUpdate: 2);

            ServiceUpdateParameters? capturedUpdate = null;
            var serviceOps = new Mock<IServiceOperations>();
            serviceOps.Setup(s => s.ListServicesAsync(null, "traefik_traefik", It.IsAny<CancellationToken>()))
                .ReturnsAsync([traefikService]);
            serviceOps.Setup(s => s.UpdateServiceAsync("svc-traefik-1", It.IsAny<ServiceUpdateParameters>(), It.IsAny<CancellationToken>()))
                .Callback<string, ServiceUpdateParameters, CancellationToken>((_, p, _) => capturedUpdate = p)
                .Returns(Task.CompletedTask);

            var service = new TraefikWindowsNlbService(options, NullLogger<TraefikWindowsNlbService>.Instance, serviceOps.Object);

            await service.ApplyRouteAsync(new WindowsNlbRouteSpec(
                ServerId: "aska-01",
                ServiceName: "aska-01",
                AgentHost: "http://192.168.1.150:5180",
                Ports:
                [
                    new WindowsNlbPortForward(7777, 7777, "udp"),
                    new WindowsNlbPortForward(27015, 27015, "udp"),
                    new WindowsNlbPortForward(25575, 25580, "tcp")
                ]));

            Assert.NotNull(capturedUpdate);
            var updatedArgs = capturedUpdate!.Service.TaskTemplate!.ContainerSpec!.Args!;
            Assert.Contains("--entrypoints.web.address=:80", updatedArgs);
            Assert.Contains("--entrypoints.websecure.address=:443", updatedArgs);
            Assert.Contains("--entrypoints.udp-7777.address=:7777/udp", updatedArgs);
            Assert.Contains("--entrypoints.udp-27015.address=:27015/udp", updatedArgs);
            Assert.Contains("--entrypoints.tcp-25575.address=:25575/tcp", updatedArgs);

            var updatedPorts = capturedUpdate.Service.EndpointSpec!.Ports!;
            Assert.Contains(updatedPorts, p => p.PublishedPort == 80 && p.Protocol == "tcp");
            Assert.Contains(updatedPorts, p => p.PublishedPort == 443 && p.Protocol == "tcp");
            Assert.Contains(updatedPorts, p => p.PublishedPort == 7777 && p.TargetPort == 7777 && p.Protocol == "udp");
            Assert.Contains(updatedPorts, p => p.PublishedPort == 27015 && p.TargetPort == 27015 && p.Protocol == "udp");
            Assert.Contains(updatedPorts, p => p.PublishedPort == 25575 && p.TargetPort == 25575 && p.Protocol == "tcp");

            Assert.Equal("25575/tcp,7777/udp,27015/udp", capturedUpdate.Service.Labels[TraefikWindowsNlbService.ManagedPortsLabelKey]);
            Assert.Equal((ulong)3, capturedUpdate.Service.TaskTemplate.ForceUpdate);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ApplyRouteAsync_WhenEntryPointsAlreadyConfigured_DoesNotRestartTraefik()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"traefik-swarm-noop-{Guid.NewGuid():N}");
        try
        {
            var options = new NetworkOptions
            {
                EnableWindowsNlbForwarding = true,
                AutoManageTraefikEntryPoints = true,
                TraefikServiceName = "traefik",
                TraefikDynamicConfigDirectory = tempDir
            };

            var traefikService = CreateTraefikSwarmService(
                "svc-traefik-1",
                "traefik",
                args: ["--entrypoints.web.address=:80", "--entrypoints.udp-7777.address=:7777/udp"],
                ports:
                [
                    new PortConfig { Protocol = "tcp", TargetPort = 80, PublishedPort = 80, PublishMode = "ingress" },
                    new PortConfig { Protocol = "udp", TargetPort = 7777, PublishedPort = 7777, PublishMode = "ingress" }
                ],
                labels: new Dictionary<string, string>
                {
                    [TraefikWindowsNlbService.ManagedPortsLabelKey] = "7777/udp"
                });

            var serviceOps = new Mock<IServiceOperations>();
            serviceOps.Setup(s => s.ListServicesAsync(null, "traefik", It.IsAny<CancellationToken>()))
                .ReturnsAsync([traefikService]);

            var service = new TraefikWindowsNlbService(options, NullLogger<TraefikWindowsNlbService>.Instance, serviceOps.Object);

            await service.ApplyRouteAsync(new WindowsNlbRouteSpec(
                ServerId: "aska-01",
                ServiceName: "aska-01",
                AgentHost: "http://192.168.1.150:5180",
                Ports: [new WindowsNlbPortForward(7777, 7777, "udp")]));

            serviceOps.Verify(s => s.UpdateServiceAsync(It.IsAny<string>(), It.IsAny<ServiceUpdateParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task RemoveRouteAsync_RemovesObsoleteManagedEntryPointsAndRestartsTraefik_PreservingBuiltIns()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"traefik-swarm-remove-{Guid.NewGuid():N}");
        try
        {
            var options = new NetworkOptions
            {
                EnableWindowsNlbForwarding = true,
                AutoManageTraefikEntryPoints = true,
                TraefikServiceName = "traefik",
                TraefikDynamicConfigDirectory = tempDir
            };

            var traefikService = CreateTraefikSwarmService(
                "svc-traefik-1",
                "traefik",
                args: ["--entrypoints.web.address=:80", "--entrypoints.udp-7777.address=:7777/udp"],
                ports:
                [
                    new PortConfig { Protocol = "tcp", TargetPort = 80, PublishedPort = 80, PublishMode = "ingress" },
                    new PortConfig { Protocol = "udp", TargetPort = 7777, PublishedPort = 7777, PublishMode = "ingress" }
                ],
                labels: new Dictionary<string, string>
                {
                    [TraefikWindowsNlbService.ManagedPortsLabelKey] = "7777/udp"
                },
                forceUpdate: 5);

            ServiceUpdateParameters? capturedUpdate = null;
            var serviceOps = new Mock<IServiceOperations>();
            serviceOps.Setup(s => s.ListServicesAsync(null, "traefik", It.IsAny<CancellationToken>()))
                .ReturnsAsync([traefikService]);
            serviceOps.Setup(s => s.UpdateServiceAsync("svc-traefik-1", It.IsAny<ServiceUpdateParameters>(), It.IsAny<CancellationToken>()))
                .Callback<string, ServiceUpdateParameters, CancellationToken>((_, p, _) => capturedUpdate = p)
                .Returns(Task.CompletedTask);

            var service = new TraefikWindowsNlbService(options, NullLogger<TraefikWindowsNlbService>.Instance, serviceOps.Object);

            await service.RemoveRouteAsync("aska-01");

            Assert.NotNull(capturedUpdate);
            var updatedArgs = capturedUpdate!.Service.TaskTemplate!.ContainerSpec!.Args!;
            Assert.Contains("--entrypoints.web.address=:80", updatedArgs);
            Assert.DoesNotContain(updatedArgs, a => a.Contains("udp-7777"));

            var updatedPorts = capturedUpdate.Service.EndpointSpec!.Ports!;
            Assert.Contains(updatedPorts, p => p.PublishedPort == 80 && p.Protocol == "tcp");
            Assert.DoesNotContain(updatedPorts, p => p.PublishedPort == 7777 && p.Protocol == "udp");

            Assert.False(capturedUpdate.Service.Labels.ContainsKey(TraefikWindowsNlbService.ManagedPortsLabelKey));
            Assert.Equal((ulong)6, capturedUpdate.Service.TaskTemplate.ForceUpdate);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static SwarmService CreateTraefikSwarmService(
        string id,
        string name,
        List<string> args,
        List<PortConfig> ports,
        Dictionary<string, string>? labels = null,
        ulong forceUpdate = 0)
    {
        return new SwarmService
        {
            ID = id,
            Version = new global::Docker.DotNet.Models.Version { Index = 10 },
            Spec = new ServiceSpec
            {
                Name = name,
                Labels = labels ?? new Dictionary<string, string>(),
                TaskTemplate = new TaskSpec
                {
                    ContainerSpec = new ContainerSpec
                    {
                        Image = "traefik:v3",
                        Args = args
                    },
                    ForceUpdate = forceUpdate
                },
                EndpointSpec = new EndpointSpec
                {
                    Ports = ports
                }
            }
        };
    }
}
