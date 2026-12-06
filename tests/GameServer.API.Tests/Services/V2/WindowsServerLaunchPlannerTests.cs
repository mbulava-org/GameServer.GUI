using GameServer.API.Configurations;
using GameServer.API.Dtos.V2;
using GameServer.API.Interfaces;
using GameServer.API.Models;
using GameServer.API.Models.V2;
using GameServer.API.Repositories.V2;
using GameServer.API.Services.V2;
using GameServer.API.Services.V2.MountTypeHandlers;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using GameServerModel = GameServer.API.Models.V2.GameServer;
using GameServerPortModel = GameServer.API.Models.V2.GameServerPort;
using GameServerSettingModel = GameServer.API.Models.V2.GameServerSetting;

namespace GameServer.API.Tests.Services.V2;

public class WindowsServerLaunchPlannerTests
{
    [Fact]
    public void Build_ForAskaDedicated_GeneratesSteamCmdConfigAndLaunchRequest()
    {
        var (server, gameType, revision, effectiveSettings) = CreateAskaFixture();

        var plan = WindowsServerLaunchPlanner.Build(server, gameType, revision, effectiveSettings);

        Assert.NotNull(plan.SteamInstallRequest);
        Assert.Equal(3246670u, plan.SteamInstallRequest!.AppId);
        Assert.Equal("aska-01", plan.SteamInstallRequest.ServerId);
        Assert.True(plan.SteamInstallRequest.AnonymousLogin);
        Assert.True(plan.SteamInstallRequest.Validate);

        var propsFile = Assert.Single(plan.GeneratedConfigFiles);
        Assert.Equal("server properties.txt", propsFile.SubPath);
        Assert.Contains("display name = Viking Clan Server", propsFile.Content);
        Assert.Contains("server name = aska-01", propsFile.Content);
        Assert.Contains("password = secret-pw", propsFile.Content);
        Assert.Contains("authentication token = GSLT-TEST-TOKEN", propsFile.Content);
        Assert.Contains("steam game port = 7777", propsFile.Content);
        Assert.Contains("steam query port = 27015", propsFile.Content);
        Assert.Contains("autosave style = every 10 minutes", propsFile.Content);
        Assert.Contains("keep server world alive = true", propsFile.Content);

        Assert.Equal("AskaServer.exe", plan.StartRequest.ExecutablePath);
        Assert.Equal("-propertiesPath \"server properties.txt\"", plan.StartRequest.Arguments);
        Assert.Equal(3246670u, plan.StartRequest.SteamAppId);
        Assert.NotNull(plan.StartRequest.EnvironmentVariables);
        Assert.Equal("1898300", plan.StartRequest.EnvironmentVariables!["SteamAppId"]);
    }

    [Fact]
    public void Build_ForGenericWindowsGameType_DoesNotGenerateAskaProperties()
    {
        var gameType = new GameType { Id = 10, Key = "custom-win-game", DisplayName = "Custom Win", Type = "windows" };
        var revision = new GameTypeRevision { Id = 100, ImageReference = "DedicatedServer.exe" };
        var server = new GameServerModel { ServerId = "win-01", Name = "Custom Server", GameTypeRevisionId = 100 };
        var settings = new Dictionary<string, string?>
        {
            ["STEAMCMD_APP_ID"] = "443030",
            ["WINDOWS_LAUNCH_ARGUMENTS"] = "-log -Port=7777"
        };

        var plan = WindowsServerLaunchPlanner.Build(server, gameType, revision, settings);

        Assert.Empty(plan.GeneratedConfigFiles);
        Assert.NotNull(plan.SteamInstallRequest);
        Assert.Equal(443030u, plan.SteamInstallRequest!.AppId);
        Assert.Equal("DedicatedServer.exe", plan.StartRequest.ExecutablePath);
        Assert.Equal("-log -Port=7777", plan.StartRequest.Arguments);
    }

    [Fact]
    public async Task DeployAsync_ForAskaWindowsServer_InstallsWritesPropertiesAndStarts()
    {
        var (server, gameType, revision, _) = CreateAskaFixture();
        gameType = gameType with { Revisions = [revision] };

        var serverRepo = new Mock<IGameServerRepository>();
        serverRepo.Setup(r => r.GetByServerIdAsync("aska-01")).ReturnsAsync(server);
        serverRepo.Setup(r => r.UpdateAsync(It.IsAny<GameServerModel>())).ReturnsAsync((GameServerModel s) => s);

        var gameTypeRepo = new Mock<IGameTypeRepository>();
        gameTypeRepo.Setup(r => r.GetAllAsync(true)).ReturnsAsync([gameType]);

        var discovery = new Mock<INodeAgentDiscovery>();
        var winAgent = new NodeAgentEndpoint { NodeId = "win-node", InternalUrl = "http://win-host:5180", HostType = "windows", IsHealthy = true };
        discovery.Setup(d => d.GetAgentForServerAsync("aska-01")).ReturnsAsync((NodeAgentEndpoint?)null);
        discovery.Setup(d => d.DiscoverAgentsAsync()).ReturnsAsync([winAgent]);

        var callOrder = new List<string>();
        var winOps = new Mock<IWindowsAgentOperations>();
        winOps.Setup(o => o.InstallOrUpdateSteamAppAsync("http://win-host:5180", It.IsAny<WindowsSteamAppInstallRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("steamcmd"))
            .ReturnsAsync(new WindowsSteamCmdJobResult { Success = true, AppId = 3246670 });
        winOps.Setup(o => o.WriteServerFileAsync("http://win-host:5180", "aska-01", "server properties.txt", It.Is<string>(c => c.Contains("authentication token = GSLT-TEST-TOKEN")), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("config"))
            .ReturnsAsync(true);
        winOps.Setup(o => o.StartServerAsync("http://win-host:5180", It.Is<WindowsStartServerRequest>(r =>
                r.ExecutablePath == "AskaServer.exe" &&
                r.Arguments == "-propertiesPath \"server properties.txt\"" &&
                r.EnvironmentVariables != null &&
                r.EnvironmentVariables["SteamAppId"] == "1898300"), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("start"))
            .ReturnsAsync(new WindowsProcessInfo { ServerId = "aska-01", Status = "Running", ProcessId = 999 });

        var serviceOps = new Mock<IServiceOperations>(MockBehavior.Strict);
        var deploymentService = CreateDeploymentService(serverRepo.Object, gameTypeRepo.Object, serviceOps.Object, winOps.Object, discovery.Object);

        await deploymentService.DeployAsync("aska-01");

        Assert.Equal(["steamcmd", "config", "start"], callOrder);
        serviceOps.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RemoveAsync_ForAskaWindowsServer_StopsWindowsProcessWithoutCallingDocker()
    {
        var (server, gameType, revision, _) = CreateAskaFixture();
        gameType = gameType with { Revisions = [revision] };

        var serverRepo = new Mock<IGameServerRepository>();
        serverRepo.Setup(r => r.GetByServerIdAsync("aska-01")).ReturnsAsync(server);

        var gameTypeRepo = new Mock<IGameTypeRepository>();
        gameTypeRepo.Setup(r => r.GetAllAsync(true)).ReturnsAsync([gameType]);

        var discovery = new Mock<INodeAgentDiscovery>();
        var winAgent = new NodeAgentEndpoint { NodeId = "win-node", InternalUrl = "http://win-host:5180", HostType = "windows", IsHealthy = true };
        discovery.Setup(d => d.GetAgentForServerAsync("aska-01")).ReturnsAsync(winAgent);

        var winOps = new Mock<IWindowsAgentOperations>();
        winOps.Setup(o => o.StopServerAsync("http://win-host:5180", "aska-01", It.Is<WindowsStopServerRequest>(r => r.Force), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WindowsProcessInfo { ServerId = "aska-01", Status = "Stopped" });

        var serviceOps = new Mock<IServiceOperations>(MockBehavior.Strict);
        var deploymentService = CreateDeploymentService(serverRepo.Object, gameTypeRepo.Object, serviceOps.Object, winOps.Object, discovery.Object);

        await deploymentService.RemoveAsync("aska-01");

        winOps.Verify(o => o.StopServerAsync("http://win-host:5180", "aska-01", It.Is<WindowsStopServerRequest>(r => r.Force), It.IsAny<CancellationToken>()), Times.Once);
        serviceOps.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ValidateAsync_ForWindowsGameType_DoesNotCallDockerSwarmAndChecksWindowsPorts()
    {
        var (_, gameType, revision, _) = CreateAskaFixture();
        gameType = gameType with { Revisions = [revision] };

        var gameTypeRepo = new Mock<IGameTypeRepository>();
        gameTypeRepo.Setup(r => r.GetAllAsync(true)).ReturnsAsync([gameType]);

        var serviceOps = new Mock<IServiceOperations>(MockBehavior.Strict);
        var volumeResolver = new Mock<IVolumeSetupResolver>();
        volumeResolver.Setup(v => v.ResolveForCreateAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<GameTypeVolume>>(),
                It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<IReadOnlyDictionary<string, string?>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var mountRepo = new Mock<IMountTypeConfigRepository>();
        mountRepo.Setup(m => m.GetAllAsync()).ReturnsAsync([]);

        var discovery = new Mock<INodeAgentDiscovery>();
        discovery.Setup(d => d.DiscoverAgentsAsync()).ReturnsAsync([
            new NodeAgentEndpoint { NodeId = "win-node", InternalUrl = "http://win-host:5180", HostType = "windows", IsHealthy = true }
        ]);

        var winOps = new Mock<IWindowsAgentOperations>();
        winOps.Setup(o => o.GetServerInfoAsync("http://win-host:5180", "aska-01", It.IsAny<CancellationToken>()))
            .ReturnsAsync((WindowsProcessInfo?)null);
        winOps.Setup(o => o.CheckPortsBatchAsync("http://win-host:5180", It.IsAny<IEnumerable<(int, string)>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new WindowsPortUsage { Port = 7777, Protocol = "udp", IsInUse = false },
                new WindowsPortUsage { Port = 27015, Protocol = "udp", IsInUse = true }
            ]);

        var swarmPortService = new Mock<ISwarmPortAvailabilityService>();
        swarmPortService.Setup(s => s.GetOccupiedSwarmPortKeysAsync("aska-01", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var validator = new GameServerValidationService(
            gameTypeRepo.Object,
            serviceOps.Object,
            new PortAllocation { StartPort = 1024, EndPort = 65535 },
            volumeResolver.Object,
            mountRepo.Object,
            discovery.Object,
            winOps.Object,
            swarmPortService.Object);

        var result = await validator.ValidateAsync(new SaveGameServerRequestDto
        {
            ServerId = "aska-01",
            Name = "Viking Clan Server",
            GameTypeRevisionId = revision.Id,
            ServiceName = "aska-01",
            Settings =
            [
                new GameServerSettingDto { SettingKey = "ASKA_AUTHENTICATION_TOKEN", Value = "GSLT-TEST-TOKEN" }
            ]
        });

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Code == "PortUnavailable" && i.Message.Contains("27015/udp"));
        serviceOps.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DeployAsync_WithBusyWindowsTcpPort_RemapsTcpTargetAndAppliesTraefikNlbRoute()
    {
        var (server, gameType, revision, _) = CreateAskaFixture();
        revision = revision with
        {
            Ports =
            [
                .. revision.Ports,
                new GameTypePort { ContainerPort = 25575, Protocol = "tcp", AdvertisedPort = false }
            ]
        };
        gameType = gameType with { Revisions = [revision] };
        server = server with
        {
            Ports =
            [
                .. server.Ports,
                new GameServerPortModel { ContainerPort = 25575, Protocol = "tcp", PublishedPort = 25575 }
            ]
        };

        var serverRepo = new Mock<IGameServerRepository>();
        serverRepo.Setup(r => r.GetByServerIdAsync("aska-01")).ReturnsAsync(server);
        serverRepo.Setup(r => r.UpdateAsync(It.IsAny<GameServerModel>())).ReturnsAsync((GameServerModel s) => s);

        var gameTypeRepo = new Mock<IGameTypeRepository>();
        gameTypeRepo.Setup(r => r.GetAllAsync(true)).ReturnsAsync([gameType]);

        var discovery = new Mock<INodeAgentDiscovery>();
        var winAgent = new NodeAgentEndpoint { NodeId = "win-node", NodeName = "WIN-01", InternalUrl = "http://192.168.1.150:5180", HostType = "windows", IsHealthy = true };
        discovery.Setup(d => d.GetAgentForServerAsync("aska-01")).ReturnsAsync((NodeAgentEndpoint?)null);
        discovery.Setup(d => d.DiscoverAgentsAsync()).ReturnsAsync([winAgent]);

        var swarmPortService = new Mock<ISwarmPortAvailabilityService>();
        swarmPortService.Setup(s => s.CheckPortsAsync(It.IsAny<IEnumerable<SwarmPortCheckRequest>>(), "aska-01", It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new SwarmPortAvailabilityResult(7777, "udp", true, true, false, false, false, null),
                new SwarmPortAvailabilityResult(27015, "udp", true, true, false, false, false, null),
                new SwarmPortAvailabilityResult(25575, "tcp", true, true, false, false, false, null)
            ]);

        var winOps = new Mock<IWindowsAgentOperations>();
        winOps.Setup(o => o.GetServerInfoAsync("http://192.168.1.150:5180", "aska-01", It.IsAny<CancellationToken>()))
            .ReturnsAsync((WindowsProcessInfo?)null);
        winOps.Setup(o => o.CheckPortsBatchAsync("http://192.168.1.150:5180", It.IsAny<IEnumerable<(int, string)>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new WindowsPortUsage { Port = 7777, Protocol = "udp", IsInUse = false },
                new WindowsPortUsage { Port = 27015, Protocol = "udp", IsInUse = false },
                new WindowsPortUsage { Port = 25575, Protocol = "tcp", IsInUse = true }
            ]);
        winOps.Setup(o => o.AllocateLocalPortAsync("http://192.168.1.150:5180", "tcp", 25576, It.IsAny<CancellationToken>()))
            .ReturnsAsync(25580);
        winOps.Setup(o => o.InstallOrUpdateSteamAppAsync("http://192.168.1.150:5180", It.IsAny<WindowsSteamAppInstallRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WindowsSteamCmdJobResult { Success = true, AppId = 3246670 });
        winOps.Setup(o => o.WriteServerFileAsync("http://192.168.1.150:5180", "aska-01", "server properties.txt", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        winOps.Setup(o => o.StartServerAsync("http://192.168.1.150:5180", It.IsAny<WindowsStartServerRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WindowsProcessInfo { ServerId = "aska-01", Status = "Running", ProcessId = 1001 });

        WindowsNlbRouteSpec? appliedRoute = null;
        var nlbService = new Mock<ITraefikWindowsNlbService>();
        nlbService.Setup(n => n.ApplyRouteAsync(It.IsAny<WindowsNlbRouteSpec>(), It.IsAny<CancellationToken>()))
            .Callback<WindowsNlbRouteSpec, CancellationToken>((spec, _) => appliedRoute = spec)
            .ReturnsAsync("/etc/traefik/dynamic/windows-server-aska-01.yml");

        var serviceOps = new Mock<IServiceOperations>(MockBehavior.Strict);
        var deploymentService = CreateDeploymentService(
            serverRepo.Object,
            gameTypeRepo.Object,
            serviceOps.Object,
            winOps.Object,
            discovery.Object,
            nlbService.Object,
            swarmPortService.Object);

        await deploymentService.DeployAsync("aska-01");

        Assert.NotNull(appliedRoute);
        Assert.Equal("http://192.168.1.150:5180", appliedRoute!.AgentHost);
        Assert.Contains(appliedRoute.Ports, p => p.Protocol == "udp" && p.NlbPort == 7777 && p.TargetPort == 7777);
        Assert.Contains(appliedRoute.Ports, p => p.Protocol == "udp" && p.NlbPort == 27015 && p.TargetPort == 27015);
        Assert.Contains(appliedRoute.Ports, p => p.Protocol == "tcp" && p.NlbPort == 25575 && p.TargetPort == 25580);
    }

    [Fact]
    public async Task StopAsync_ForWindowsServer_RemovesTraefikNlbRoute()
    {
        var (server, gameType, revision, _) = CreateAskaFixture();
        gameType = gameType with { Revisions = [revision] };

        var serverRepo = new Mock<IGameServerRepository>();
        serverRepo.Setup(r => r.GetByServerIdAsync("aska-01")).ReturnsAsync(server);
        serverRepo.Setup(r => r.UpdateAsync(It.IsAny<GameServerModel>())).ReturnsAsync((GameServerModel s) => s);

        var gameTypeRepo = new Mock<IGameTypeRepository>();
        gameTypeRepo.Setup(r => r.GetAllAsync(true)).ReturnsAsync([gameType]);

        var discovery = new Mock<INodeAgentDiscovery>();
        discovery.Setup(d => d.GetAgentForServerAsync("aska-01")).ReturnsAsync(
            new NodeAgentEndpoint { NodeId = "win-node", InternalUrl = "http://192.168.1.150:5180", HostType = "windows", IsHealthy = true });

        var winOps = new Mock<IWindowsAgentOperations>();
        var nlbService = new Mock<ITraefikWindowsNlbService>();
        var serviceOps = new Mock<IServiceOperations>(MockBehavior.Strict);

        var deploymentService = CreateDeploymentService(
            serverRepo.Object,
            gameTypeRepo.Object,
            serviceOps.Object,
            winOps.Object,
            discovery.Object,
            nlbService.Object);

        await deploymentService.StopAsync("aska-01");

        nlbService.Verify(n => n.RemoveRouteAsync("aska-01", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ValidateAsync_ForWindowsServer_BlocksUdpMismatchAndSwarmConflict_WarnsOnBusyWindowsTcp()
    {
        var (_, gameType, revision, _) = CreateAskaFixture();
        revision = revision with
        {
            Ports =
            [
                new GameTypePort { ContainerPort = 7777, Protocol = "udp", AdvertisedPort = true },
                new GameTypePort { ContainerPort = 25575, Protocol = "tcp", AdvertisedPort = false }
            ],
            SettingDefinitions = []
        };
        gameType = gameType with { Revisions = [revision] };

        var gameTypeRepo = new Mock<IGameTypeRepository>();
        gameTypeRepo.Setup(r => r.GetAllAsync(true)).ReturnsAsync([gameType]);

        var serviceOps = new Mock<IServiceOperations>(MockBehavior.Strict);
        var volumeResolver = new Mock<IVolumeSetupResolver>();
        volumeResolver.Setup(v => v.ResolveForCreateAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<GameTypeVolume>>(),
                It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>?>(),
                It.IsAny<IReadOnlyDictionary<string, string?>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var mountRepo = new Mock<IMountTypeConfigRepository>();
        mountRepo.Setup(m => m.GetAllAsync()).ReturnsAsync([]);

        var discovery = new Mock<INodeAgentDiscovery>();
        discovery.Setup(d => d.DiscoverAgentsAsync()).ReturnsAsync([
            new NodeAgentEndpoint { NodeId = "win-node", InternalUrl = "http://win-host:5180", HostType = "windows", IsHealthy = true }
        ]);

        var winOps = new Mock<IWindowsAgentOperations>();
        winOps.Setup(o => o.GetServerInfoAsync("http://win-host:5180", "aska-02", It.IsAny<CancellationToken>()))
            .ReturnsAsync((WindowsProcessInfo?)null);
        winOps.Setup(o => o.CheckPortsBatchAsync("http://win-host:5180", It.IsAny<IEnumerable<(int, string)>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new WindowsPortUsage { Port = 7778, Protocol = "udp", IsInUse = false },
                new WindowsPortUsage { Port = 25575, Protocol = "tcp", IsInUse = true }
            ]);

        var swarmPortService = new Mock<ISwarmPortAvailabilityService>();
        swarmPortService.Setup(s => s.GetOccupiedSwarmPortKeysAsync("aska-02", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var validator = new GameServerValidationService(
            gameTypeRepo.Object,
            serviceOps.Object,
            new PortAllocation { StartPort = 1024, EndPort = 65535 },
            volumeResolver.Object,
            mountRepo.Object,
            discovery.Object,
            winOps.Object,
            swarmPortService.Object);

        var result = await validator.ValidateAsync(new SaveGameServerRequestDto
        {
            ServerId = "aska-02",
            Name = "ASKA Test 2",
            GameTypeRevisionId = revision.Id,
            ServiceName = "aska-02",
            Ports =
            [
                new GameServerPortDto { ContainerPort = 7777, Protocol = "udp", PublishedPort = 7778 }, // mismatch -> blocking
                new GameServerPortDto { ContainerPort = 25575, Protocol = "tcp", PublishedPort = 25575 } // busy on Windows -> non-blocking remap warning
            ]
        });

        Assert.False(result.IsValid);
        Assert.Contains(result.Issues, i => i.Code == "WindowsUdpPortMismatch" && i.IsBlocking);
        Assert.Contains(result.Issues, i => i.Code == "WindowsHostTcpPortWillRemap" && !i.IsBlocking);
    }

    [Fact]
    public void ResolveVolumes_ForAskaWithDefaultSettings_DerivesWindowsPathVolumesWithoutDockerMountTypes()
    {
        var (server, gameType, revision, effectiveSettings) = CreateAskaFixture();

        var volumes = WindowsServerVolumeResolver.ResolveVolumes(server.ServerId, gameType, revision, effectiveSettings);

        Assert.Equal(3, volumes.Count);
        Assert.All(volumes, v =>
        {
            Assert.Equal(WindowsServerVolumeResolver.WindowsPathMountType, v.MountType);
            Assert.True(v.IsProvisioned);
        });

        Assert.Contains(volumes, v => v.ContainerPath == "/server" && v.Usage == "server" && v.VolumeName == WindowsServerVolumeResolver.InstanceRootToken);
        Assert.Contains(volumes, v => v.ContainerPath == "/saves" && v.Usage == "saves" && v.VolumeName == WindowsServerVolumeResolver.AskaDefaultSaveDirectory);
        Assert.Contains(volumes, v => v.ContainerPath == "/presets" && v.Usage == "config" && v.VolumeName == WindowsServerVolumeResolver.AskaDefaultPresetsDirectory);
    }

    [Fact]
    public void ResolveVolumes_AndLaunchPlan_ForAskaWithCustomPaths_ExposesConfigVolumeAndAppliesCustomPaths()
    {
        var (server, gameType, revision, effectiveSettings) = CreateAskaFixture();
        effectiveSettings[WindowsServerVolumeResolver.InstallDirectorySettingKey] = @"D:\GameServers\aska-01";
        effectiveSettings[WindowsServerVolumeResolver.AskaPropertiesPathSettingKey] = @"D:\Configs\aska-01\server properties.txt";
        effectiveSettings[WindowsServerVolumeResolver.AskaSaveDirectorySettingKey] = @"D:\Saves\aska-01";
        effectiveSettings[WindowsServerVolumeResolver.AskaPresetsDirectorySettingKey] = @"D:\Presets\aska-01";

        var volumes = WindowsServerVolumeResolver.ResolveVolumes(server.ServerId, gameType, revision, effectiveSettings);

        Assert.Equal(4, volumes.Count);
        Assert.Contains(volumes, v => v.ContainerPath == "/server" && v.VolumeName == @"D:\GameServers\aska-01");
        Assert.Contains(volumes, v => v.ContainerPath == "/config" && v.VolumeName == @"D:\Configs\aska-01");
        Assert.Contains(volumes, v => v.ContainerPath == "/saves" && v.VolumeName == @"D:\Saves\aska-01");
        Assert.Contains(volumes, v => v.ContainerPath == "/presets" && v.VolumeName == @"D:\Presets\aska-01");

        var plan = WindowsServerLaunchPlanner.Build(server, gameType, revision, effectiveSettings);
        Assert.Equal(@"D:\GameServers\aska-01", plan.SteamInstallRequest!.InstallDirectory);
        Assert.Equal(@"D:\GameServers\aska-01", plan.StartRequest.InstallDirectory);
        Assert.Equal(@"D:\GameServers\aska-01", plan.StartRequest.WorkingDirectory);
        Assert.Equal("-propertiesPath \"D:\\Configs\\aska-01\\server properties.txt\"", plan.StartRequest.Arguments);

        var propsFile = Assert.Single(plan.GeneratedConfigFiles);
        Assert.Equal("server properties.txt", propsFile.SubPath);
        Assert.Equal(@"D:\Configs\aska-01", propsFile.RootPath);
    }

    [Fact]
    public async Task ValidateAsync_ForAskaWindowsServer_DoesNotUseDockerMountTypesAndReturnsSettingDerivedVolumes()
    {
        var (_, gameType, revision, _) = CreateAskaFixture();
        revision = revision with
        {
            SettingDefinitions =
            [
                .. revision.SettingDefinitions,
                new GameTypeSettingDefinition { SettingKey = "ASKA_AUTHENTICATION_TOKEN", DefaultValue = "" },
                new GameTypeSettingDefinition { SettingKey = WindowsServerVolumeResolver.AskaSaveDirectorySettingKey, DefaultValue = WindowsServerVolumeResolver.AskaDefaultSaveDirectory }
            ]
        };
        gameType = gameType with { Revisions = [revision] };

        var gameTypeRepo = new Mock<IGameTypeRepository>();
        gameTypeRepo.Setup(r => r.GetAllAsync(true)).ReturnsAsync([gameType]);

        var serviceOps = new Mock<IServiceOperations>(MockBehavior.Strict);
        var volumeResolver = new Mock<IVolumeSetupResolver>(MockBehavior.Strict);
        var mountRepo = new Mock<IMountTypeConfigRepository>(MockBehavior.Strict);

        var swarmPortService = new Mock<ISwarmPortAvailabilityService>();
        swarmPortService.Setup(s => s.GetOccupiedSwarmPortKeysAsync("aska-01", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        var validator = new GameServerValidationService(
            gameTypeRepo.Object,
            serviceOps.Object,
            new PortAllocation { StartPort = 1024, EndPort = 65535 },
            volumeResolver.Object,
            mountRepo.Object,
            swarmPortAvailabilityService: swarmPortService.Object);

        var result = await validator.ValidateAsync(new SaveGameServerRequestDto
        {
            ServerId = "aska-01",
            Name = "Viking Clan Server",
            GameTypeRevisionId = revision.Id,
            ServiceName = "aska-01",
            Settings =
            [
                new GameServerSettingDto { SettingKey = "ASKA_AUTHENTICATION_TOKEN", Value = "GSLT-TEST-TOKEN" }
            ]
        });

        Assert.True(result.IsValid);
        Assert.Equal(3, result.ResolvedVolumes.Count);
        Assert.Contains(result.ResolvedVolumes, v => v.ContainerPath == "/server" && v.MountType == "windows-path");
        Assert.Contains(result.ResolvedVolumes, v => v.ContainerPath == "/saves" && v.VolumeName == WindowsServerVolumeResolver.AskaDefaultSaveDirectory);
        volumeResolver.VerifyNoOtherCalls();
        mountRepo.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DeployAsync_ForAskaWindowsServer_PersistsSettingDerivedWindowsVolumes()
    {
        var (server, gameType, revision, _) = CreateAskaFixture();
        gameType = gameType with { Revisions = [revision] };

        GameServerModel? savedServer = null;
        var serverRepo = new Mock<IGameServerRepository>();
        serverRepo.Setup(r => r.GetByServerIdAsync("aska-01")).ReturnsAsync(server);
        serverRepo.Setup(r => r.UpdateAsync(It.IsAny<GameServerModel>()))
            .Callback<GameServerModel>(s => savedServer = s)
            .ReturnsAsync((GameServerModel s) => s);

        var gameTypeRepo = new Mock<IGameTypeRepository>();
        gameTypeRepo.Setup(r => r.GetAllAsync(true)).ReturnsAsync([gameType]);

        var discovery = new Mock<INodeAgentDiscovery>();
        discovery.Setup(d => d.GetAgentForServerAsync("aska-01")).ReturnsAsync((NodeAgentEndpoint?)null);
        discovery.Setup(d => d.DiscoverAgentsAsync()).ReturnsAsync([
            new NodeAgentEndpoint { NodeId = "win-node", InternalUrl = "http://win-host:5180", HostType = "windows", IsHealthy = true }
        ]);

        var winOps = new Mock<IWindowsAgentOperations>();
        winOps.Setup(o => o.InstallOrUpdateSteamAppAsync("http://win-host:5180", It.IsAny<WindowsSteamAppInstallRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WindowsSteamCmdJobResult { Success = true, AppId = 3246670 });
        winOps.Setup(o => o.WriteServerFileAsync("http://win-host:5180", "aska-01", "server properties.txt", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        winOps.Setup(o => o.StartServerAsync("http://win-host:5180", It.IsAny<WindowsStartServerRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WindowsProcessInfo { ServerId = "aska-01", Status = "Running", ProcessId = 999 });

        var serviceOps = new Mock<IServiceOperations>(MockBehavior.Strict);
        var deploymentService = CreateDeploymentService(serverRepo.Object, gameTypeRepo.Object, serviceOps.Object, winOps.Object, discovery.Object);

        await deploymentService.DeployAsync("aska-01");

        Assert.NotNull(savedServer);
        Assert.Equal(3, savedServer!.Volumes.Count);
        Assert.All(savedServer.Volumes, v => Assert.Equal("windows-path", v.MountType));
        Assert.Contains(savedServer.Volumes, v => v.ContainerPath == "/saves" && v.VolumeName == WindowsServerVolumeResolver.AskaDefaultSaveDirectory);
    }

    [Fact]
    public async Task DeployAsync_ForAskaWindowWithBepInExEnabled_InstallsBepInExAndExposesBepInExVolumes()
    {
        var (server, gameType, revision, _) = CreateAskaFixture();
        gameType = gameType with { Key = WindowsServerLaunchPlanner.AskaWindowGameTypeKey, Revisions = [revision] };
        server = server with
        {
            Settings =
            [
                .. server.Settings,
                new GameServerSettingModel { SettingKey = WindowsServerLaunchPlanner.BepInExEnabledSettingKey, Value = "true" },
                new GameServerSettingModel { SettingKey = WindowsServerLaunchPlanner.BepInExDownloadUrlSettingKey, Value = "https://builds.bepinex.dev/projects/bepinex_be/738/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.738.zip" }
            ]
        };

        GameServerModel? savedServer = null;
        var serverRepo = new Mock<IGameServerRepository>();
        serverRepo.Setup(r => r.GetByServerIdAsync("aska-01")).ReturnsAsync(server);
        serverRepo.Setup(r => r.UpdateAsync(It.IsAny<GameServerModel>()))
            .Callback<GameServerModel>(s => savedServer = s)
            .ReturnsAsync((GameServerModel s) => s);

        var gameTypeRepo = new Mock<IGameTypeRepository>();
        gameTypeRepo.Setup(r => r.GetAllAsync(true)).ReturnsAsync([gameType]);

        var discovery = new Mock<INodeAgentDiscovery>();
        discovery.Setup(d => d.GetAgentForServerAsync("aska-01")).ReturnsAsync((NodeAgentEndpoint?)null);
        discovery.Setup(d => d.DiscoverAgentsAsync()).ReturnsAsync([
            new NodeAgentEndpoint { NodeId = "win-node", InternalUrl = "http://win-host:5180", HostType = "windows", IsHealthy = true }
        ]);

        var callOrder = new List<string>();
        var winOps = new Mock<IWindowsAgentOperations>();
        winOps.Setup(o => o.InstallOrUpdateSteamAppAsync("http://win-host:5180", It.IsAny<WindowsSteamAppInstallRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("steamcmd"))
            .ReturnsAsync(new WindowsSteamCmdJobResult { Success = true, AppId = 3246670 });
        winOps.Setup(o => o.InstallBepInExAsync("http://win-host:5180", It.Is<WindowsBepInExInstallRequest>(r =>
                r.Enabled &&
                r.ServerId == "aska-01" &&
                r.DownloadUrl == "https://builds.bepinex.dev/projects/bepinex_be/738/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.738.zip"), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("bepinex"))
            .ReturnsAsync(new WindowsBepInExInstallResult { Success = true, Installed = true, Enabled = true });
        winOps.Setup(o => o.WriteServerFileAsync("http://win-host:5180", "aska-01", "server properties.txt", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("config"))
            .ReturnsAsync(true);
        winOps.Setup(o => o.StartServerAsync("http://win-host:5180", It.IsAny<WindowsStartServerRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("start"))
            .ReturnsAsync(new WindowsProcessInfo { ServerId = "aska-01", Status = "Running", ProcessId = 1000 });

        var serviceOps = new Mock<IServiceOperations>(MockBehavior.Strict);
        var deploymentService = CreateDeploymentService(serverRepo.Object, gameTypeRepo.Object, serviceOps.Object, winOps.Object, discovery.Object);

        await deploymentService.DeployAsync("aska-01");

        Assert.Equal(["steamcmd", "bepinex", "config", "start"], callOrder);
        Assert.NotNull(savedServer);
        Assert.Contains(savedServer!.Volumes, v => v.ContainerPath == "/bepinex-plugins" && v.Usage == "mods" && v.VolumeName == @"BepInEx\plugins");
        Assert.Contains(savedServer.Volumes, v => v.ContainerPath == "/bepinex-config" && v.Usage == "config" && v.VolumeName == @"BepInEx\config");
    }

    [Fact]
    public void GameTypeAssetStore_ParsesAndResolvesBundledAssets_AndRejectsTraversal()
    {
        Assert.True(GameTypeAssetStore.TryParseAssetUri("/api/v2/gametypes/assets/aska-window/aska-bepinex-windows.zip", out var key, out var file));
        Assert.Equal("aska-window", key);
        Assert.Equal("aska-bepinex-windows.zip", file);

        Assert.False(GameTypeAssetStore.TryParseAssetUri("/api/v2/gametypes/assets/aska-window/..%2Fsecret.zip", out _, out _));
        Assert.False(GameTypeAssetStore.TryParseAssetUri("https://builds.bepinex.dev/projects/bepinex_be/738/test.zip", out _, out _));

        var tempAssetsRoot = Path.Combine(Path.GetTempPath(), $"gt-assets-{Guid.NewGuid():N}");
        try
        {
            var askaDir = Path.Combine(tempAssetsRoot, "aska-window");
            Directory.CreateDirectory(askaDir);
            var zipFile = Path.Combine(askaDir, "aska-bepinex-windows.zip");
            File.WriteAllText(zipFile, "zip-placeholder");

            Assert.True(GameTypeAssetStore.TryResolveAssetFile("aska-window", "aska-bepinex-windows.zip", out var resolved, tempAssetsRoot));
            Assert.Equal(Path.GetFullPath(zipFile), resolved);

            var listed = GameTypeAssetStore.ListAssetsForGameType("aska-window", tempAssetsRoot);
            Assert.Equal(["aska-bepinex-windows.zip"], listed);
        }
        finally
        {
            if (Directory.Exists(tempAssetsRoot))
            {
                Directory.Delete(tempAssetsRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void Build_ForAskaWindowWithBepInExEnabledAndBlankUrl_DefaultsToBundledApiAssetPath()
    {
        var (server, gameType, revision, effectiveSettings) = CreateAskaFixture();
        gameType = gameType with { Key = WindowsServerLaunchPlanner.AskaWindowGameTypeKey };
        effectiveSettings[WindowsServerLaunchPlanner.BepInExEnabledSettingKey] = "true";

        var plan = WindowsServerLaunchPlanner.Build(server, gameType, revision, effectiveSettings);

        Assert.NotNull(plan.BepInExInstallRequest);
        Assert.True(plan.BepInExInstallRequest!.Enabled);
        Assert.Equal("/api/v2/gametypes/assets/aska-window/aska-bepinex-windows.zip", plan.BepInExInstallRequest.DownloadUrl);
    }

    private static GameServerDeploymentService CreateDeploymentService(
        IGameServerRepository serverRepo,
        IGameTypeRepository gameTypeRepo,
        IServiceOperations serviceOps,
        IWindowsAgentOperations winOps,
        INodeAgentDiscovery discovery,
        ITraefikWindowsNlbService? nlbService = null,
        ISwarmPortAvailabilityService? swarmPortService = null)
    {
        var volumeResolver = new Mock<IVolumeSetupResolver>();
        var mountFactory = new Mock<IMountTypeHandlerFactory>();
        var mountRepo = new Mock<IMountTypeConfigRepository>();
        var validation = new GameServerValidationService(gameTypeRepo, serviceOps, new PortAllocation(), volumeResolver.Object, mountRepo.Object, discovery, winOps, swarmPortService);
        var specBuilder = new GameServerSpecBuilder(new NetworkOptions());

        return new GameServerDeploymentService(
            serverRepo,
            gameTypeRepo,
            volumeResolver.Object,
            mountFactory.Object,
            serviceOps,
            validation,
            specBuilder,
            NullLogger<GameServerDeploymentService>.Instance,
            resourceCollector: null,
            windowsAgentOperations: winOps,
            nodeAgentDiscovery: discovery,
            traefikWindowsNlbService: nlbService,
            swarmPortAvailabilityService: swarmPortService);
    }

    private static (GameServerModel Server, GameType GameType, GameTypeRevision Revision, Dictionary<string, string?> Settings) CreateAskaFixture()
    {
        var revision = new GameTypeRevision
        {
            Id = 42,
            VersionTag = "latest",
            ImageReference = "AskaServer.exe",
            Ports =
            [
                new GameTypePort { ContainerPort = 7777, Protocol = "udp", AdvertisedPort = true },
                new GameTypePort { ContainerPort = 27015, Protocol = "udp", AdvertisedPort = false }
            ],
            SettingDefinitions =
            [
                new GameTypeSettingDefinition { SettingKey = "STEAMCMD_APP_ID", DefaultValue = "3246670" },
                new GameTypeSettingDefinition { SettingKey = "STEAMCMD_ANONYMOUS_LOGIN", DefaultValue = "true" },
                new GameTypeSettingDefinition { SettingKey = "STEAMCMD_VALIDATE", DefaultValue = "true" },
                new GameTypeSettingDefinition { SettingKey = "STEAM_RUNTIME_APP_ID", DefaultValue = "1898300" },
                new GameTypeSettingDefinition { SettingKey = "ASKA_DISPLAY_NAME", DefaultValue = "My ASKA Server" },
                new GameTypeSettingDefinition { SettingKey = "ASKA_SERVER_NAME", DefaultValue = "aska-server" },
                new GameTypeSettingDefinition { SettingKey = "ASKA_AUTOSAVE_STYLE", DefaultValue = "every 10 minutes" },
                new GameTypeSettingDefinition { SettingKey = "ASKA_KEEP_SERVER_WORLD_ALIVE", DefaultValue = "true" },
                new GameTypeSettingDefinition { SettingKey = "ASKA_STEAM_GAME_PORT", DefaultValue = "7777" },
                new GameTypeSettingDefinition { SettingKey = "ASKA_STEAM_QUERY_PORT", DefaultValue = "27015" }
            ]
        };

        var gameType = new GameType
        {
            Id = 7,
            Key = "aska-dedicated",
            DisplayName = "ASKA Dedicated Server",
            Type = "windows",
            Revisions = [revision]
        };

        var server = new GameServerModel
        {
            ServerId = "aska-01",
            Name = "Viking Clan Server",
            ServiceName = "aska-01",
            GameTypeRevisionId = revision.Id,
            Ports =
            [
                new GameServerPortModel { ContainerPort = 7777, Protocol = "udp", PublishedPort = 7777 },
                new GameServerPortModel { ContainerPort = 27015, Protocol = "udp", PublishedPort = 27015 }
            ],
            Settings =
            [
                new GameServerSettingModel { SettingKey = "ASKA_DISPLAY_NAME", Value = "Viking Clan Server" },
                new GameServerSettingModel { SettingKey = "ASKA_SERVER_NAME", Value = "aska-01" },
                new GameServerSettingModel { SettingKey = "ASKA_PASSWORD", Value = "secret-pw" },
                new GameServerSettingModel { SettingKey = "ASKA_AUTHENTICATION_TOKEN", Value = "GSLT-TEST-TOKEN" }
            ]
        };

        var effectiveSettings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["STEAMCMD_APP_ID"] = "3246670",
            ["STEAMCMD_ANONYMOUS_LOGIN"] = "true",
            ["STEAMCMD_VALIDATE"] = "true",
            ["STEAM_RUNTIME_APP_ID"] = "1898300",
            ["ASKA_DISPLAY_NAME"] = "Viking Clan Server",
            ["ASKA_SERVER_NAME"] = "aska-01",
            ["ASKA_PASSWORD"] = "secret-pw",
            ["ASKA_AUTHENTICATION_TOKEN"] = "GSLT-TEST-TOKEN",
            ["ASKA_AUTOSAVE_STYLE"] = "every 10 minutes",
            ["ASKA_KEEP_SERVER_WORLD_ALIVE"] = "true",
            ["ASKA_STEAM_GAME_PORT"] = "7777",
            ["ASKA_STEAM_QUERY_PORT"] = "27015"
        };

        return (server, gameType, revision, effectiveSettings);
    }
}
