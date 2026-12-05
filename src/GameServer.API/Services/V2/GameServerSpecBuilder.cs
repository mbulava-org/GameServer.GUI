using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Docker.DotNet.Models;
using GameServer.API.Configurations;
using GameServer.Docker.Constants;
using GameServer.API.Dtos.V2;
using GameServer.API.Models.V2;

namespace GameServer.API.Services.V2;

/// <summary>
/// Builds the complete Swarm <see cref="ServiceCreateParameters"/> for a V2 GameServer from an
/// already-resolved <see cref="GameServerResolutionContext"/>.
/// <para>
/// This is the single source of truth for what a deployed service looks like: labels, networks,
/// environment variables, published ports and mounts. It is currently consumed by the deployment
/// preview; <see cref="GameServerDeploymentService"/> will be rewired to it in a follow-up pass.
/// </para>
/// </summary>
public sealed class GameServerSpecBuilder
{
    private static readonly JsonSerializerOptions RawJsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly NetworkOptions _networkOptions;

    public GameServerSpecBuilder(NetworkOptions networkOptions)
    {
        _networkOptions = networkOptions ?? throw new ArgumentNullException(nameof(networkOptions));
    }

    /// <summary>
    /// Builds the Docker Swarm <see cref="ServiceCreateParameters"/> for a save request resolution.
    /// </summary>
    public ServiceCreateParameters BuildCreateParameters(SaveGameServerRequestDto request, GameServerResolutionContext resolution)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(resolution);

        if (resolution.Revision is null)
        {
            throw new InvalidOperationException("The selected GameType revision could not be resolved.");
        }

        var revision = resolution.Revision;
        var gameTypeKey = resolution.GameType?.Key ?? "unknown";
        var serverId = string.IsNullOrWhiteSpace(request.ServerId) ? "<generated-on-save>" : request.ServerId;
        var serviceName = string.IsNullOrWhiteSpace(request.ServiceName)
            ? $"{gameTypeKey}-{serverId}"
            : request.ServiceName;

        var environment = BuildEnvironment(request, resolution);
        var ports = BuildPorts(resolution.Result.ResolvedPorts, resolution.Revision);
        var volumes = BuildVolumes(resolution.Result.ResolvedVolumes, []);
        var labels = BuildLabels(serverId, serviceName, request, resolution);

        var networks = BuildNetworks(resolution);

        DNSConfig? dnsConfig = null;
        if (!string.IsNullOrWhiteSpace(_networkOptions.DNS1))
        {
            dnsConfig = new DNSConfig
            {
                Nameservers = new List<string> { _networkOptions.DNS1.Trim() }
            };
        }

        string? containerUser = null;
        if (string.Equals(resolution.GameType?.Key, "7DaysToDie", StringComparison.OrdinalIgnoreCase))
        {
            var puid = environment.FirstOrDefault(e => string.Equals(e.Key, "PUID", StringComparison.OrdinalIgnoreCase))?.Value;
            var pgid = environment.FirstOrDefault(e => string.Equals(e.Key, "PGID", StringComparison.OrdinalIgnoreCase))?.Value;

            if (!string.IsNullOrWhiteSpace(puid) && !string.IsNullOrWhiteSpace(pgid))
            {
                containerUser = $"{puid}:{pgid}";
            }
            else if (!string.IsNullOrWhiteSpace(puid))
            {
                containerUser = puid;
            }
        }

        return new ServiceCreateParameters
        {
            Service = new ServiceSpec
            {
                Name = serviceName,
                Labels = labels,
                TaskTemplate = new TaskSpec
                {
                    ContainerSpec = new ContainerSpec
                    {
                        Image = !string.IsNullOrWhiteSpace(revision.VersionTag) ? $"{revision.ImageReference}:{revision.VersionTag}" : revision.ImageReference,
                        Labels = labels,
                        Env = environment.Select(entry => $"{entry.Key}={entry.Value}").ToList(),
                        Mounts = volumes.Select(ToMount).ToList(),
                        TTY = revision.EnableTTY,
                        DNSConfig = dnsConfig,
                        User = containerUser,
                        Healthcheck = BuildHealthcheck(revision)
                    },
                    Networks = networks
                        .Select(network => new NetworkAttachmentConfig { Target = network.Name })
                        .ToList(),
                    Resources = BuildResources(revision),
                    Placement = BuildPlacement(revision, volumes)
                },
                EndpointSpec = new EndpointSpec
                {
                    Ports = ports
                        .Where(port => port.Published && port.PublishedPort > 0)
                        .Select(port => new PortConfig
                        {
                            Protocol = port.Protocol,
                            TargetPort = (uint)port.ContainerPort,
                            PublishedPort = (uint)port.PublishedPort,
                            PublishMode = "ingress"
                        })
                        .ToList()
                }
            }
        };
    }

    /// <summary>
    /// Produces the deployment preview for a save request resolution.
    /// </summary>
    public GameServerDeploymentPreviewDto Build(SaveGameServerRequestDto request, GameServerResolutionContext resolution)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(resolution);

        var notices = new List<string>();

        if (resolution.Revision is null)
        {
            notices.Add("The selected GameType revision could not be resolved, so no service spec could be generated.");
            return new GameServerDeploymentPreviewDto
            {
                Issues = resolution.Result.Issues,
                Notices = notices
            };
        }

        var revision = resolution.Revision;
        var gameTypeKey = resolution.GameType?.Key ?? "unknown";
        var serverId = string.IsNullOrWhiteSpace(request.ServerId) ? "<generated-on-save>" : request.ServerId;
        var serviceName = string.IsNullOrWhiteSpace(request.ServiceName)
            ? $"{gameTypeKey}-{serverId}"
            : request.ServiceName;

        var environment = BuildEnvironment(request, resolution);
        var ports = BuildPorts(resolution.Result.ResolvedPorts, resolution.Revision);
        var volumes = BuildVolumes(resolution.Result.ResolvedVolumes, notices);
        var labels = BuildLabels(serverId, serviceName, request, resolution);

        var networks = BuildNetworks(resolution);

        var parameters = BuildCreateParameters(request, resolution);

        if (environment.Count == 0)
        {
            notices.Add("The selected revision defines no settings, so no environment variables will be set.");
        }

        if (ports.Count == 0)
        {
            notices.Add("The selected revision defines no ports.");
        }

        return new GameServerDeploymentPreviewDto
        {
            ServiceName = serviceName,
            ServerId = serverId,
            GameTypeKey = gameTypeKey,
            ImageReference = revision.ImageReference,
            VersionTag = revision.VersionTag,
            EnableTTY = revision.EnableTTY,
            VolumeBindingLayout = request.VolumeBindingLayout,
            Labels = labels,
            Networks = networks,
            EnvironmentVariables = environment,
            Ports = ports,
            Volumes = volumes,
            Issues = resolution.Result.Issues,
            Notices = notices,
            RawServiceSpecJson = JsonSerializer.Serialize(parameters, RawJsonOptions)
        };
    }

    private static List<GameServerPreviewEnvironmentVariableDto> BuildEnvironment(SaveGameServerRequestDto request, GameServerResolutionContext resolution)
    {
        var revision = resolution.Revision;
        if (revision is null)
        {
            return [];
        }

        var tokens = BuildPreviewTokens(request, resolution);

        return revision.SettingDefinitions
            .Where(definition => !string.IsNullOrWhiteSpace(definition.SettingKey))
            .OrderBy(definition => definition.DisplayOrder)
            .ThenBy(definition => definition.SettingKey, StringComparer.OrdinalIgnoreCase)
            .Select(definition =>
            {
                resolution.EffectiveSettings.TryGetValue(definition.SettingKey, out var effectiveValue);

                var dataType = definition.Metadata?.DataType;
                var isServerVariable = string.Equals(dataType, ServerVariableExpander.ServerVariableDataType, StringComparison.OrdinalIgnoreCase);
                var rawValue = effectiveValue;

                if (isServerVariable)
                {
                    effectiveValue = ServerVariableExpander.Resolve(effectiveValue, tokens);
                }

                return new GameServerPreviewEnvironmentVariableDto
                {
                    Key = definition.SettingKey,
                    Value = effectiveValue,
                    RawValue = rawValue,
                    DataType = dataType,
                    Category = definition.Metadata?.Category,
                    IsExpanded = isServerVariable && !string.Equals(rawValue, effectiveValue, StringComparison.Ordinal),
                    UsesDefault = effectiveValue is not null && string.Equals(effectiveValue, definition.DefaultValue, StringComparison.Ordinal)
                };
            })
            .ToList();
    }

    private Dictionary<string, string> BuildLabels(
        string serverId,
        string serviceName,
        SaveGameServerRequestDto request,
        GameServerResolutionContext resolution)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ServiceLabels.Managed] = ServiceLabels.ManagedValue,
            [ServiceLabels.ServerId] = serverId
        };

        var hasEnabledWebHosts = resolution.Result.ResolvedWebHosts.Count > 0;
        if (hasEnabledWebHosts && string.Equals(_networkOptions.LoadBalancerProvider, "traefik", StringComparison.OrdinalIgnoreCase))
        {
            labels["traefik.enable"] = "true";

            if (!string.IsNullOrWhiteSpace(_networkOptions.LoadBalancerNetwork))
            {
                labels["traefik.docker.network"] = _networkOptions.LoadBalancerNetwork;
            }

            var tokens = BuildPreviewTokens(request, resolution);

            foreach (var webHost in resolution.Result.ResolvedWebHosts.OrderBy(h => h.DisplayOrder))
            {
                var containerPort = webHost.ContainerPort ?? 80;
                var rawSegment = !string.IsNullOrWhiteSpace(webHost.PathSegment) ? webHost.PathSegment : webHost.Name;
                var expandedSegment = ServerVariableExpander.Substitute(rawSegment, tokens)?.Trim('/') ?? string.Empty;
                if (string.IsNullOrWhiteSpace(expandedSegment))
                {
                    expandedSegment = $"{serviceName}-{Slugify(webHost.Name)}";
                }

                var hostSlug = Slugify(webHost.Name);
                var routerName = $"{serviceName}-{hostSlug}";
                var pathRewriteMiddlewareName = $"{routerName}-rewrite";
                var bodyRewriteMiddlewareName = $"{routerName}-body-rewrite";

                var middlewareList = new List<string> { pathRewriteMiddlewareName };
                if (_networkOptions.EnableResponseBodyRewrite && !string.IsNullOrWhiteSpace(_networkOptions.ResponseBodyRewritePluginName))
                {
                    middlewareList.Add(bodyRewriteMiddlewareName);

                    var plugin = _networkOptions.ResponseBodyRewritePluginName;
                    labels[$"traefik.http.middlewares.{bodyRewriteMiddlewareName}.plugin.{plugin}.lastModified"] = "true";

                    // Rewrite 0: HTML attributes with path (href, src, action, data-url, data-src, srcset, url)
                    labels[$"traefik.http.middlewares.{bodyRewriteMiddlewareName}.plugin.{plugin}.rewrites[0].regex"] = $"((?:href|src|action|data-url|data-src|srcset|url)=[\"'])/([^/\"'\\s>][^\"'\\s>]*)";
                    labels[$"traefik.http.middlewares.{bodyRewriteMiddlewareName}.plugin.{plugin}.rewrites[0].replacement"] = $"$1/{expandedSegment}/$2";

                    // Rewrite 1: HTML attributes with root slash only (href="/", action="/", etc.)
                    labels[$"traefik.http.middlewares.{bodyRewriteMiddlewareName}.plugin.{plugin}.rewrites[1].regex"] = $"((?:href|src|action|data-url|data-src|srcset|url)=[\"'])/([\"'])";
                    labels[$"traefik.http.middlewares.{bodyRewriteMiddlewareName}.plugin.{plugin}.rewrites[1].replacement"] = $"$1/{expandedSegment}/$2";

                    // Rewrite 2: CSS url(...) references
                    labels[$"traefik.http.middlewares.{bodyRewriteMiddlewareName}.plugin.{plugin}.rewrites[2].regex"] = $"(url\\(\\s*[\"']?)/([^/\"'\\s\\)]*)";
                    labels[$"traefik.http.middlewares.{bodyRewriteMiddlewareName}.plugin.{plugin}.rewrites[2].replacement"] = $"$1/{expandedSegment}/$2";
                }

                // Router configuration on websecure / https
                labels[$"traefik.http.routers.{routerName}.rule"] = $"PathRegexp(`^/{expandedSegment}(/.*)?$`)";
                labels[$"traefik.http.routers.{routerName}.priority"] = _networkOptions.WebHostsRouterPriority.ToString(System.Globalization.CultureInfo.InvariantCulture);
                labels[$"traefik.http.routers.{routerName}.entrypoints"] = _networkOptions.WebHostsAllowedEntryPoint;
                if (!string.IsNullOrWhiteSpace(_networkOptions.CertificateResolverName))
                {
                    labels[$"traefik.http.routers.{routerName}.tls.certresolver"] = _networkOptions.CertificateResolverName;
                }
                labels[$"traefik.http.routers.{routerName}.tls"] = "true";
                labels[$"traefik.http.routers.{routerName}.middlewares"] = string.Join(",", middlewareList);
                labels[$"traefik.http.routers.{routerName}.service"] = routerName;

                // Middleware configuration for incoming URL rewriting
                labels[$"traefik.http.middlewares.{pathRewriteMiddlewareName}.replacepathregex.regex"] = $"^/{expandedSegment}/?(.*)";
                labels[$"traefik.http.middlewares.{pathRewriteMiddlewareName}.replacepathregex.replacement"] = "/$1";

                // Service load balancer port
                labels[$"traefik.http.services.{routerName}.loadbalancer.server.port"] = containerPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        return labels;
    }

    private static string Slugify(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "web";
        }

        var chars = value
            .Trim()
            .ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) ? c : '-')
            .ToArray();

        var slug = string.Concat(chars);
        while (slug.Contains("--", StringComparison.Ordinal))
        {
            slug = slug.Replace("--", "-", StringComparison.Ordinal);
        }

        return slug.Trim('-');
    }

    private static Dictionary<string, string?> BuildPreviewTokens(SaveGameServerRequestDto request, GameServerResolutionContext resolution)
    {
        var gameTypeKey = resolution.GameType?.Key;
        var serverId = string.IsNullOrWhiteSpace(request.ServerId) ? "<generated-on-save>" : request.ServerId;
        var serviceName = string.IsNullOrWhiteSpace(request.ServiceName)
            ? $"{gameTypeKey ?? "unknown"}-{serverId}"
            : request.ServiceName;

        var tokens = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["ServerId"] = serverId,
            ["Id"] = serverId,
            ["Name"] = request.Name,
            ["ServiceName"] = serviceName,
            ["Description"] = request.Description,
            ["Status"] = request.Status,
            ["GameType"] = gameTypeKey,
            ["GameTypeKey"] = gameTypeKey,
            ["RevisionVersionTag"] = resolution.Revision?.VersionTag,
            ["RevisionImageReference"] = resolution.Revision?.ImageReference
        };

        if (resolution.EffectiveSettings != null)
        {
            foreach (var (k, v) in resolution.EffectiveSettings)
            {
                if (!string.IsNullOrWhiteSpace(k) && !tokens.ContainsKey(k))
                {
                    tokens[k] = v;
                }
            }
        }

        return tokens;
    }

    private static List<GameServerPreviewPortDto> BuildPorts(
        IReadOnlyList<GameServerResolvedPortDto> resolvedPorts,
        GameTypeRevision? revision)
    {
        var revisionPorts = revision?.Ports.OrderBy(p => p.DisplayOrder).ToList() ?? [];

        return resolvedPorts
            .OrderBy(port => port.DisplayOrder)
            .Select((resolvedPort, index) =>
            {
                var revisionPort = revisionPorts.FirstOrDefault(p => p.DisplayOrder == resolvedPort.DisplayOrder)
                    ?? (index < revisionPorts.Count ? revisionPorts[index] : null)
                    ?? revisionPorts.FirstOrDefault(p => string.Equals(p.Protocol, resolvedPort.Protocol, StringComparison.OrdinalIgnoreCase));

                var containerPort = resolvedPort.ContainerPort > 0
                    ? resolvedPort.ContainerPort
                    : (revisionPort?.ContainerPort ?? 0);
                var publishedPort = resolvedPort.PublishedPort > 0
                    ? resolvedPort.PublishedPort
                    : (resolvedPort.AdvertisedPort ? containerPort : 0);
                var isPublished = publishedPort > 0;

                return new GameServerPreviewPortDto
                {
                    ContainerPort = containerPort,
                    PublishedPort = publishedPort,
                    Protocol = string.IsNullOrWhiteSpace(resolvedPort.Protocol) ? "tcp" : resolvedPort.Protocol.ToLowerInvariant(),
                    Published = isPublished,
                    PublishMode = isPublished ? "ingress" : "not published",
                    Description = resolvedPort.Description
                };
            })
            .ToList();
    }

    private static List<GameServerPreviewVolumeDto> BuildVolumes(
        IReadOnlyList<GameServerResolvedVolumeDto> resolvedVolumes,
        List<string> notices)
    {
        if (resolvedVolumes.Count == 0)
        {
            notices.Add("Volume/mount resolution is currently unavailable, so no mounts can be previewed. This is expected while mount-type configuration is being validated.");
            return [];
        }

        return resolvedVolumes
            .Select(volume => new GameServerPreviewVolumeDto
            {
                Usage = volume.Usage,
                VolumeName = volume.VolumeName,
                ContainerPath = volume.ContainerPath,
                MountType = volume.MountType,
                ReadOnly = volume.ReadOnly,
                DriverOptionsJson = volume.DriverOptionsJson,
                OwnerUid = volume.OwnerUid,
                OwnerGid = volume.OwnerGid,
                Permissions = volume.Permissions
            })
            .ToList();
    }

    private static Mount ToMount(GameServerPreviewVolumeDto volume)
    {
        var isGluster = string.Equals(volume.MountType, "glusterfs", StringComparison.OrdinalIgnoreCase);
        if (isGluster)
        {
            var hostPath = volume.VolumeName;
            if (!string.IsNullOrWhiteSpace(volume.DriverOptionsJson))
            {
                try
                {
                    var options = JsonSerializer.Deserialize<Dictionary<string, string>>(volume.DriverOptionsJson);
                    if (options != null && options.TryGetValue("hostPath", out var resolvedHostPath) && !string.IsNullOrWhiteSpace(resolvedHostPath))
                    {
                        hostPath = resolvedHostPath;
                    }
                }
                catch { }
            }

            return new Mount
            {
                Type = "bind",
                Source = hostPath,
                Target = volume.ContainerPath,
                ReadOnly = volume.ReadOnly,
                BindOptions = new BindOptions
                {
                    Propagation = "rprivate"
                }
            };
        }

        var mount = new Mount
        {
            Type = string.Equals(volume.MountType, "bind", StringComparison.OrdinalIgnoreCase)
                ? "bind"
                : string.Equals(volume.MountType, "tmpfs", StringComparison.OrdinalIgnoreCase)
                    ? "tmpfs"
                    : "volume",
            Source = volume.VolumeName,
            Target = volume.ContainerPath,
            ReadOnly = volume.ReadOnly
        };

        if (string.IsNullOrWhiteSpace(volume.DriverOptionsJson))
        {
            return mount;
        }

        try
        {
            var options = JsonSerializer.Deserialize<Dictionary<string, string>>(volume.DriverOptionsJson);
            mount.VolumeOptions = new VolumeOptions
            {
                DriverConfig = new Driver
                {
                    Name = "local",
                    Options = options ?? []
                }
            };
        }
        catch (JsonException)
        {
            // Malformed driver options are already surfaced as validation issues.
        }

        return mount;
    }

    private static ResourceRequirements? BuildResources(GameTypeRevision revision)
    {
        var resources = revision.Resources ?? GameTypeResourcesSerializer.ParseModel(revision.ResourcesJson);
        if (resources is null)
        {
            return null;
        }

        SwarmLimit? limits = null;
        if (resources.CpuLimitCores.HasValue || resources.MemoryLimitBytes.HasValue || resources.PidsLimit.HasValue)
        {
            limits = new SwarmLimit
            {
                NanoCPUs = resources.CpuLimitCores.HasValue ? (long)(resources.CpuLimitCores.Value * 1_000_000_000m) : 0,
                MemoryBytes = resources.MemoryLimitBytes.GetValueOrDefault(),
                Pids = resources.PidsLimit.GetValueOrDefault()
            };
        }

        SwarmResources? reservations = null;
        if (resources.CpuReservationCores.HasValue || resources.MemoryReservationBytes.HasValue)
        {
            reservations = new SwarmResources
            {
                NanoCPUs = resources.CpuReservationCores.HasValue ? (long)(resources.CpuReservationCores.Value * 1_000_000_000m) : 0,
                MemoryBytes = resources.MemoryReservationBytes.GetValueOrDefault()
            };
        }

        if (limits is null && reservations is null)
        {
            return null;
        }

        return new ResourceRequirements
        {
            Limits = limits,
            Reservations = reservations
        };
    }

    private static Placement? BuildPlacement(GameTypeRevision revision, IReadOnlyList<GameServerPreviewVolumeDto>? volumes = null)
    {
        var resources = revision.Resources ?? GameTypeResourcesSerializer.ParseModel(revision.ResourcesJson);

        var constraints = resources?.Constraints
            .Where(c => !string.IsNullOrWhiteSpace(c.Target) && !string.IsNullOrWhiteSpace(c.Value))
            .Select(c => $"{c.Target} {c.Operator} {c.Value}".Trim())
            .ToList() ?? new List<string>();

        if (volumes != null)
        {
            foreach (var vol in volumes)
            {
                if (string.Equals(vol.MountType, "glusterfs", StringComparison.OrdinalIgnoreCase))
                {
                    var nodeLabel = "glusterfs";
                    var group = "Group1";
                    if (!string.IsNullOrWhiteSpace(vol.DriverOptionsJson))
                    {
                        try
                        {
                            var options = JsonSerializer.Deserialize<Dictionary<string, string>>(vol.DriverOptionsJson);
                            if (options != null)
                            {
                                if (options.TryGetValue("nodeLabel", out var nl) && !string.IsNullOrWhiteSpace(nl))
                                {
                                    nodeLabel = nl;
                                }
                                if (options.TryGetValue("group", out var grp) && !string.IsNullOrWhiteSpace(grp))
                                {
                                    group = grp;
                                }
                            }
                        }
                        catch { }
                    }

                    var targetConstraint = $"node.labels.{nodeLabel} == {group}";
                    if (!constraints.Any(c => c.StartsWith($"node.labels.{nodeLabel}", StringComparison.OrdinalIgnoreCase)))
                    {
                        constraints.Add(targetConstraint);
                    }
                }
            }
        }

        var preferences = resources?.Preferences
            .Where(p => !string.IsNullOrWhiteSpace(p.Descriptor))
            .Select(p => new global::Docker.DotNet.Models.PlacementPreference
            {
                Spread = new SpreadOver
                {
                    SpreadDescriptor = p.Descriptor
                }
            })
            .ToList() ?? new List<global::Docker.DotNet.Models.PlacementPreference>();

        if (constraints.Count == 0 && preferences.Count == 0 && !(resources?.MaxReplicasPerNode.HasValue ?? false))
        {
            return null;
        }

        return new Placement
        {
            Constraints = constraints.Count > 0 ? constraints : null,
            Preferences = preferences.Count > 0 ? preferences : null,
            MaxReplicas = resources?.MaxReplicasPerNode.GetValueOrDefault() ?? 0
        };
    }

    private static HealthcheckConfig? BuildHealthcheck(GameTypeRevision revision)
    {
        var healthcheck = revision.Healthcheck ?? GameTypeHealthcheckSerializer.ParseModel(revision.HealthcheckJson);
        if (healthcheck is null)
        {
            return null;
        }

        if (healthcheck.Disable)
        {
            return new HealthcheckConfig
            {
                Test = new List<string> { "NONE" }
            };
        }

        List<string>? testList = null;
        if (!string.IsNullOrWhiteSpace(healthcheck.TestCommand))
        {
            var command = healthcheck.TestCommand.Trim();
            if (string.Equals(healthcheck.TestType, "CMD", StringComparison.OrdinalIgnoreCase))
            {
                testList = new List<string> { "CMD", command };
            }
            else
            {
                testList = new List<string> { "CMD-SHELL", command };
            }
        }

        var startPeriod = healthcheck.StartPeriodSeconds.HasValue
            ? (TimeSpan?)TimeSpan.FromSeconds(healthcheck.StartPeriodSeconds.Value)
            : null;

        var interval = healthcheck.IntervalSeconds.HasValue
            ? (TimeSpan?)TimeSpan.FromSeconds(healthcheck.IntervalSeconds.Value)
            : null;

        var timeout = healthcheck.TimeoutSeconds.HasValue
            ? (TimeSpan?)TimeSpan.FromSeconds(healthcheck.TimeoutSeconds.Value)
            : null;

        var startInterval = healthcheck.StartIntervalSeconds.HasValue
            ? (TimeSpan?)TimeSpan.FromSeconds(healthcheck.StartIntervalSeconds.Value)
            : null;

        var retries = healthcheck.Retries;

        if (testList is null && !startPeriod.HasValue && !interval.HasValue && !timeout.HasValue && !startInterval.HasValue && !retries.HasValue)
        {
            return null;
        }

        return new HealthcheckConfig
        {
            Test = testList,
            StartPeriod = startPeriod,
            Interval = interval,
            Timeout = timeout,
            StartInterval = startInterval,
            Retries = retries
        };
    }

    private List<GameServerPreviewNetworkDto> BuildNetworks(GameServerResolutionContext resolution)
    {
        var networks = new List<GameServerPreviewNetworkDto>();

        var hasConfiguredNetwork = !string.IsNullOrWhiteSpace(_networkOptions.NetworkName);
        var hasUiExtensions = HasDefinedUiExtensions(resolution);

        // Attach the GameServer network when configured or required by ANY defined UI extensions.
        // This ensures all services created for that GameType are attached to the same network as the API server and Agents so the WebUI can communicate with them.
        if (hasConfiguredNetwork || hasUiExtensions)
        {
            var networkName = hasConfiguredNetwork
                ? _networkOptions.NetworkName!
                : NetworkOptions.DefaultNetworkName;

            networks.Add(new()
            {
                Name = networkName,
                Driver = "overlay",
                Description = hasUiExtensions && !hasConfiguredNetwork
                    ? "Shared overlay network for UI extension communication."
                    : "Shared overlay network for all managed game server services."
            });
        }

        // Attach the load balancer network when ANY web host is defined for the GameType (or resolved).
        // This ensures services created from that GameType are attached to the LoadBalancer network so the load balancer can properly register new EntryPoint rules to access the container port hosting the WEB UI settings.
        var hasWebHosts = HasDefinedWebHosts(resolution);
        if (hasWebHosts && !string.IsNullOrWhiteSpace(_networkOptions.LoadBalancerNetwork))
        {
            if (!networks.Any(n => string.Equals(n.Name, _networkOptions.LoadBalancerNetwork, StringComparison.OrdinalIgnoreCase)))
            {
                networks.Add(new()
                {
                    Name = _networkOptions.LoadBalancerNetwork,
                    Driver = "overlay",
                    Description = "Load balancer network for reverse proxy discovery of web hosts."
                });
            }
        }

        return networks;
    }

    private static bool HasDefinedUiExtensions(GameServerResolutionContext resolution)
    {
        var revision = resolution.Revision
            ?? resolution.GameType?.Revisions.FirstOrDefault(r => r.Id == resolution.GameType.CurrentRevisionId)
            ?? resolution.GameType?.Revisions.FirstOrDefault();

        var uiExtensionsJson = revision?.UiExtensionsJson;
        if (string.IsNullOrWhiteSpace(uiExtensionsJson))
        {
            return false;
        }

        var descriptors = GameTypeUiExtensionsSerializer.Parse(uiExtensionsJson);
        return descriptors.Count > 0;
    }

    private static bool HasDefinedWebHosts(GameServerResolutionContext resolution)
    {
        if (resolution.Result.ResolvedWebHosts.Count > 0)
        {
            return true;
        }

        var revision = resolution.Revision
            ?? resolution.GameType?.Revisions.FirstOrDefault(r => r.Id == resolution.GameType.CurrentRevisionId)
            ?? resolution.GameType?.Revisions.FirstOrDefault();

        return revision?.WebHosts != null && revision.WebHosts.Count > 0;
    }

    private static bool HasActiveUiExtensions(GameServerResolutionContext resolution)
    {
        var uiExtensionsJson = resolution.Revision?.UiExtensionsJson;
        if (string.IsNullOrWhiteSpace(uiExtensionsJson))
        {
            return false;
        }

        var descriptors = GameTypeUiExtensionsSerializer.Parse(uiExtensionsJson);
        return descriptors.Any(descriptor => IsUiExtensionActive(descriptor, resolution));
    }

    private static bool IsUiExtensionActive(GameTypeUiExtensionDescriptorDto descriptor, GameServerResolutionContext resolution)
    {
        var parameters = new Dictionary<string, string>(descriptor.Parameters ?? [], StringComparer.OrdinalIgnoreCase);

        // If requireEnabled is explicitly set to false/0/no, the extension does not require being enabled (always active)
        if (parameters.TryGetValue("requireEnabled", out var requireEnabled) &&
            (string.Equals(requireEnabled, "false", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(requireEnabled, "0", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(requireEnabled, "no", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // 1. Check explicit enabledSettingKey parameter
        if (parameters.TryGetValue("enabledSettingKey", out var enabledSettingKey) &&
            !string.IsNullOrWhiteSpace(enabledSettingKey))
        {
            var settingValue = GetSettingValue(enabledSettingKey.Trim(), resolution);
            return IsTruthy(settingValue);
        }

        // 2. Check explicit condition / enabledWhen / enabledCondition parameter
        string? conditionExpression = null;
        if (parameters.TryGetValue("enabledWhen", out var ew) && !string.IsNullOrWhiteSpace(ew))
        {
            conditionExpression = ew;
        }
        else if (parameters.TryGetValue("condition", out var c) && !string.IsNullOrWhiteSpace(c))
        {
            conditionExpression = c;
        }
        else if (parameters.TryGetValue("enabledCondition", out var ec) && !string.IsNullOrWhiteSpace(ec))
        {
            conditionExpression = ec;
        }

        if (!string.IsNullOrWhiteSpace(conditionExpression))
        {
            return EvaluateCondition(conditionExpression, resolution);
        }

        // 3. Built-in extension heuristics: PalworldApiTab uses REST_API_ENABLED if defined
        if (descriptor.ComponentTypeName.Contains("PalworldApi", StringComparison.OrdinalIgnoreCase))
        {
            var restApiEnabled = GetSettingValue("REST_API_ENABLED", resolution);
            if (restApiEnabled is not null)
            {
                return IsTruthy(restApiEnabled);
            }
        }

        // 4. No enabled condition present -> active by default
        return true;
    }

    private static string? GetSettingValue(string key, GameServerResolutionContext resolution)
    {
        if (resolution.EffectiveSettings.TryGetValue(key, out var val))
        {
            return val;
        }

        if (resolution.Revision?.SettingDefinitions is not null)
        {
            var def = resolution.Revision.SettingDefinitions.FirstOrDefault(s => string.Equals(s.SettingKey, key, StringComparison.OrdinalIgnoreCase));
            if (def != null)
            {
                return def.DefaultValue;
            }
        }

        return null;
    }

    private static bool EvaluateCondition(string condition, GameServerResolutionContext resolution)
    {
        var trimmed = condition.Trim();
        var isNegated = trimmed.Contains("!=", StringComparison.Ordinal);
        var separator = isNegated ? "!=" : "=";
        var parts = trimmed.Split(separator, 2, StringSplitOptions.TrimEntries);
        if (parts.Length == 2)
        {
            var actualValue = GetSettingValue(parts[0], resolution);
            var matches = string.Equals(actualValue ?? string.Empty, parts[1], StringComparison.OrdinalIgnoreCase);
            return isNegated ? !matches : matches;
        }

        var val = GetSettingValue(trimmed, resolution);
        return IsTruthy(val);
    }

    private static bool IsTruthy(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);
    }
}
