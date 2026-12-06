using System.Text.Json;
using GameServer.API.Configurations;
using GameServer.API.Dtos.V2;
using GameServer.API.Models.V2;
using GameServer.API.Services.V2;

namespace GameServer.API.Tests.Services.V2;

public sealed class GameServerSpecBuilderTests
{
    [Fact]
    public void Build_WhenRevisionMissing_ShouldReturnNoticeAndNoSpec()
    {
        var preview = new GameServerSpecBuilder(NewNetworkOptions()).Build(
            new SaveGameServerRequestDto { Name = "Test" },
            new GameServerResolutionContext());

        Assert.Empty(preview.EnvironmentVariables);
        Assert.Empty(preview.Ports);
        Assert.Contains(preview.Notices, notice => notice.Contains("could not be resolved", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Build_ShouldEmitEveryRevisionSettingAsEnvironmentVariable()
    {
        var preview = BuildPreview();

        Assert.Equal(["EULA", "MOTD", "SERVER_PORT"], preview.EnvironmentVariables.Select(entry => entry.Key));
        Assert.Equal("true", preview.EnvironmentVariables.Single(entry => entry.Key == "EULA").Value);
    }

    [Fact]
    public void Build_ShouldExpandServerVariableTokensInEnvironmentValues()
    {
        var preview = BuildPreview();

        var motd = preview.EnvironmentVariables.Single(entry => entry.Key == "MOTD");

        Assert.True(motd.IsExpanded);
        Assert.Equal("Welcome to minecraft", motd.Value);
        Assert.Equal("@vars:Welcome to {GameTypeKey}", motd.RawValue);
    }

    [Fact]
    public void Build_ShouldMapAdvertisedPortsToPublishedPortsOnly()
    {
        var preview = BuildPreview();

        var advertised = preview.Ports.Single(port => port.ContainerPort == 25565);
        var internalPort = preview.Ports.Single(port => port.ContainerPort == 25575);

        Assert.True(advertised.Published);
        Assert.Equal(25565, advertised.PublishedPort);
        Assert.Equal("ingress", advertised.PublishMode);
        Assert.False(internalPort.Published);
    }

    [Fact]
    public void Build_WhenNoVolumesResolved_ShouldAddUnavailableNotice()
    {
        var preview = BuildPreview();

        Assert.Empty(preview.Volumes);
        Assert.Contains(preview.Notices, notice => notice.Contains("Volume/mount resolution is currently unavailable", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Build_ShouldProduceParsableRawServiceSpecJsonWithEnvAndPorts()
    {
        var preview = BuildPreview();

        using var document = JsonDocument.Parse(preview.RawServiceSpecJson);
        var spec = document.RootElement.GetProperty("Service");

        Assert.Equal("minecraft-abc123", spec.GetProperty("Name").GetString());

        var env = spec.GetProperty("TaskTemplate").GetProperty("ContainerSpec").GetProperty("Env")
            .EnumerateArray().Select(item => item.GetString()).ToList();
        Assert.Contains("EULA=true", env);
        Assert.Contains("MOTD=Welcome to minecraft", env);

        var ports = spec.GetProperty("EndpointSpec").GetProperty("Ports");
        Assert.Equal(1, ports.GetArrayLength());
        Assert.Equal(25565u, ports[0].GetProperty("PublishedPort").GetUInt32());
        Assert.Equal(25565u, ports[0].GetProperty("TargetPort").GetUInt32());
    }

    [Fact]
    public void Build_ShouldAttachTheConfiguredGameServerNetwork()
    {
        var preview = BuildPreview();

        Assert.Equal("gameserver_overlay", Assert.Single(preview.Networks).Name);
    }

    [Fact]
    public void Build_WhenNetworkNameNull_ShouldNotAttachGameServerNetwork()
    {
        var preview = BuildPreview(networkOptions: new NetworkOptions { NetworkName = null, LoadBalancerNetwork = "traefik-public" });

        Assert.Empty(preview.Networks);
    }

    [Fact]
    public void Build_WhenWebHostsEnabled_ShouldAttachLoadBalancerNetwork()
    {
        var preview = BuildPreview(
            networkOptions: new NetworkOptions { NetworkName = "gameserver_overlay", LoadBalancerNetwork = "traefik-public" },
            resolvedWebHosts: [new GameServerResolvedWebHostDto { Name = "web", ContainerPort = 8080 }]);

        Assert.Contains(preview.Networks, network => network.Name == "gameserver_overlay");
        Assert.Contains(preview.Networks, network => network.Name == "traefik-public");
    }

    [Fact]
    public void Build_WhenNoWebHostsEnabled_ShouldNotAttachLoadBalancerNetwork()
    {
        var preview = BuildPreview(
            networkOptions: new NetworkOptions { NetworkName = "gameserver_overlay", LoadBalancerNetwork = "traefik-public" });

        Assert.DoesNotContain(preview.Networks, network => network.Name == "traefik-public");
    }

    private static NetworkOptions NewNetworkOptions() =>
        new() { NetworkName = "gameserver_overlay", LoadBalancerNetwork = "traefik-public" };

    [Fact]
    public void Build_WhenPortIsLinkedToEnvironmentVariable_ShouldSetContainerPortAndPublishedPortToTheSameValue()
    {
        var request = new SaveGameServerRequestDto
        {
            ServerId = "abc123",
            Name = "My Server",
            ServiceName = "conan-abc123",
            GameTypeRevisionId = 7
        };

        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "conan" },
            Revision = new GameTypeRevision
            {
                Id = 7,
                VersionTag = "latest",
                ImageReference = "conan:latest",
                Ports =
                [
                    new GameTypePort { ContainerPort = 7777, Protocol = "udp", AdvertisedPort = true, DisplayOrder = 1 }
                ]
            },
            Result = new GameServerValidationResultDto
            {
                IsValid = true,
                ResolvedPorts =
                [
                    new GameServerResolvedPortDto { ContainerPort = 8000, PublishedPort = 8000, Protocol = "udp", AdvertisedPort = true, DisplayOrder = 1 }
                ]
            }
        };

        var preview = new GameServerSpecBuilder(NewNetworkOptions()).Build(request, resolution);

        var port = Assert.Single(preview.Ports);
        Assert.Equal(8000, port.ContainerPort);
        Assert.Equal(8000, port.PublishedPort);

        using var document = JsonDocument.Parse(preview.RawServiceSpecJson);
        var spec = document.RootElement.GetProperty("Service");
        var ports = spec.GetProperty("EndpointSpec").GetProperty("Ports");
        Assert.Equal(1, ports.GetArrayLength());
        Assert.Equal(8000u, ports[0].GetProperty("TargetPort").GetUInt32());
        Assert.Equal(8000u, ports[0].GetProperty("PublishedPort").GetUInt32());
    }

    [Fact]
    public void Build_WhenPublishedPortDiffersFromContainerPort_ShouldSetTargetPortToContainerAndPublishedPortToPublished()
    {
        var request = new SaveGameServerRequestDto
        {
            ServerId = "abc123",
            Name = "My Server",
            ServiceName = "minecraft-abc123",
            GameTypeRevisionId = 7
        };

        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "minecraft" },
            Revision = new GameTypeRevision
            {
                Id = 7,
                VersionTag = "latest",
                ImageReference = "itzg/minecraft-server:latest",
                Ports =
                [
                    new GameTypePort { ContainerPort = 25565, Protocol = "tcp", AdvertisedPort = true, DisplayOrder = 1 }
                ]
            },
            Result = new GameServerValidationResultDto
            {
                IsValid = true,
                ResolvedPorts =
                [
                    new GameServerResolvedPortDto { ContainerPort = 25565, PublishedPort = 26000, Protocol = "tcp", AdvertisedPort = true, DisplayOrder = 1 }
                ]
            }
        };

        var preview = new GameServerSpecBuilder(NewNetworkOptions()).Build(request, resolution);

        var port = Assert.Single(preview.Ports);
        Assert.Equal(25565, port.ContainerPort);
        Assert.Equal(26000, port.PublishedPort);

        using var document = JsonDocument.Parse(preview.RawServiceSpecJson);
        var spec = document.RootElement.GetProperty("Service");
        var ports = spec.GetProperty("EndpointSpec").GetProperty("Ports");
        Assert.Equal(1, ports.GetArrayLength());
        Assert.Equal(25565u, ports[0].GetProperty("TargetPort").GetUInt32());
        Assert.Equal(26000u, ports[0].GetProperty("PublishedPort").GetUInt32());
    }

    [Fact]
    public void Build_WithMultiplePublishedPorts_PublishesAllToIngress()
    {
        var request = new SaveGameServerRequestDto
        {
            ServerId = "abc123",
            Name = "MultiPort Server",
            ServiceName = "minecraft-abc123",
            GameTypeRevisionId = 7
        };

        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "minecraft" },
            Revision = new GameTypeRevision
            {
                Id = 7,
                VersionTag = "latest",
                ImageReference = "itzg/minecraft-server:latest",
                Ports =
                [
                    new GameTypePort { ContainerPort = 25565, Protocol = "tcp", AdvertisedPort = true, DisplayOrder = 1 },
                    new GameTypePort { ContainerPort = 25565, Protocol = "udp", AdvertisedPort = false, DisplayOrder = 2 },
                    new GameTypePort { ContainerPort = 25575, Protocol = "tcp", AdvertisedPort = false, DisplayOrder = 3 }
                ]
            },
            Result = new GameServerValidationResultDto
            {
                IsValid = true,
                ResolvedPorts =
                [
                    new GameServerResolvedPortDto { ContainerPort = 25565, PublishedPort = 25565, Protocol = "tcp", AdvertisedPort = true, DisplayOrder = 1 },
                    new GameServerResolvedPortDto { ContainerPort = 25565, PublishedPort = 25565, Protocol = "udp", AdvertisedPort = false, DisplayOrder = 2 },
                    new GameServerResolvedPortDto { ContainerPort = 25575, PublishedPort = 25575, Protocol = "tcp", AdvertisedPort = false, DisplayOrder = 3 }
                ]
            }
        };

        var preview = new GameServerSpecBuilder(NewNetworkOptions()).Build(request, resolution);

        Assert.Equal(3, preview.Ports.Count);
        Assert.All(preview.Ports, p => Assert.True(p.Published));

        using var document = JsonDocument.Parse(preview.RawServiceSpecJson);
        var ports = document.RootElement.GetProperty("Service").GetProperty("EndpointSpec").GetProperty("Ports");
        Assert.Equal(3, ports.GetArrayLength());
    }

    [Fact]
    public void Build_WhenWebHostsEnabled_GeneratesTraefikLabelsWithRewriteMiddleware()
    {
        var preview = BuildPreview(
            networkOptions: new NetworkOptions
            {
                NetworkName = "gameserver_overlay",
                LoadBalancerNetwork = "traefik-public",
                LoadBalancerProvider = "traefik",
                WebHostsAllowedEntryPoint = "websecure",
                CertificateResolverName = "myresolver",
                EnableResponseBodyRewrite = true,
                ResponseBodyRewritePluginName = "rewritebody"
            },
            resolvedWebHosts:
            [
                new GameServerResolvedWebHostDto
                {
                    Name = "Dynmap",
                    PathSegment = "map/{serverId}",
                    ContainerPort = 8123,
                    DisplayOrder = 1
                }
            ]);

        Assert.Contains(preview.Labels, kv => kv.Key == "traefik.enable" && kv.Value == "true");
        Assert.Contains(preview.Labels, kv => kv.Key == "traefik.docker.network" && kv.Value == "traefik-public");
        Assert.Contains(preview.Labels, kv => kv.Key == "traefik.http.routers.minecraft-abc123-dynmap.rule" && kv.Value == "PathRegexp(`^/map/abc123(/.*)?$`)");
        Assert.Contains(preview.Labels, kv => kv.Key == "traefik.http.routers.minecraft-abc123-dynmap.priority" && kv.Value == "10000");
        Assert.Contains(preview.Labels, kv => kv.Key == "traefik.http.routers.minecraft-abc123-dynmap.entrypoints" && kv.Value == "websecure");
        Assert.Contains(preview.Labels, kv => kv.Key == "traefik.http.routers.minecraft-abc123-dynmap.tls" && kv.Value == "true");
        Assert.Contains(preview.Labels, kv => kv.Key == "traefik.http.routers.minecraft-abc123-dynmap.tls.certresolver" && kv.Value == "myresolver");
        Assert.Contains(preview.Labels, kv => kv.Key == "traefik.http.routers.minecraft-abc123-dynmap.middlewares" && kv.Value == "minecraft-abc123-dynmap-rewrite,minecraft-abc123-dynmap-body-rewrite");
        Assert.Contains(preview.Labels, kv => kv.Key == "traefik.http.middlewares.minecraft-abc123-dynmap-rewrite.replacepathregex.regex" && kv.Value == "^/map/abc123/?(.*)");
        Assert.Contains(preview.Labels, kv => kv.Key == "traefik.http.middlewares.minecraft-abc123-dynmap-body-rewrite.plugin.rewritebody.lastModified" && kv.Value == "true");
        Assert.Contains(preview.Labels, kv => kv.Key == "traefik.http.middlewares.minecraft-abc123-dynmap-body-rewrite.plugin.rewritebody.rewrites[0].regex" && kv.Value.Contains("href|src|action"));
        Assert.Contains(preview.Labels, kv => kv.Key == "traefik.http.middlewares.minecraft-abc123-dynmap-body-rewrite.plugin.rewritebody.rewrites[0].replacement" && kv.Value == "$1/map/abc123/$2");
        Assert.Contains(preview.Labels, kv => kv.Key == "traefik.http.middlewares.minecraft-abc123-dynmap-body-rewrite.plugin.rewritebody.rewrites[1].regex" && kv.Value.Contains("[\"']"));
        Assert.Contains(preview.Labels, kv => kv.Key == "traefik.http.middlewares.minecraft-abc123-dynmap-body-rewrite.plugin.rewritebody.rewrites[1].replacement" && kv.Value == "$1/map/abc123/$2");
        Assert.Contains(preview.Labels, kv => kv.Key == "traefik.http.middlewares.minecraft-abc123-dynmap-body-rewrite.plugin.rewritebody.rewrites[2].regex" && kv.Value.Contains("url"));
        Assert.Contains(preview.Labels, kv => kv.Key == "traefik.http.middlewares.minecraft-abc123-dynmap-body-rewrite.plugin.rewritebody.rewrites[2].replacement" && kv.Value == "$1/map/abc123/$2");
        Assert.Contains(preview.Labels, kv => kv.Key == "traefik.http.services.minecraft-abc123-dynmap.loadbalancer.server.port" && kv.Value == "8123");
    }

    private static GameServerDeploymentPreviewDto BuildPreview(
        NetworkOptions? networkOptions = null,
        IReadOnlyList<GameServerResolvedWebHostDto>? resolvedWebHosts = null)
    {
        var request = new SaveGameServerRequestDto
        {
            ServerId = "abc123",
            Name = "My Server",
            ServiceName = "minecraft-abc123",
            GameTypeRevisionId = 7
        };

        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "minecraft" },
            Revision = new GameTypeRevision
            {
                Id = 7,
                VersionTag = "latest",
                ImageReference = "itzg/minecraft-server:latest",
                EnableTTY = true,
                SettingDefinitions =
                [
                    new GameTypeSettingDefinition
                    {
                        SettingKey = "EULA",
                        DefaultValue = "true",
                        DisplayOrder = 1,
                        Metadata = new GameTypeSettingMetadata { DataType = "boolean" }
                    },
                    new GameTypeSettingDefinition
                    {
                        SettingKey = "MOTD",
                        DisplayOrder = 2,
                        Metadata = new GameTypeSettingMetadata { DataType = ServerVariableExpander.ServerVariableDataType }
                    },
                    new GameTypeSettingDefinition
                    {
                        SettingKey = "SERVER_PORT",
                        DefaultValue = "25565",
                        DisplayOrder = 3,
                        Metadata = new GameTypeSettingMetadata { DataType = "port" }
                    }
                ]
            },
            EffectiveSettings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["EULA"] = "true",
                ["MOTD"] = "@vars:Welcome to {GameTypeKey}",
                ["SERVER_PORT"] = "25565"
            },
            Result = new GameServerValidationResultDto
            {
                IsValid = true,
                ResolvedWebHosts = resolvedWebHosts?.ToList() ?? [],
                ResolvedPorts =
                [
                    new GameServerResolvedPortDto { ContainerPort = 25565, PublishedPort = 25565, Protocol = "tcp", AdvertisedPort = true, DisplayOrder = 1 },
                    new GameServerResolvedPortDto { ContainerPort = 25575, PublishedPort = 0, Protocol = "tcp", AdvertisedPort = false, DisplayOrder = 2 }
                ]
            }
        };

        return new GameServerSpecBuilder(networkOptions ?? NewNetworkOptions()).Build(request, resolution);
    }

    [Fact]
    public void BuildCreateParameters_WhenDNS1Configured_SetsNameserversOnDNSConfig()
    {
        var specBuilder = new GameServerSpecBuilder(new NetworkOptions
        {
            NetworkName = "gameserver_overlay",
            DNS1 = "10.0.0.2"
        });

        var request = new SaveGameServerRequestDto
        {
            ServerId = "srv-dns",
            ServiceName = "srv-dns-svc",
            GameTypeRevisionId = 1
        };

        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "minecraft" },
            Revision = new GameTypeRevision { Id = 1, ImageReference = "repo/img:tag" },
            Result = new GameServerValidationResultDto { IsValid = true }
        };

        var parameters = specBuilder.BuildCreateParameters(request, resolution);

        Assert.NotNull(parameters.Service?.TaskTemplate?.ContainerSpec?.DNSConfig?.Nameservers);
        Assert.Single(parameters.Service!.TaskTemplate!.ContainerSpec!.DNSConfig!.Nameservers!);
        Assert.Equal("10.0.0.2", parameters.Service.TaskTemplate.ContainerSpec.DNSConfig.Nameservers![0]);
    }

    [Fact]
    public void BuildCreateParameters_WhenDNS1NotConfigured_DNSConfigIsNull()
    {
        var specBuilder = new GameServerSpecBuilder(new NetworkOptions
        {
            NetworkName = "gameserver_overlay",
            DNS1 = null
        });

        var request = new SaveGameServerRequestDto
        {
            ServerId = "srv-nodns",
            ServiceName = "srv-nodns-svc",
            GameTypeRevisionId = 1
        };

        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "minecraft" },
            Revision = new GameTypeRevision { Id = 1, ImageReference = "repo/img:tag" },
            Result = new GameServerValidationResultDto { IsValid = true }
        };

        var parameters = specBuilder.BuildCreateParameters(request, resolution);

        Assert.Null(parameters.Service?.TaskTemplate?.ContainerSpec?.DNSConfig);
    }

    [Fact]
    public void BuildCreateParameters_When7DaysToDie_SetsContainerUserFromPuidAndPgid()
    {
        var specBuilder = new GameServerSpecBuilder(new NetworkOptions());

        var request = new SaveGameServerRequestDto
        {
            ServerId = "srv-7dtd",
            ServiceName = "7dtd-srv-7dtd",
            GameTypeRevisionId = 1
        };

        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "7DaysToDie" },
            Revision = new GameTypeRevision
            {
                Id = 1,
                ImageReference = "vinanrra/7dtd-server:latest",
                SettingDefinitions =
                [
                    new GameTypeSettingDefinition { SettingKey = "PUID", DefaultValue = "1000" },
                    new GameTypeSettingDefinition { SettingKey = "PGID", DefaultValue = "1000" }
                ]
            },
            EffectiveSettings = new Dictionary<string, string?>
            {
                ["PUID"] = "1001",
                ["PGID"] = "1002"
            },
            Result = new GameServerValidationResultDto { IsValid = true }
        };

        var parameters = specBuilder.BuildCreateParameters(request, resolution);

        Assert.NotNull(parameters.Service?.TaskTemplate?.ContainerSpec);
        Assert.Equal("1001:1002", parameters.Service!.TaskTemplate!.ContainerSpec!.User);
    }

    [Fact]
    public void BuildCreateParameters_WhenHealthcheckNull_LeavesHealthcheckNull()
    {
        var specBuilder = new GameServerSpecBuilder(new NetworkOptions());

        var request = new SaveGameServerRequestDto
        {
            ServerId = "srv-nohc",
            ServiceName = "srv-nohc-svc",
            GameTypeRevisionId = 1
        };

        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "valheim" },
            Revision = new GameTypeRevision
            {
                Id = 1,
                ImageReference = "repo/valheim:latest",
                Healthcheck = null
            },
            Result = new GameServerValidationResultDto { IsValid = true }
        };

        var parameters = specBuilder.BuildCreateParameters(request, resolution);

        Assert.NotNull(parameters.Service?.TaskTemplate?.ContainerSpec);
        Assert.Null(parameters.Service!.TaskTemplate!.ContainerSpec!.Healthcheck);
    }

    [Fact]
    public void BuildCreateParameters_WhenHealthcheckDisabled_SetsTestToNone()
    {
        var specBuilder = new GameServerSpecBuilder(new NetworkOptions());

        var request = new SaveGameServerRequestDto
        {
            ServerId = "srv-dishc",
            ServiceName = "srv-dishc-svc",
            GameTypeRevisionId = 1
        };

        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "valheim" },
            Revision = new GameTypeRevision
            {
                Id = 1,
                ImageReference = "repo/valheim:latest",
                Healthcheck = new GameTypeRevisionHealthcheck
                {
                    Disable = true,
                    StartPeriodSeconds = 300
                }
            },
            Result = new GameServerValidationResultDto { IsValid = true }
        };

        var parameters = specBuilder.BuildCreateParameters(request, resolution);

        var healthcheck = parameters.Service?.TaskTemplate?.ContainerSpec?.Healthcheck;
        Assert.NotNull(healthcheck);
        Assert.NotNull(healthcheck.Test);
        Assert.Equal(["NONE"], healthcheck.Test);
    }

    [Fact]
    public void BuildCreateParameters_WhenHealthcheckOverridesStartPeriodOnly_InheritsCommandWithDuration()
    {
        var specBuilder = new GameServerSpecBuilder(new NetworkOptions());

        var request = new SaveGameServerRequestDto
        {
            ServerId = "srv-startperiod",
            ServiceName = "srv-startperiod-svc",
            GameTypeRevisionId = 1
        };

        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "7DaysToDie" },
            Revision = new GameTypeRevision
            {
                Id = 1,
                ImageReference = "vinanrra/7dtd-server:latest",
                Healthcheck = new GameTypeRevisionHealthcheck
                {
                    StartPeriodSeconds = 480,
                    IntervalSeconds = 30,
                    TimeoutSeconds = 15,
                    Retries = 5
                }
            },
            Result = new GameServerValidationResultDto { IsValid = true }
        };

        var parameters = specBuilder.BuildCreateParameters(request, resolution);

        var healthcheck = parameters.Service?.TaskTemplate?.ContainerSpec?.Healthcheck;
        Assert.NotNull(healthcheck);
        Assert.Null(healthcheck.Test);
        Assert.Equal(TimeSpan.FromSeconds(480), healthcheck.StartPeriod);
        Assert.Equal(TimeSpan.FromSeconds(30), healthcheck.Interval);
        Assert.Equal(TimeSpan.FromSeconds(15), healthcheck.Timeout);
        Assert.Equal(5, healthcheck.Retries);
    }

    [Fact]
    public void BuildCreateParameters_WhenHealthcheckCustomCommand_SetsCmdShellTestDirective()
    {
        var specBuilder = new GameServerSpecBuilder(new NetworkOptions());

        var request = new SaveGameServerRequestDto
        {
            ServerId = "srv-customhc",
            ServiceName = "srv-customhc-svc",
            GameTypeRevisionId = 1
        };

        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "factorio" },
            Revision = new GameTypeRevision
            {
                Id = 1,
                ImageReference = "factoriotools/factorio:stable",
                Healthcheck = new GameTypeRevisionHealthcheck
                {
                    TestType = "CMD-SHELL",
                    TestCommand = "curl -f http://localhost:8080/health || exit 1",
                    StartPeriodSeconds = 120
                }
            },
            Result = new GameServerValidationResultDto { IsValid = true }
        };

        var parameters = specBuilder.BuildCreateParameters(request, resolution);

        var healthcheck = parameters.Service?.TaskTemplate?.ContainerSpec?.Healthcheck;
        Assert.NotNull(healthcheck);
        Assert.NotNull(healthcheck.Test);
        Assert.Equal(["CMD-SHELL", "curl -f http://localhost:8080/health || exit 1"], healthcheck.Test);
        Assert.Equal(TimeSpan.FromSeconds(120), healthcheck.StartPeriod);
    }

    [Fact]
    public void BuildCreateParameters_WhenGlusterFsVolumePresent_InjectsPlacementConstraint()
    {
        var specBuilder = new GameServerSpecBuilder(new NetworkOptions());

        var request = new SaveGameServerRequestDto
        {
            ServerId = "srv-gluster",
            ServiceName = "srv-gluster-svc",
            GameTypeRevisionId = 1
        };

        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "minecraft" },
            Revision = new GameTypeRevision { Id = 1, ImageReference = "repo/minecraft:latest" },
            Result = new GameServerValidationResultDto
            {
                IsValid = true,
                ResolvedVolumes =
                [
                    new GameServerResolvedVolumeDto
                    {
                        VolumeName = "/gluster/gv0/gameservers/minecraft/srv-gluster/folders/data",
                        ContainerPath = "/data",
                        MountType = "glusterfs",
                        DriverOptionsJson = "{\"nodeLabel\":\"glusterfs\",\"group\":\"Group1\",\"hostPath\":\"/gluster/gv0/gameservers/minecraft/srv-gluster/folders/data\"}"
                    }
                ]
            }
        };

        var parameters = specBuilder.BuildCreateParameters(request, resolution);

        var constraints = parameters.Service?.TaskTemplate?.Placement?.Constraints;
        Assert.NotNull(constraints);
        Assert.Contains("node.labels.glusterfs == Group1", constraints);

        var mounts = parameters.Service?.TaskTemplate?.ContainerSpec?.Mounts;
        Assert.NotNull(mounts);
        var glusterMount = Assert.Single(mounts);
        Assert.Equal("bind", glusterMount.Type);
        Assert.Equal("/gluster/gv0/gameservers/minecraft/srv-gluster/folders/data", glusterMount.Source);
        Assert.Equal("/data", glusterMount.Target);
        Assert.NotNull(glusterMount.BindOptions);
        Assert.Equal("rprivate", glusterMount.BindOptions.Propagation);
    }

    [Fact]
    public void BuildCreateParameters_WhenGlusterFsVolumeHasCustomLabelAndGroup_InjectsCustomConstraint()
    {
        var specBuilder = new GameServerSpecBuilder(new NetworkOptions());

        var request = new SaveGameServerRequestDto
        {
            ServerId = "srv-gluster2",
            ServiceName = "srv-gluster2-svc",
            GameTypeRevisionId = 1
        };

        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "minecraft" },
            Revision = new GameTypeRevision { Id = 1, ImageReference = "repo/minecraft:latest" },
            Result = new GameServerValidationResultDto
            {
                IsValid = true,
                ResolvedVolumes =
                [
                    new GameServerResolvedVolumeDto
                    {
                        VolumeName = "/mnt/storage/gv1/gameservers/minecraft/srv-gluster2/files/server.properties",
                        ContainerPath = "/data/server.properties",
                        MountType = "glusterfs",
                        DriverOptionsJson = "{\"nodeLabel\":\"storage_zone\",\"group\":\"ZoneB\",\"hostPath\":\"/mnt/storage/gv1/gameservers/minecraft/srv-gluster2/files/server.properties\"}"
                    }
                ]
            }
        };

        var parameters = specBuilder.BuildCreateParameters(request, resolution);

        var constraints = parameters.Service?.TaskTemplate?.Placement?.Constraints;
        Assert.NotNull(constraints);
        Assert.Contains("node.labels.storage_zone == ZoneB", constraints);
    }

    [Fact]
    public void Build_WhenRevisionHasUiExtensionWithNoCondition_AndNetworkNameNull_ShouldAttachGamesNetwork()
    {
        var revision = new GameTypeRevision
        {
            Id = 1,
            ImageReference = "repo/palworld:latest",
            UiExtensionsJson = "[{\"componentTypeName\":\"GameServer.Web.Components.Server.Extensions.RconTab\",\"assemblyName\":\"GameServer.Web\",\"title\":\"RCON\",\"icon\":\"terminal\",\"order\":20,\"parameters\":{}}]"
        };

        var request = new SaveGameServerRequestDto { ServerId = "srv-1", ServiceName = "palworld-srv-1", GameTypeRevisionId = 1 };
        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "palworld" },
            Revision = revision,
            Result = new GameServerValidationResultDto { IsValid = true }
        };

        var specBuilder = new GameServerSpecBuilder(new NetworkOptions { NetworkName = null });
        var preview = specBuilder.Build(request, resolution);
        var createParams = specBuilder.BuildCreateParameters(request, resolution);

        var previewNetwork = Assert.Single(preview.Networks);
        Assert.Equal("gameserver-network", previewNetwork.Name);
        Assert.Equal("overlay", previewNetwork.Driver);

        Assert.NotNull(createParams.Service?.TaskTemplate?.Networks);
        var taskNetwork = Assert.Single(createParams.Service!.TaskTemplate!.Networks!);
        Assert.Equal("gameserver-network", taskNetwork.Target);
    }

    [Fact]
    public void Build_WhenRevisionHasUiExtensionWithEnabledSettingKey_EvaluatingToTrue_ShouldAttachGamesNetwork()
    {
        var revision = new GameTypeRevision
        {
            Id = 1,
            ImageReference = "repo/palworld:latest",
            UiExtensionsJson = "[{\"componentTypeName\":\"GameServer.Web.Components.Server.Extensions.RconTab\",\"title\":\"RCON\",\"parameters\":{\"enabledSettingKey\":\"RCON_ENABLED\"}}]"
        };

        var request = new SaveGameServerRequestDto { ServerId = "srv-1", ServiceName = "palworld-srv-1", GameTypeRevisionId = 1 };
        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "palworld" },
            Revision = revision,
            EffectiveSettings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["RCON_ENABLED"] = "true"
            },
            Result = new GameServerValidationResultDto { IsValid = true }
        };

        var specBuilder = new GameServerSpecBuilder(new NetworkOptions { NetworkName = null });
        var preview = specBuilder.Build(request, resolution);

        var network = Assert.Single(preview.Networks);
        Assert.Equal("gameserver-network", network.Name);
    }

    [Fact]
    public void Build_WhenRevisionHasUiExtensionWithEnabledSettingKey_EvaluatingToFalse_ShouldStillAttachGamesNetwork()
    {
        var revision = new GameTypeRevision
        {
            Id = 1,
            ImageReference = "repo/palworld:latest",
            UiExtensionsJson = "[{\"componentTypeName\":\"GameServer.Web.Components.Server.Extensions.RconTab\",\"title\":\"RCON\",\"parameters\":{\"enabledSettingKey\":\"RCON_ENABLED\"}}]"
        };

        var request = new SaveGameServerRequestDto { ServerId = "srv-1", ServiceName = "palworld-srv-1", GameTypeRevisionId = 1 };
        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "palworld" },
            Revision = revision,
            EffectiveSettings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["RCON_ENABLED"] = "false"
            },
            Result = new GameServerValidationResultDto { IsValid = true }
        };

        var specBuilder = new GameServerSpecBuilder(new NetworkOptions { NetworkName = null });
        var preview = specBuilder.Build(request, resolution);

        var network = Assert.Single(preview.Networks);
        Assert.Equal("gameserver-network", network.Name);
    }

    [Fact]
    public void Build_WhenRevisionHasUiExtensionWithRequireEnabledFalse_EvenIfSettingFalse_ShouldAttachGamesNetwork()
    {
        var revision = new GameTypeRevision
        {
            Id = 1,
            ImageReference = "repo/palworld:latest",
            UiExtensionsJson = "[{\"componentTypeName\":\"GameServer.Web.Components.Server.Extensions.RconTab\",\"title\":\"RCON\",\"parameters\":{\"requireEnabled\":\"false\",\"enabledSettingKey\":\"RCON_ENABLED\"}}]"
        };

        var request = new SaveGameServerRequestDto { ServerId = "srv-1", ServiceName = "palworld-srv-1", GameTypeRevisionId = 1 };
        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "palworld" },
            Revision = revision,
            EffectiveSettings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["RCON_ENABLED"] = "false"
            },
            Result = new GameServerValidationResultDto { IsValid = true }
        };

        var specBuilder = new GameServerSpecBuilder(new NetworkOptions { NetworkName = null });
        var preview = specBuilder.Build(request, resolution);

        var network = Assert.Single(preview.Networks);
        Assert.Equal("gameserver-network", network.Name);
    }

    [Fact]
    public void Build_WhenRevisionHasPalworldApiTab_WithoutExplicitKey_AndRestApiEnabledTrue_ShouldAttachGamesNetwork()
    {
        var revision = new GameTypeRevision
        {
            Id = 1,
            ImageReference = "repo/palworld:latest",
            UiExtensionsJson = "[{\"componentTypeName\":\"GameServer.Web.Components.Server.Extensions.PalworldApiTab\",\"title\":\"Palworld API\",\"parameters\":{}}]"
        };

        var request = new SaveGameServerRequestDto { ServerId = "srv-1", ServiceName = "palworld-srv-1", GameTypeRevisionId = 1 };
        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "palworld" },
            Revision = revision,
            EffectiveSettings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["REST_API_ENABLED"] = "true"
            },
            Result = new GameServerValidationResultDto { IsValid = true }
        };

        var specBuilder = new GameServerSpecBuilder(new NetworkOptions { NetworkName = null });
        var preview = specBuilder.Build(request, resolution);

        var network = Assert.Single(preview.Networks);
        Assert.Equal("gameserver-network", network.Name);
    }

    [Fact]
    public void Build_WhenRevisionHasPalworldApiTab_WithoutExplicitKey_AndRestApiEnabledFalse_ShouldStillAttachGamesNetwork()
    {
        var revision = new GameTypeRevision
        {
            Id = 1,
            ImageReference = "repo/palworld:latest",
            UiExtensionsJson = "[{\"componentTypeName\":\"GameServer.Web.Components.Server.Extensions.PalworldApiTab\",\"title\":\"Palworld API\",\"parameters\":{}}]"
        };

        var request = new SaveGameServerRequestDto { ServerId = "srv-1", ServiceName = "palworld-srv-1", GameTypeRevisionId = 1 };
        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "palworld" },
            Revision = revision,
            EffectiveSettings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["REST_API_ENABLED"] = "false"
            },
            Result = new GameServerValidationResultDto { IsValid = true }
        };

        var specBuilder = new GameServerSpecBuilder(new NetworkOptions { NetworkName = null });
        var preview = specBuilder.Build(request, resolution);

        var network = Assert.Single(preview.Networks);
        Assert.Equal("gameserver-network", network.Name);
    }

    [Fact]
    public void Build_WhenRevisionHasNoUiExtensions_AndNetworkNameNull_ShouldNotAttachGamesNetwork()
    {
        var revision = new GameTypeRevision
        {
            Id = 1,
            ImageReference = "repo/game:latest",
            UiExtensionsJson = null
        };

        var request = new SaveGameServerRequestDto { ServerId = "srv-1", ServiceName = "game-srv-1", GameTypeRevisionId = 1 };
        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "game" },
            Revision = revision,
            Result = new GameServerValidationResultDto { IsValid = true }
        };

        var specBuilder = new GameServerSpecBuilder(new NetworkOptions { NetworkName = null });
        var preview = specBuilder.Build(request, resolution);

        Assert.Empty(preview.Networks);
    }

    [Fact]
    public void Build_WhenRevisionHasWebHostsDefined_EvenIfNotInResolvedWebHosts_ShouldAttachLoadBalancerNetwork()
    {
        var revision = new GameTypeRevision
        {
            Id = 1,
            ImageReference = "repo/palworld:latest",
            WebHosts =
            [
                new GameTypeWebHost
                {
                    Name = "rcon-web",
                    ContainerPort = 8211,
                    EnabledWhen = "WEB_UI_ENABLED=true"
                }
            ]
        };

        var request = new SaveGameServerRequestDto { ServerId = "srv-1", ServiceName = "palworld-srv-1", GameTypeRevisionId = 1 };
        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "palworld" },
            Revision = revision,
            EffectiveSettings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["WEB_UI_ENABLED"] = "false"
            },
            Result = new GameServerValidationResultDto
            {
                IsValid = true,
                ResolvedWebHosts = [] // Not enabled/resolved yet
            }
        };

        var specBuilder = new GameServerSpecBuilder(new NetworkOptions { NetworkName = null, LoadBalancerNetwork = "traefik-public" });
        var preview = specBuilder.Build(request, resolution);

        var network = Assert.Single(preview.Networks);
        Assert.Equal("traefik-public", network.Name);
    }

    [Fact]
    public void Build_WhenRevisionHasBothUiExtensionAndWebHost_ShouldAttachBothNetworks()
    {
        var revision = new GameTypeRevision
        {
            Id = 1,
            ImageReference = "repo/palworld:latest",
            UiExtensionsJson = "[{\"componentTypeName\":\"GameServer.Web.Components.Server.Extensions.RconTab\",\"title\":\"RCON\"}]",
            WebHosts =
            [
                new GameTypeWebHost
                {
                    Name = "dashboard",
                    ContainerPort = 8080
                }
            ]
        };

        var request = new SaveGameServerRequestDto { ServerId = "srv-1", ServiceName = "palworld-srv-1", GameTypeRevisionId = 1 };
        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "palworld" },
            Revision = revision,
            Result = new GameServerValidationResultDto { IsValid = true }
        };

        var specBuilder = new GameServerSpecBuilder(new NetworkOptions { NetworkName = null, LoadBalancerNetwork = "traefik-public" });
        var preview = specBuilder.Build(request, resolution);

        Assert.Equal(2, preview.Networks.Count);
        Assert.Contains(preview.Networks, n => n.Name == "gameserver-network");
        Assert.Contains(preview.Networks, n => n.Name == "traefik-public");
    }

    [Fact]
    public void Build_WhenRevisionHasMultipleUiExtensions_AndAtLeastOneActive_ShouldAttachGamesNetwork()
    {
        var revision = new GameTypeRevision
        {
            Id = 1,
            ImageReference = "repo/palworld:latest",
            UiExtensionsJson = "[{\"componentTypeName\":\"GameServer.Web.Components.Server.Extensions.RconTab\",\"title\":\"RCON\",\"parameters\":{\"enabledSettingKey\":\"RCON_ENABLED\"}},{\"componentTypeName\":\"GameServer.Web.Components.Server.Extensions.CustomTab\",\"title\":\"Custom\",\"parameters\":{}}]"
        };

        var request = new SaveGameServerRequestDto { ServerId = "srv-1", ServiceName = "palworld-srv-1", GameTypeRevisionId = 1 };
        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "palworld" },
            Revision = revision,
            EffectiveSettings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["RCON_ENABLED"] = "false"
            },
            Result = new GameServerValidationResultDto { IsValid = true }
        };

        var specBuilder = new GameServerSpecBuilder(new NetworkOptions { NetworkName = null });
        var preview = specBuilder.Build(request, resolution);

        var network = Assert.Single(preview.Networks);
        Assert.Equal("gameserver-network", network.Name);
    }

    [Fact]
    public void Build_WhenCustomNetworkNameConfigured_AndUiExtensionActive_ShouldUseConfiguredNetworkName()
    {
        var revision = new GameTypeRevision
        {
            Id = 1,
            ImageReference = "repo/palworld:latest",
            UiExtensionsJson = "[{\"componentTypeName\":\"GameServer.Web.Components.Server.Extensions.RconTab\",\"title\":\"RCON\",\"parameters\":{}}]"
        };

        var request = new SaveGameServerRequestDto { ServerId = "srv-1", ServiceName = "palworld-srv-1", GameTypeRevisionId = 1 };
        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "palworld" },
            Revision = revision,
            Result = new GameServerValidationResultDto { IsValid = true }
        };

        var specBuilder = new GameServerSpecBuilder(new NetworkOptions { NetworkName = "custom-overlay" });
        var preview = specBuilder.Build(request, resolution);

        var network = Assert.Single(preview.Networks);
        Assert.Equal("custom-overlay", network.Name);
    }

    [Fact]
    public void Build_WhenRevisionHasConditionExpression_EvaluatingToTrue_ShouldAttachGamesNetwork()
    {
        var revision = new GameTypeRevision
        {
            Id = 1,
            ImageReference = "repo/gameserver:latest",
            UiExtensionsJson = "[{\"componentTypeName\":\"GameServer.Web.Components.Server.Extensions.ToolTab\",\"title\":\"Tool\",\"parameters\":{\"condition\":\"MODE!=singleplayer\"}}]"
        };

        var request = new SaveGameServerRequestDto { ServerId = "srv-1", ServiceName = "game-srv-1", GameTypeRevisionId = 1 };
        var resolution = new GameServerResolutionContext
        {
            GameType = new GameType { Key = "game" },
            Revision = revision,
            EffectiveSettings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["MODE"] = "multiplayer"
            },
            Result = new GameServerValidationResultDto { IsValid = true }
        };

        var specBuilder = new GameServerSpecBuilder(new NetworkOptions { NetworkName = null });
        var preview = specBuilder.Build(request, resolution);

        var network = Assert.Single(preview.Networks);
        Assert.Equal("gameserver-network", network.Name);
    }
}


