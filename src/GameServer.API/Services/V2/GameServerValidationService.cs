using System.Text.Json;
using System.Text.RegularExpressions;
using GameServer.API.Configurations;
using GameServer.Docker.Constants;
using GameServer.API.Dtos.V2;
using GameServer.API.Interfaces;
using GameServer.API.Repositories.V2;
using Docker.DotNet.Models;
using GameTypeModel = GameServer.API.Models.V2.GameType;
using GameTypeRevisionModel = GameServer.API.Models.V2.GameTypeRevision;
using GameTypeSettingDefinitionModel = GameServer.API.Models.V2.GameTypeSettingDefinition;
using GameTypeSettingMetadataModel = GameServer.API.Models.V2.GameTypeSettingMetadata;
using GameTypeSettingPortMappingModel = GameServer.API.Models.V2.GameTypeSettingPortMapping;
using GameTypeVolumeModel = GameServer.API.Models.V2.GameTypeVolume;
using GameTypeWebHostModel = GameServer.API.Models.V2.GameTypeWebHost;

namespace GameServer.API.Services.V2;

/// <summary>
/// Validates V2 GameServer save requests and derives effective runtime configuration.
/// </summary>
public sealed class GameServerValidationService
{
    private readonly IGameTypeRepository gameTypeRepository;
    private readonly IServiceOperations serviceOperations;
    private readonly IVolumeSetupResolver volumeSetupResolver;
    private readonly IMountTypeConfigRepository mountTypeConfigRepository;
    private readonly GameServer.API.Configurations.PortAllocation portAllocation;
    private readonly INodeAgentDiscovery? nodeAgentDiscovery;
    private readonly IWindowsAgentOperations? windowsAgentOperations;
    private readonly ISwarmPortAvailabilityService? swarmPortAvailabilityService;

    public GameServerValidationService(
        IGameTypeRepository gameTypeRepository,
        IServiceOperations serviceOperations,
        PortAllocation portAllocation,
        IVolumeSetupResolver volumeSetupResolver,
        IMountTypeConfigRepository mountTypeConfigRepository,
        INodeAgentDiscovery? nodeAgentDiscovery = null,
        IWindowsAgentOperations? windowsAgentOperations = null,
        ISwarmPortAvailabilityService? swarmPortAvailabilityService = null)
    {
        this.gameTypeRepository = gameTypeRepository;
        this.serviceOperations = serviceOperations;
        this.volumeSetupResolver = volumeSetupResolver;
        this.mountTypeConfigRepository = mountTypeConfigRepository;
        this.portAllocation = portAllocation;
        this.nodeAgentDiscovery = nodeAgentDiscovery;
        this.windowsAgentOperations = windowsAgentOperations;
        this.swarmPortAvailabilityService = swarmPortAvailabilityService;
    }

    /// <summary>
    /// Validates a V2 GameServer request and returns effective derived configuration.
    /// </summary>
    public async Task<GameServerValidationResultDto> ValidateAsync(SaveGameServerRequestDto request, CancellationToken cancellationToken = default)
    {
        var resolution = await ResolveAsync(request, cancellationToken).ConfigureAwait(false);
        return resolution.Result;
    }

    /// <summary>
    /// Performs the same work as <see cref="ValidateAsync"/> but also returns the intermediate
    /// resolution context (game type, revision and effective setting values) so callers such as
    /// the deployment preview can build a service spec without duplicating the logic.
    /// </summary>
    public async Task<GameServerResolutionContext> ResolveAsync(SaveGameServerRequestDto request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var issues = new List<GameServerValidationIssueDto>();
        ValidateCoreFields(request, issues);
        ValidateVolumeLayout(request.VolumeBindingLayout, issues);
#pragma warning disable CS0618 // Preserve backwards-compatible validation/echo of legacy DockerVolumeOptions
        var dockerVolumeOptions = request.DockerVolumeOptions;
#pragma warning restore CS0618
        ValidateConfigurationOptions(dockerVolumeOptions, "docker-volume-options", issues);
        ValidateConfigurationOptions(request.NetworkOptions, "network-options", issues);

        var gameTypes = await gameTypeRepository.GetAllAsync(includeInactive: true).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var revisionContext = ResolveRevisionContext(request.GameTypeRevisionId, gameTypes);
        if (revisionContext is null)
        {
            issues.Add(CreateIssue("RevisionNotFound", $"GameTypeRevision '{request.GameTypeRevisionId}' was not found.", "gameTypeRevisionId"));
            return new GameServerResolutionContext
            {
                Result = CreateResult(issues, dockerVolumeOptions, request.NetworkOptions)
            };
        }

        var revision = revisionContext.Revision;
        revision.GameType = revisionContext.GameType;

        var isWindowsGameType = string.Equals(revisionContext.GameType.Type, "windows", StringComparison.OrdinalIgnoreCase);

        var effectiveSettings = BuildEffectiveSettings(request, revision, issues);
        var resolvedPorts = ResolvePorts(revision, request.Ports, effectiveSettings, issues);
        ValidateResolvedPorts(resolvedPorts, request.ServerId, issues, cancellationToken);
        var resolvedVolumes = isWindowsGameType
            ? WindowsServerVolumeResolver.ResolveVolumeDtos(
                request.ServerId ?? Guid.NewGuid().ToString("N"),
                revisionContext.GameType,
                revision,
                effectiveSettings).ToList()
            : await ResolveVolumesAsync(revision, request.ServerId, request.VolumeBindingLayout, effectiveSettings, issues, cancellationToken).ConfigureAwait(false);
        var resolvedWebHosts = ResolveWebHosts(revisionContext.Revision.WebHosts, effectiveSettings, issues);

        await ValidateResolvedPortsAsync(resolvedPorts, request.ServerId, isWindowsGameType, issues, cancellationToken).ConfigureAwait(false);

        return new GameServerResolutionContext
        {
            GameType = revisionContext.GameType,
            Revision = revision,
            EffectiveSettings = effectiveSettings,
            Result = new GameServerValidationResultDto
            {
                IsValid = issues.All(issue => !issue.IsBlocking),
                Issues = issues,
                ResolvedPorts = resolvedPorts,
                ResolvedVolumes = resolvedVolumes,
                ResolvedWebHosts = resolvedWebHosts,
                DockerVolumeOptions = dockerVolumeOptions,
                NetworkOptions = request.NetworkOptions
            }
        };
    }

    private static void ValidateVolumeLayout(string layout, List<GameServerValidationIssueDto> issues)
    {
        ArgumentNullException.ThrowIfNull(issues);

        // An empty/unset layout is treated as the default. Mount behavior is now driven per-volume
        // by each volume's configured MountType, so 'per-volume' is also accepted.
        if (string.IsNullOrWhiteSpace(layout))
        {
            return;
        }

        if (!string.Equals(layout, "standard", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(layout, "local", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(layout, "per-volume", StringComparison.OrdinalIgnoreCase))
        {
            issues.Add(CreateIssue("VolumeLayoutInvalid", "Volume binding layout must be 'standard', 'local', or 'per-volume'.", "volumeBindingLayout"));
        }
    }

    private static void ValidateCoreFields(SaveGameServerRequestDto request, List<GameServerValidationIssueDto> issues)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(issues);

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            issues.Add(CreateIssue("ServerNameRequired", "Server name is required.", "name"));
        }

        if (request.GameTypeRevisionId <= 0)
        {
            issues.Add(CreateIssue("RevisionRequired", "A GameType revision must be selected.", "gameTypeRevisionId"));
        }
    }

    private static void ValidateConfigurationOptions(
        IEnumerable<GameServerConfigurationOptionDto> options,
        string scope,
        List<GameServerValidationIssueDto> issues)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(issues);

        foreach (var option in options)
        {
            if (option.Required && string.IsNullOrWhiteSpace(option.Value))
            {
                var label = string.IsNullOrWhiteSpace(option.DisplayName) ? option.Key : option.DisplayName;
                issues.Add(CreateIssue("ConfigurationOptionRequired", $"Configuration option '{label}' is required.", $"{scope}:{option.Key}"));
            }
        }
    }

    private static RevisionContext? ResolveRevisionContext(int revisionId, IEnumerable<GameTypeModel> gameTypes)
    {
        ArgumentNullException.ThrowIfNull(gameTypes);

        return gameTypes
            .SelectMany(gameType => gameType.Revisions.Select(revision => new RevisionContext(gameType, revision)))
            .FirstOrDefault(context => context.Revision.Id == revisionId);
    }

    private static Dictionary<string, string?> BuildEffectiveSettings(
        SaveGameServerRequestDto request,
        GameTypeRevisionModel revision,
        List<GameServerValidationIssueDto> issues)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(issues);

        var settings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var duplicateKeys = request.Settings
            .Where(setting => !string.IsNullOrWhiteSpace(setting.SettingKey))
            .GroupBy(setting => setting.SettingKey, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();

        foreach (var duplicateKey in duplicateKeys)
        {
            issues.Add(CreateIssue("DuplicateSetting", $"Setting '{duplicateKey}' is defined more than once.", $"settings:{duplicateKey}"));
        }

        foreach (var setting in request.Settings.Where(setting => !string.IsNullOrWhiteSpace(setting.SettingKey)))
        {
            settings[setting.SettingKey] = setting.Value;
        }

        var revisionDefinitions = revision.SettingDefinitions
            .Where(definition => !string.IsNullOrWhiteSpace(definition.SettingKey))
            .ToDictionary(definition => definition.SettingKey, StringComparer.OrdinalIgnoreCase);

        foreach (var requestSetting in request.Settings.Where(setting => !string.IsNullOrWhiteSpace(setting.SettingKey)))
        {
            if (!revisionDefinitions.ContainsKey(requestSetting.SettingKey))
            {
                issues.Add(CreateIssue("UnknownSetting", $"Setting '{requestSetting.SettingKey}' is not defined by the selected GameType revision.", $"settings:{requestSetting.SettingKey}"));
            }
        }

        foreach (var definition in revision.SettingDefinitions)
        {
            if (string.IsNullOrWhiteSpace(definition.SettingKey))
            {
                continue;
            }

            settings.TryGetValue(definition.SettingKey, out var requestValue);
            var effectiveValue = requestValue ?? definition.DefaultValue;
            settings[definition.SettingKey] = effectiveValue;
            ValidateSettingValue(definition, effectiveValue, issues);
        }

        return settings;
    }

    private static void ValidateSettingValue(GameTypeSettingDefinitionModel definition, string? value, List<GameServerValidationIssueDto> issues)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(issues);

        var metadata = definition.Metadata;
        if (metadata is null)
        {
            return;
        }

        var scope = $"settings:{definition.SettingKey}";
        var hasValue = !string.IsNullOrWhiteSpace(value);

        if (metadata.IsRequired && !hasValue)
        {
            issues.Add(CreateIssue("SettingRequired", $"Setting '{definition.SettingKey}' is required.", scope));
            return;
        }

        if (metadata.CannotBeEmpty && !hasValue)
        {
            issues.Add(CreateIssue("SettingEmpty", $"Setting '{definition.SettingKey}' cannot be empty.", scope));
            return;
        }

        if (!hasValue)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(metadata.ValidationPattern))
        {
            try
            {
                if (!Regex.IsMatch(value!, metadata.ValidationPattern))
                {
                    issues.Add(CreateIssue("PatternMismatch", metadata.ValidationMessage ?? $"Setting '{definition.SettingKey}' does not match the required pattern.", scope));
                }
            }
            catch (ArgumentException)
            {
                issues.Add(CreateIssue("PatternInvalid", $"Setting '{definition.SettingKey}' has an invalid validation pattern.", scope));
            }
        }

        switch (NormalizeDataType(metadata.DataType))
        {
            case "boolean":
                if (!bool.TryParse(value, out _))
                {
                    issues.Add(CreateIssue("BooleanInvalid", $"Setting '{definition.SettingKey}' must be true or false.", scope));
                }
                break;
            case "number":
                if (!double.TryParse(value, out _))
                {
                    issues.Add(CreateIssue("NumberInvalid", $"Setting '{definition.SettingKey}' must be numeric.", scope));
                }
                break;
            case "enum":
                ValidateEnumValue(definition.SettingKey, metadata, value!, issues, scope);
                break;
            case "port":
                if (!int.TryParse(value, out var port) || port <= 0 || port > 65535)
                {
                    issues.Add(CreateIssue("PortInvalid", $"Setting '{definition.SettingKey}' must be a valid port between 1 and 65535.", scope));
                }
                break;
        }
    }

    private static void ValidateEnumValue(
        string settingKey,
        GameTypeSettingMetadataModel metadata,
        string value,
        List<GameServerValidationIssueDto> issues,
        string scope)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(issues);
        ArgumentException.ThrowIfNullOrWhiteSpace(settingKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);

        if (string.IsNullOrWhiteSpace(metadata.AllowedValuesJson))
        {
            return;
        }

        try
        {
            var allowedValues = JsonSerializer.Deserialize<List<string>>(metadata.AllowedValuesJson) ?? [];
            if (allowedValues.Count > 0 && allowedValues.All(candidate => !string.Equals(candidate, value, StringComparison.OrdinalIgnoreCase)))
            {
                issues.Add(CreateIssue("EnumInvalid", $"Setting '{settingKey}' must be one of: {string.Join(", ", allowedValues)}.", scope));
            }
        }
        catch (JsonException)
        {
            issues.Add(CreateIssue("EnumMetadataInvalid", $"Setting '{settingKey}' has invalid allowed-values metadata.", scope));
        }
    }

    private static List<GameServerResolvedPortDto> ResolvePorts(
        GameTypeRevisionModel revision,
        IReadOnlyList<GameServerPortDto>? requestPorts,
        IReadOnlyDictionary<string, string?> effectiveSettings,
        List<GameServerValidationIssueDto> issues)
    {
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(effectiveSettings);
        ArgumentNullException.ThrowIfNull(issues);

        var resolvedPorts = revision.Ports
            .OrderBy(port => port.DisplayOrder)
            .Select(port => new GameServerResolvedPortDto
            {
                ContainerPort = port.ContainerPort,
                Protocol = port.Protocol,
                PublishedPort = port.ContainerPort,
                AdvertisedPort = port.AdvertisedPort,
                Description = port.Description,
                DisplayOrder = port.DisplayOrder
            })
            .ToList();

        var portLookup = revision.Ports
            .OrderBy(port => port.DisplayOrder)
            .Select((definition, index) => new { definition, index })
            .ToDictionary(item => BuildPortKey(item.definition.ContainerPort, item.definition.Protocol), item => item.index, StringComparer.OrdinalIgnoreCase);

        if (requestPorts != null)
        {
            foreach (var reqPort in requestPorts)
            {
                if (reqPort.PublishedPort <= 0 || reqPort.PublishedPort > 65535)
                {
                    continue;
                }

                if (portLookup.TryGetValue(BuildPortKey(reqPort.ContainerPort, reqPort.Protocol), out var portIndex))
                {
                    resolvedPorts[portIndex] = resolvedPorts[portIndex] with { PublishedPort = reqPort.PublishedPort };
                }
                else if (resolvedPorts.Count == 1)
                {
                    resolvedPorts[0] = resolvedPorts[0] with { PublishedPort = reqPort.PublishedPort };
                }
            }
        }

        foreach (var definition in revision.SettingDefinitions)
        {
            if (!effectiveSettings.TryGetValue(definition.SettingKey, out var effectiveValue) || string.IsNullOrWhiteSpace(effectiveValue))
            {
                continue;
            }

            var hasPortMappings = definition.Metadata?.PortMappings.Count > 0;
            var isPortType = string.Equals(definition.Metadata?.DataType, "port", StringComparison.OrdinalIgnoreCase)
                || (int.TryParse(definition.DefaultValue, out var dp) && revision.Ports.Any(p => p.ContainerPort == dp));

            if (!hasPortMappings && !isPortType)
            {
                continue;
            }

            if (!int.TryParse(effectiveValue, out var basePort) || basePort <= 0 || basePort > 65535)
            {
                issues.Add(CreateIssue("PortSettingInvalid", $"Setting '{definition.SettingKey}' must resolve to a valid port before mapped ports can be derived.", $"settings:{definition.SettingKey}"));
                continue;
            }

            if (hasPortMappings)
            {
                var primaryMapping = definition.Metadata!.PortMappings.FirstOrDefault(mapping => mapping.MappingRole == GameServer.API.Models.V2.GameTypeSettingPortMappingRole.Primary);
                if (primaryMapping is null)
                {
                    issues.Add(CreateIssue("PrimaryPortMappingMissing", $"Setting '{definition.SettingKey}' must define a primary port mapping.", $"settings:{definition.SettingKey}"));
                    continue;
                }

                foreach (var mapping in definition.Metadata.PortMappings)
                {
                    if (!portLookup.TryGetValue(BuildPortKey(mapping.TargetContainerPort, mapping.TargetProtocol), out var resolvedPortIndex))
                    {
                        var referenceLabel = mapping.MappingRole == GameServer.API.Models.V2.GameTypeSettingPortMappingRole.Related
                            ? "default related port"
                            : "target port";
                        issues.Add(CreateIssue("MappedPortMissing", $"Setting '{definition.SettingKey}' references missing {referenceLabel} '{mapping.TargetContainerPort}/{mapping.TargetProtocol}'.", $"settings:{definition.SettingKey}"));
                        continue;
                    }

                    var derivedPort = DerivePortValue(mapping, primaryMapping, basePort, definition.SettingKey, issues);
                    if (!derivedPort.HasValue)
                    {
                        continue;
                    }

                    resolvedPorts[resolvedPortIndex] = resolvedPorts[resolvedPortIndex] with
                    {
                        ContainerPort = derivedPort.Value,
                        PublishedPort = derivedPort.Value
                    };
                }
            }
            else
            {
                // Direct mapping fallback for port-type setting without explicit PortMappings: map to target revision port
                int? targetIndex = null;
                if (int.TryParse(definition.DefaultValue, out var defPort))
                {
                    if (portLookup.TryGetValue(BuildPortKey(defPort, "tcp"), out var idxTcp))
                    {
                        targetIndex = idxTcp;
                    }
                    else if (portLookup.TryGetValue(BuildPortKey(defPort, "udp"), out var idxUdp))
                    {
                        targetIndex = idxUdp;
                    }
                }

                if (!targetIndex.HasValue && resolvedPorts.Count == 1)
                {
                    targetIndex = 0;
                }

                if (targetIndex.HasValue)
                {
                    resolvedPorts[targetIndex.Value] = resolvedPorts[targetIndex.Value] with
                    {
                        ContainerPort = basePort,
                        PublishedPort = basePort
                    };
                }
            }
        }

        return resolvedPorts;
    }

    private static int? DerivePortValue(
        GameTypeSettingPortMappingModel mapping,
        GameTypeSettingPortMappingModel primaryMapping,
        int basePort,
        string settingKey,
        List<GameServerValidationIssueDto> issues)
    {
        ArgumentNullException.ThrowIfNull(mapping);
        ArgumentNullException.ThrowIfNull(primaryMapping);
        ArgumentNullException.ThrowIfNull(issues);
        ArgumentException.ThrowIfNullOrWhiteSpace(settingKey);

        int derivedPort;
        if (mapping.MappingRole == GameServer.API.Models.V2.GameTypeSettingPortMappingRole.Primary)
        {
            if (mapping.RelationType != GameServer.API.Models.V2.GameTypeSettingPortRelationType.Direct)
            {
                issues.Add(CreateIssue("PrimaryMappingInvalid", $"Setting '{settingKey}' must use a direct relation for the primary mapping.", $"settings:{settingKey}"));
                return null;
            }

            derivedPort = basePort;
        }
        else
        {
            if (!mapping.CalculationValue.HasValue)
            {
                issues.Add(CreateIssue("RelatedMappingInvalid", $"Setting '{settingKey}' must define a calculation value for related mappings.", $"settings:{settingKey}"));
                return null;
            }

            derivedPort = mapping.RelationType switch
            {
                GameServer.API.Models.V2.GameTypeSettingPortRelationType.Offset => basePort + mapping.CalculationValue.Value,
                GameServer.API.Models.V2.GameTypeSettingPortRelationType.Multiplier => basePort * mapping.CalculationValue.Value,
                _ => int.MinValue
            };

            if (derivedPort == int.MinValue)
            {
                issues.Add(CreateIssue("RelatedMappingTypeInvalid", $"Setting '{settingKey}' can only use offset or multiplier related mappings.", $"settings:{settingKey}"));
                return null;
            }
        }

        if (derivedPort <= 0 || derivedPort > 65535)
        {
            issues.Add(CreateIssue("DerivedPortInvalid", $"Setting '{settingKey}' resolves to invalid port '{derivedPort}/{mapping.TargetProtocol}'.", $"settings:{settingKey}"));
            return null;
        }

        return derivedPort;
    }

    private static void ValidateResolvedPorts(
        IReadOnlyList<GameServerResolvedPortDto> resolvedPorts,
        string? currentServerId,
        List<GameServerValidationIssueDto> issues,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resolvedPorts);
        ArgumentNullException.ThrowIfNull(issues);
        cancellationToken.ThrowIfCancellationRequested();

        foreach (var port in resolvedPorts)
        {
            if (port.PublishedPort < 1024 || port.PublishedPort > 65535)
            {
                issues.Add(CreateIssue("ResolvedPortRangeInvalid", $"Published port '{port.PublishedPort}/{port.Protocol}' is outside the allowed range.", $"ports:{port.ContainerPort}/{port.Protocol}"));
            }
        }

        var duplicates = resolvedPorts
            .GroupBy(port => BuildPortKey(port.PublishedPort, port.Protocol), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key);

        foreach (var duplicate in duplicates)
        {
            issues.Add(CreateIssue("ResolvedPortDuplicate", $"Published port '{duplicate}' is duplicated within the server configuration.", $"ports:{duplicate}"));
        }
    }

    private async Task ValidateResolvedPortsAsync(
        IReadOnlyList<GameServerResolvedPortDto> resolvedPorts,
        string? currentServerId,
        bool isWindowsGameType,
        List<GameServerValidationIssueDto> issues,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resolvedPorts);
        ArgumentNullException.ThrowIfNull(issues);
        cancellationToken.ThrowIfCancellationRequested();

        if (isWindowsGameType)
        {
            await ValidateWindowsResolvedPortsAsync(resolvedPorts, currentServerId, issues, cancellationToken).ConfigureAwait(false);
            return;
        }

        var occupiedPorts = await GetOccupiedPortsAsync(currentServerId, cancellationToken).ConfigureAwait(false);

        foreach (var port in resolvedPorts)
        {
            var scope = $"ports:{port.ContainerPort}/{port.Protocol}";
            if (port.PublishedPort < portAllocation.StartPort || port.PublishedPort > portAllocation.EndPort)
            {
                issues.Add(CreateIssue("PortOutsideAllocationRange", $"Published port '{port.PublishedPort}/{port.Protocol}' is outside the configured allocation range ({portAllocation.StartPort}-{portAllocation.EndPort}).", scope));
                continue;
            }

            if (portAllocation.IsPortReserved(port.PublishedPort))
            {
                issues.Add(CreateIssue("PortReserved", $"Published port '{port.PublishedPort}/{port.Protocol}' is in the reserved ports range and cannot be allocated.", scope));
                continue;
            }

            if (occupiedPorts.Contains(BuildPortKey(port.PublishedPort, port.Protocol)))
            {
                issues.Add(CreateIssue("PortUnavailable", $"Published port '{port.PublishedPort}/{port.Protocol}' is already in use by another managed server.", scope));
            }
        }
    }

    private async Task ValidateWindowsResolvedPortsAsync(
        IReadOnlyList<GameServerResolvedPortDto> resolvedPorts,
        string? currentServerId,
        List<GameServerValidationIssueDto> issues,
        CancellationToken cancellationToken)
    {
        // 1. Check Docker Swarm + NLB occupied ports (restricted to available Swarm ports).
        HashSet<string> swarmOccupiedPorts;
        if (swarmPortAvailabilityService is not null)
        {
            swarmOccupiedPorts = await swarmPortAvailabilityService.GetOccupiedSwarmPortKeysAsync(currentServerId, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            try
            {
                swarmOccupiedPorts = await GetOccupiedPortsAsync(currentServerId, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                swarmOccupiedPorts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
        }

        // 2. Check target ports on the Windows Agent host (UDP uses NLB port == Windows port; TCP uses target/container port).
        var windowsHostOccupiedPorts = await GetWindowsOccupiedPortsAsync(resolvedPorts, currentServerId, cancellationToken).ConfigureAwait(false);

        foreach (var port in resolvedPorts)
        {
            var protocol = string.Equals(port.Protocol, "udp", StringComparison.OrdinalIgnoreCase) ? "udp" : "tcp";
            var isUdp = protocol == "udp";
            var scope = $"ports:{port.ContainerPort}/{protocol}";

            if (port.PublishedPort < portAllocation.StartPort || port.PublishedPort > portAllocation.EndPort)
            {
                issues.Add(CreateIssue("PortOutsideAllocationRange", $"Published port '{port.PublishedPort}/{protocol}' is outside the configured Docker Swarm allocation range ({portAllocation.StartPort}-{portAllocation.EndPort}).", scope));
                continue;
            }

            if (portAllocation.IsPortReserved(port.PublishedPort))
            {
                issues.Add(CreateIssue("PortReserved", $"Published port '{port.PublishedPort}/{protocol}' is in the reserved ports range and cannot be allocated.", scope));
                continue;
            }

            if (swarmOccupiedPorts.Contains(BuildPortKey(port.PublishedPort, protocol)))
            {
                issues.Add(CreateIssue("PortUnavailable", $"Published port '{port.PublishedPort}/{protocol}' is already in use on Docker Swarm or another Windows NLB route.", scope));
            }

            if (isUdp)
            {
                if (port.ContainerPort > 0 && port.PublishedPort > 0 && port.ContainerPort != port.PublishedPort)
                {
                    issues.Add(CreateIssue(
                        "WindowsUdpPortMismatch",
                        $"UDP port '{port.PublishedPort}/udp' on a Windows Agent server must match between the NLB and Windows host (NLB {port.PublishedPort} != Windows target {port.ContainerPort}).",
                        scope));
                    continue;
                }

                if (windowsHostOccupiedPorts.Contains(BuildPortKey(port.PublishedPort, "udp")))
                {
                    issues.Add(CreateIssue(
                        "PortUnavailable",
                        $"UDP port '{port.PublishedPort}/udp' is already in use on the Windows Agent host.",
                        scope));
                }
            }
            else
            {
                var targetWindowsPort = port.ContainerPort > 0 ? port.ContainerPort : port.PublishedPort;
                if (windowsHostOccupiedPorts.Contains(BuildPortKey(targetWindowsPort, "tcp")))
                {
                    issues.Add(CreateIssue(
                        "WindowsHostTcpPortWillRemap",
                        $"TCP target port '{targetWindowsPort}/tcp' is currently in use on the Windows Agent host; NLB port '{port.PublishedPort}/tcp' will forward to an alternate available TCP port on the Windows Agent during deployment.",
                        scope,
                        isBlocking: false));
                }
            }
        }
    }

    private async Task<HashSet<string>> GetWindowsOccupiedPortsAsync(
        IReadOnlyList<GameServerResolvedPortDto> resolvedPorts,
        string? currentServerId,
        CancellationToken cancellationToken)
    {
        var occupiedPorts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (nodeAgentDiscovery is null || windowsAgentOperations is null || resolvedPorts.Count == 0)
        {
            return occupiedPorts;
        }

        try
        {
            var allAgents = await nodeAgentDiscovery.DiscoverAgentsAsync().ConfigureAwait(false);
            var winAgent = allAgents.FirstOrDefault(a =>
                string.Equals(a.HostType, "windows", StringComparison.OrdinalIgnoreCase) && a.IsHealthy);
            if (winAgent is null)
            {
                return occupiedPorts;
            }

            // If this server is already running on the Windows Agent, skip live host port checks so editing doesn't conflict with itself.
            if (!string.IsNullOrWhiteSpace(currentServerId))
            {
                var runningInfo = await windowsAgentOperations.GetServerInfoAsync(winAgent.InternalUrl, currentServerId, cancellationToken).ConfigureAwait(false);
                if (runningInfo is not null && string.Equals(runningInfo.Status, "Running", StringComparison.OrdinalIgnoreCase))
                {
                    return occupiedPorts;
                }
            }

            var portsToCheck = resolvedPorts
                .Select(p =>
                {
                    var proto = string.Equals(p.Protocol, "udp", StringComparison.OrdinalIgnoreCase) ? "udp" : "tcp";
                    var targetPort = proto == "udp"
                        ? p.PublishedPort
                        : (p.ContainerPort > 0 ? p.ContainerPort : p.PublishedPort);
                    return (targetPort, proto);
                })
                .Where(x => x.targetPort > 0)
                .Distinct()
                .ToList();

            var usages = await windowsAgentOperations.CheckPortsBatchAsync(winAgent.InternalUrl, portsToCheck, cancellationToken).ConfigureAwait(false);
            foreach (var usage in (usages ?? []).Where(u => u.IsInUse))
            {
                occupiedPorts.Add(BuildPortKey(usage.Port, usage.Protocol));
            }
        }
        catch
        {
            // Best effort: do not fail validation if the Windows Agent port probe is unreachable.
        }

        return occupiedPorts;
    }

    /// <summary>
    /// Builds the set of published ports currently occupied by other managed services.
    /// Ports belonging to <paramref name="currentServerId"/> are excluded so a server does
    /// not conflict with itself when its configuration is edited.
    /// </summary>
    private async Task<HashSet<string>> GetOccupiedPortsAsync(string? currentServerId, CancellationToken cancellationToken)
    {
        var services = await serviceOperations.ListServicesAsync($"{ServiceLabels.Managed}={ServiceLabels.ManagedValue}", cancellationToken: cancellationToken).ConfigureAwait(false);
        var occupiedPorts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (services is not null)
        {
            foreach (var service in services)
            {
                var serviceServerId = TryGetServiceServerId(service);
            if (!string.IsNullOrWhiteSpace(currentServerId)
                && string.Equals(serviceServerId, currentServerId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var endpointPort in service.Endpoint?.Ports ?? [])
            {
                if (endpointPort.PublishedPort.HasValue)
                {
                    occupiedPorts.Add(BuildPortKey((int)endpointPort.PublishedPort.Value, endpointPort.Protocol));
                }
            }
        }
        }

        return occupiedPorts;
    }

    /// <summary>
    /// Performs a lightweight, point-in-time availability check for individual published ports.
    /// Used by the Create/Edit Server editor to validate port changes as they are made without
    /// running a full validation pass.
    /// </summary>
    public async Task<GameServerPortAvailabilityResultDto> CheckPortAvailabilityAsync(
        GameServerPortAvailabilityRequestDto request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var results = new List<GameServerPortAvailabilityDto>();
        if (request.Ports.Count == 0)
        {
            return new GameServerPortAvailabilityResultDto { Ports = results };
        }

        var occupiedPorts = await GetOccupiedPortsAsync(request.ServerId, cancellationToken).ConfigureAwait(false);
        var requestedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var duplicateKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var port in request.Ports)
        {
            if (!requestedKeys.Add(BuildPortKey(port.Port, port.Protocol)))
            {
                duplicateKeys.Add(BuildPortKey(port.Port, port.Protocol));
            }
        }

        foreach (var port in request.Ports)
        {
            var key = BuildPortKey(port.Port, port.Protocol);

            var (isAvailable, reason) =
                port.Port < portAllocation.StartPort || port.Port > portAllocation.EndPort
                    ? (false, $"Port '{key}' is outside the configured allocation range ({portAllocation.StartPort}-{portAllocation.EndPort}).")
                    : portAllocation.IsPortReserved(port.Port)
                        ? (false, $"Port '{key}' is in the reserved ports range and cannot be allocated.")
                        : duplicateKeys.Contains(key)
                            ? (false, $"Port '{key}' is used more than once by this server.")
                            : occupiedPorts.Contains(key)
                                ? (false, $"Port '{key}' is already in use by another managed server.")
                                : (true, (string?)null);

            results.Add(new GameServerPortAvailabilityDto
            {
                PortId = port.PortId,
                Port = port.Port,
                Protocol = port.Protocol,
                IsAvailable = isAvailable,
                Reason = reason
            });
        }

                    return new GameServerPortAvailabilityResultDto { Ports = results };
                }

    private async Task<List<GameServerResolvedVolumeDto>> ResolveVolumesAsync(
        GameTypeRevisionModel revision,
        string? serverId,
        string layout,
        IReadOnlyDictionary<string, string?> effectiveSettings,
        List<GameServerValidationIssueDto> issues,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(effectiveSettings);
        ArgumentNullException.ThrowIfNull(issues);

        var result = new List<GameServerResolvedVolumeDto>();
        var containerPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Mount types are validated against the configured MountTypeConfig entries so that any
        // provisioned mount type (e.g. 'nfs') is accepted rather than a hardcoded allowlist.
        var configuredMountTypes = await mountTypeConfigRepository.GetAllAsync(cancellationToken).ConfigureAwait(false);
        var knownMountTypes = new HashSet<string>(
            (configuredMountTypes ?? Array.Empty<GameServer.API.Models.V2.MountTypeConfig>()).Select(config => config.Key),
            StringComparer.OrdinalIgnoreCase);

        foreach (var definition in revision.Volumes)
        {
            ValidateVolumeDefinition(definition, revision.Volumes, knownMountTypes, issues);
        }

        IReadOnlyList<GameServer.API.Services.V2.VolumeSetupResolution> resolvedSnapshots;
        try
        {
            resolvedSnapshots = await volumeSetupResolver.ResolveForCreateAsync(
                serverId ?? Guid.NewGuid().ToString("N"),
                revision.GameType?.Key ?? "unknown",
                revision.Volumes,
                layout,
                driverOverrides: null,
                settingValues: effectiveSettings,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // Mount-type configuration could not be resolved (for example, a referenced mount
            // type is missing). Skip resolved-volume output rather than failing validation.
            return result;
        }

        if (resolvedSnapshots is not null)
        {
            foreach (var resolution in resolvedSnapshots)
            {
                var volume = resolution.Snapshot;
            if (!containerPaths.Add(volume.ContainerPath))
            {
                issues.Add(CreateIssue(
                    "VolumeContainerPathDuplicate",
                    $"Container path '{volume.ContainerPath}' is defined more than once.",
                    $"volumes:{volume.ContainerPath}"));
                continue;
            }

            result.Add(new GameServerResolvedVolumeDto
            {
                Usage = volume.Usage,
                VolumeName = volume.VolumeName,
                ContainerPath = volume.ContainerPath,
                MountType = volume.MountType.ToString().ToLowerInvariant(),
                ReadOnly = volume.ReadOnly,
                TargetType = volume.TargetType,
                DriverOptionsJson = volume.DriverOptionsJson,
                OwnerUid = resolution.Provisioning.OwnerUid,
                OwnerGid = resolution.Provisioning.OwnerGid,
                Permissions = resolution.Provisioning.Permissions,
                IsProvisioned = volume.IsProvisioned,
                CreatedAt = volume.CreatedAt
            });
        }
        }

        return result;
    }

    private static void ValidateVolumeDefinition(
        GameTypeVolumeModel definition,
        IReadOnlyList<GameTypeVolumeModel> allDefinitions,
        IReadOnlySet<string> knownMountTypes,
        List<GameServerValidationIssueDto> issues)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(allDefinitions);
        ArgumentNullException.ThrowIfNull(knownMountTypes);
        ArgumentNullException.ThrowIfNull(issues);

        var scope = $"volumes:{definition.Source}";

        if (string.IsNullOrWhiteSpace(definition.Source))
        {
            issues.Add(CreateIssue("VolumeSourceRequired", "Volume container path is required.", scope));
            return;
        }

        if (!string.IsNullOrWhiteSpace(definition.MountType) && knownMountTypes.Count > 0 && !knownMountTypes.Contains(definition.MountType))
        {
            issues.Add(CreateIssue("VolumeMountTypeInvalid", $"Mount type '{definition.MountType}' is not supported.", $"{scope}:mountType", isBlocking: false));
        }

        if (!string.IsNullOrWhiteSpace(definition.Permissions)
            && !Regex.IsMatch(definition.Permissions, "^[0-7]{3,4}$"))
        {
            issues.Add(CreateIssue("VolumePermissionsInvalid", "Permissions must be a 3 or 4 digit octal value (e.g. 0755).", scope, isBlocking: false));
        }

        if (!definition.Required && allDefinitions.Count(v => v.Required) == 0 && allDefinitions.Count == 1)
        {
            // Edge guard: if the only volume is optional, treat it as a warning; likely misconfiguration.
            issues.Add(CreateIssue("VolumeOptionalOnly", "At least one volume should be required for the server to persist state.", scope, isBlocking: false));
        }
    }

    private static List<GameServerResolvedWebHostDto> ResolveWebHosts(
        IEnumerable<GameTypeWebHostModel> webHosts,
        IReadOnlyDictionary<string, string?> effectiveSettings,
        List<GameServerValidationIssueDto> issues)
    {
        ArgumentNullException.ThrowIfNull(webHosts);
        ArgumentNullException.ThrowIfNull(effectiveSettings);
        ArgumentNullException.ThrowIfNull(issues);

        var resolved = new List<GameServerResolvedWebHostDto>();
        foreach (var webHost in webHosts.OrderBy(host => host.DisplayOrder))
        {
            if (!IsWebHostEnabled(webHost, effectiveSettings))
            {
                continue;
            }

            int? resolvedPort = null;
            if (!string.IsNullOrWhiteSpace(webHost.ContainerPortVariable))
            {
                if (effectiveSettings.TryGetValue(webHost.ContainerPortVariable, out var configuredValue)
                    && int.TryParse(configuredValue, out var parsedPort)
                    && parsedPort > 0
                    && parsedPort <= 65535)
                {
                    resolvedPort = parsedPort;
                }
                else if (webHost.ContainerPort.HasValue && webHost.ContainerPort.Value > 0 && webHost.ContainerPort.Value <= 65535)
                {
                    // Fall back to static ContainerPort if setting variable is not yet populated or invalid
                    resolvedPort = webHost.ContainerPort.Value;
                }
                else
                {
                    issues.Add(CreateIssue("WebHostPortInvalid", $"Web Host '{webHost.Name}' requires a valid port from setting '{webHost.ContainerPortVariable}'.", $"webHosts:{webHost.Name}"));
                    continue;
                }
            }
            else
            {
                resolvedPort = webHost.ContainerPort;
            }

            if (!resolvedPort.HasValue)
            {
                issues.Add(CreateIssue("WebHostPortMissing", $"Web Host '{webHost.Name}' must define a fixed port or port variable.", $"webHosts:{webHost.Name}"));
                continue;
            }

            resolved.Add(new GameServerResolvedWebHostDto
            {
                Name = webHost.Name,
                Description = webHost.Description,
                PathSegment = webHost.PathSegment,
                ContainerPort = resolvedPort,
                ContainerPortVariable = webHost.ContainerPortVariable,
                EnabledWhen = webHost.EnabledWhen,
                DisplayOrder = webHost.DisplayOrder
            });
        }

        return resolved;
    }

    private static bool IsWebHostEnabled(GameTypeWebHostModel webHost, IReadOnlyDictionary<string, string?> effectiveSettings)
    {
        ArgumentNullException.ThrowIfNull(webHost);
        ArgumentNullException.ThrowIfNull(effectiveSettings);

        if (string.IsNullOrWhiteSpace(webHost.EnabledWhen))
        {
            return true;
        }

        var condition = webHost.EnabledWhen.Trim();
        var isNegated = condition.Contains("!=", StringComparison.Ordinal);
        var separator = isNegated ? "!=" : "=";
        var parts = condition.Split(separator, 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
        {
            return false;
        }

        effectiveSettings.TryGetValue(parts[0], out var actualValue);
        var matches = string.Equals(actualValue ?? string.Empty, parts[1], StringComparison.OrdinalIgnoreCase);
        return isNegated ? !matches : matches;
    }

    private static GameServerValidationIssueDto CreateIssue(string code, string message, string scope, bool isBlocking = true)
    {
        return new GameServerValidationIssueDto
        {
            Code = code,
            Message = message,
            Scope = scope,
            Severity = isBlocking ? "Error" : "Warning",
            IsBlocking = isBlocking
        };
    }

    private static string NormalizeDataType(string? dataType)
    {
        return string.IsNullOrWhiteSpace(dataType) ? string.Empty : dataType.Trim().ToLowerInvariant();
    }

    private static string BuildPortKey(int port, string? protocol)
    {
        return $"{port}/{(protocol ?? string.Empty).Trim().ToLowerInvariant()}";
    }

    private static string? TryGetServiceServerId(SwarmService service)
    {
        ArgumentNullException.ThrowIfNull(service);
        return service.Spec?.Labels is not null && service.Spec.Labels.TryGetValue(ServiceLabels.ServerId, out var serverId)
            ? serverId
            : null;
    }

    private static GameServerValidationResultDto CreateResult(
        List<GameServerValidationIssueDto> issues,
        List<GameServerConfigurationOptionDto> dockerVolumeOptions,
        List<GameServerConfigurationOptionDto> networkOptions)
    {
        return new GameServerValidationResultDto
        {
            IsValid = issues.All(issue => !issue.IsBlocking),
            Issues = issues,
            ResolvedPorts = [],
            ResolvedVolumes = [],
            ResolvedWebHosts = [],
            DockerVolumeOptions = dockerVolumeOptions,
            NetworkOptions = networkOptions
        };
    }

    private sealed record RevisionContext(GameTypeModel GameType, GameTypeRevisionModel Revision);
}

/// <summary>
/// Intermediate resolution output shared between validation and deployment preview.
/// </summary>
public sealed record GameServerResolutionContext
{
    public GameTypeModel? GameType { get; init; }

    public GameTypeRevisionModel? Revision { get; init; }

    public IReadOnlyDictionary<string, string?> EffectiveSettings { get; init; } =
        new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

    public GameServerValidationResultDto Result { get; init; } = new();
}
