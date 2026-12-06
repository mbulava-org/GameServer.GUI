using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Docker.DotNet.Models;
using GameServer.API.Configurations;
using GameServer.API.Interfaces;

namespace GameServer.API.Services.V2;

/// <summary>
/// Writes and removes per-server Traefik dynamic file-provider YAML files for forwarding
/// TCP and UDP traffic to Windows Agent IP:Port endpoints, and reconciles static entrypoints
/// and published ingress ports on the Traefik Docker Swarm service (triggering a rolling restart
/// whenever entrypoints are added or removed).
/// </summary>
public sealed partial class TraefikWindowsNlbService(
    NetworkOptions networkOptions,
    ILogger<TraefikWindowsNlbService> logger,
    IServiceOperations? serviceOperations = null) : ITraefikWindowsNlbService
{
    public const string ManagedPortsLabelKey = "gameserver.windows.nlb.ports";
    private const string FilePrefix = "windows-server-";
    private const string FileSuffix = ".yml";

    public string BuildDynamicYaml(WindowsNlbRouteSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.ServerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.AgentHost);

        var slug = SanitizeIdentifier(string.IsNullOrWhiteSpace(spec.ServiceName) ? spec.ServerId : spec.ServiceName);
        var host = FormatHost(spec.AgentHost);

        var tcpPorts = spec.Ports
            .Where(p => string.Equals(p.Protocol, "tcp", StringComparison.OrdinalIgnoreCase) && p.NlbPort > 0 && p.TargetPort > 0)
            .OrderBy(p => p.NlbPort)
            .ToList();

        var udpPorts = spec.Ports
            .Where(p => string.Equals(p.Protocol, "udp", StringComparison.OrdinalIgnoreCase) && p.NlbPort > 0 && p.TargetPort > 0)
            .OrderBy(p => p.NlbPort)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine($"# Managed by GameServer.API for Windows server '{SanitizeComment(spec.ServerId)}' -> {host}");

        if (tcpPorts.Count > 0)
        {
            sb.AppendLine("tcp:");
            sb.AppendLine("  routers:");
            foreach (var port in tcpPorts)
            {
                var name = $"win-{slug}-tcp-{port.NlbPort}";
                var entryPoint = FormatEntryPoint(networkOptions.TraefikTcpEntryPointFormat, "tcp-{port}", port.NlbPort);
                sb.AppendLine($"    {name}:");
                sb.AppendLine("      entryPoints:");
                sb.AppendLine($"        - {entryPoint}");
                sb.AppendLine("      rule: \"HostSNI(`*`)\"");
                sb.AppendLine($"      service: {name}");
            }

            sb.AppendLine("  services:");
            foreach (var port in tcpPorts)
            {
                var name = $"win-{slug}-tcp-{port.NlbPort}";
                sb.AppendLine($"    {name}:");
                sb.AppendLine("      loadBalancer:");
                sb.AppendLine("        servers:");
                sb.AppendLine($"          - address: \"{host}:{port.TargetPort}\"");
            }
        }

        if (udpPorts.Count > 0)
        {
            if (tcpPorts.Count > 0)
            {
                sb.AppendLine();
            }

            sb.AppendLine("udp:");
            sb.AppendLine("  routers:");
            foreach (var port in udpPorts)
            {
                var name = $"win-{slug}-udp-{port.NlbPort}";
                var entryPoint = FormatEntryPoint(networkOptions.TraefikUdpEntryPointFormat, "udp-{port}", port.NlbPort);
                sb.AppendLine($"    {name}:");
                sb.AppendLine("      entryPoints:");
                sb.AppendLine($"        - {entryPoint}");
                sb.AppendLine($"      service: {name}");
            }

            sb.AppendLine("  services:");
            foreach (var port in udpPorts)
            {
                var name = $"win-{slug}-udp-{port.NlbPort}";
                sb.AppendLine($"    {name}:");
                sb.AppendLine("      loadBalancer:");
                sb.AppendLine("        servers:");
                sb.AppendLine($"          - address: \"{host}:{port.TargetPort}\"");
            }
        }

        return sb.ToString();
    }

    public async Task<string?> ApplyRouteAsync(WindowsNlbRouteSpec spec, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        cancellationToken.ThrowIfCancellationRequested();

        if (!networkOptions.EnableWindowsNlbForwarding)
        {
            logger.LogDebug("Windows NLB forwarding is disabled in NetworkOptions; skipping Traefik route for server {ServerId}", spec.ServerId);
            return null;
        }

        if (spec.Ports.Count == 0)
        {
            await RemoveRouteAsync(spec.ServerId, cancellationToken).ConfigureAwait(false);
            return null;
        }

        string? targetPath = null;
        if (!string.IsNullOrWhiteSpace(networkOptions.TraefikDynamicConfigDirectory))
        {
            targetPath = ResolveRouteFilePath(spec.ServerId);
            var directory = Path.GetDirectoryName(targetPath)!;
            Directory.CreateDirectory(directory);

            var yaml = BuildDynamicYaml(spec);
            var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";

            try
            {
                await File.WriteAllTextAsync(tempPath, yaml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken).ConfigureAwait(false);
                File.Move(tempPath, targetPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { /* best effort */ }
                }
            }

            logger.LogInformation(
                "Updated Traefik Windows NLB route file '{FilePath}' for server {ServerId} ({PortCount} port(s) -> {AgentHost})",
                targetPath,
                spec.ServerId,
                spec.Ports.Count,
                spec.AgentHost);
        }
        else
        {
            logger.LogWarning(
                "NetworkOptions:TraefikDynamicConfigDirectory is not configured; skipping dynamic YAML write for Windows server {ServerId}",
                spec.ServerId);
        }

        // Reconcile static entryPoints & published ports on the Traefik Swarm service and restart Traefik if changed.
        var desiredKeys = new HashSet<string>(GetActiveNlbPortKeys(), StringComparer.OrdinalIgnoreCase);
        foreach (var p in spec.Ports.Where(p => p.NlbPort > 0))
        {
            var proto = NormalizeProtocol(p.Protocol);
            desiredKeys.Add($"{p.NlbPort}/{proto}");
        }

        await SyncTraefikServiceEntryPointsAsync(desiredKeys, cancellationToken).ConfigureAwait(false);

        return targetPath;
    }

    public async Task RemoveRouteAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        cancellationToken.ThrowIfCancellationRequested();

        if (!string.IsNullOrWhiteSpace(networkOptions.TraefikDynamicConfigDirectory))
        {
            var targetPath = ResolveRouteFilePath(serverId);
            if (File.Exists(targetPath))
            {
                File.Delete(targetPath);
                logger.LogInformation("Removed Traefik Windows NLB route file '{FilePath}' for server {ServerId}", targetPath, serverId);
            }
        }

        // Reconcile Traefik Swarm service to release any managed entrypoints/ports no longer used by active Windows routes.
        var remainingKeys = new HashSet<string>(GetActiveNlbPortKeys(), StringComparer.OrdinalIgnoreCase);
        await SyncTraefikServiceEntryPointsAsync(remainingKeys, cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlySet<string> GetActiveNlbPortKeys(string? excludeServerId = null)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(networkOptions.TraefikDynamicConfigDirectory) ||
            !Directory.Exists(networkOptions.TraefikDynamicConfigDirectory))
        {
            return keys;
        }

        var excludedFileName = !string.IsNullOrWhiteSpace(excludeServerId)
            ? BuildRouteFileName(excludeServerId)
            : null;

        foreach (var file in Directory.EnumerateFiles(networkOptions.TraefikDynamicConfigDirectory, $"{FilePrefix}*{FileSuffix}"))
        {
            if (excludedFileName is not null &&
                string.Equals(Path.GetFileName(file), excludedFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ReadPortKeysFromFile(file, keys);
        }

        return keys;
    }

    public IReadOnlySet<string> GetServerNlbPortKeys(string serverId)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(serverId) ||
            string.IsNullOrWhiteSpace(networkOptions.TraefikDynamicConfigDirectory))
        {
            return keys;
        }

        var path = ResolveRouteFilePath(serverId);
        if (File.Exists(path))
        {
            ReadPortKeysFromFile(path, keys);
        }

        return keys;
    }

    public async Task<bool> RestartTraefikServiceAsync(CancellationToken cancellationToken = default)
    {
        if (serviceOperations is null || string.IsNullOrWhiteSpace(networkOptions.TraefikServiceName))
        {
            logger.LogDebug("Traefik Swarm service restart skipped because TraefikServiceName or IServiceOperations is not configured.");
            return false;
        }

        var service = await ResolveTraefikSwarmServiceAsync(cancellationToken).ConfigureAwait(false);
        if (service is null)
        {
            logger.LogWarning("Could not find Traefik Docker Swarm service '{ServiceName}' to restart.", networkOptions.TraefikServiceName);
            return false;
        }

        var currentForce = service.Spec?.TaskTemplate?.ForceUpdate ?? 0;
        var updateSpec = new ServiceSpec
        {
            Name = service.Spec?.Name ?? networkOptions.TraefikServiceName,
            TaskTemplate = new TaskSpec
            {
                ForceUpdate = currentForce + 1
            }
        };

        await serviceOperations.UpdateServiceAsync(
            service.ID,
            new ServiceUpdateParameters
            {
                Service = updateSpec,
                Version = (long)(service.Version?.Index ?? 0)
            },
            cancellationToken).ConfigureAwait(false);

        logger.LogInformation("Triggered rolling restart of Traefik Swarm service '{ServiceName}' ({ServiceId}).",
            service.Spec?.Name ?? networkOptions.TraefikServiceName, service.ID);
        return true;
    }

    private async Task SyncTraefikServiceEntryPointsAsync(
        IReadOnlySet<string> desiredPortKeys,
        CancellationToken cancellationToken)
    {
        if (!networkOptions.AutoManageTraefikEntryPoints ||
            serviceOperations is null ||
            string.IsNullOrWhiteSpace(networkOptions.TraefikServiceName))
        {
            return;
        }

        SwarmService? service;
        try
        {
            service = await ResolveTraefikSwarmServiceAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning(ex, "Could not reach Docker Swarm manager to reconcile Traefik service '{ServiceName}' entrypoints.", networkOptions.TraefikServiceName);
            return;
        }

        if (service is null)
        {
            logger.LogWarning("Traefik Swarm service '{ServiceName}' was not found; skipping entrypoint sync and restart.", networkOptions.TraefikServiceName);
            return;
        }

        var spec = service.Spec ?? new ServiceSpec { Name = networkOptions.TraefikServiceName };
        var existingLabels = spec.Labels is not null
            ? new Dictionary<string, string>(spec.Labels, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);

        var previouslyManaged = ParseManagedPortKeysLabel(existingLabels);

        var desiredParsed = desiredPortKeys
            .Select(TryParsePortKey)
            .Where(x => x.HasValue)
            .Select(x => x!.Value)
            .OrderBy(x => x.Protocol, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Port)
            .ToList();

        var desiredSet = new HashSet<string>(
            desiredParsed.Select(p => $"{p.Port}/{p.Protocol}"),
            StringComparer.OrdinalIgnoreCase);

        var removedManaged = previouslyManaged
            .Where(k => !desiredSet.Contains(k))
            .Select(TryParsePortKey)
            .Where(x => x.HasValue)
            .Select(x => x!.Value)
            .ToList();

        // Build updated Traefik CLI Args (preserving all non-managed args untouched)
        var removedArgPrefixes = removedManaged
            .Select(p => $"--entrypoints.{FormatEntryPointForProtocol(p.Port, p.Protocol)}.address=")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var updatedArgs = (spec.TaskTemplate?.ContainerSpec?.Args ?? [])
            .Where(arg => !removedArgPrefixes.Any(prefix => arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var argsChanged = updatedArgs.Count != (spec.TaskTemplate?.ContainerSpec?.Args?.Count ?? 0);

        foreach (var (port, protocol) in desiredParsed)
        {
            var entryPoint = FormatEntryPointForProtocol(port, protocol);
            var expectedArg = $"--entrypoints.{entryPoint}.address=:{port}/{protocol}";
            var argPrefix = $"--entrypoints.{entryPoint}.address=";

            var existingIndex = updatedArgs.FindIndex(a => a.StartsWith(argPrefix, StringComparison.OrdinalIgnoreCase));
            if (existingIndex < 0)
            {
                updatedArgs.Add(expectedArg);
                argsChanged = true;
            }
            else if (!string.Equals(updatedArgs[existingIndex], expectedArg, StringComparison.OrdinalIgnoreCase))
            {
                updatedArgs[existingIndex] = expectedArg;
                argsChanged = true;
            }
        }

        // Build updated EndpointSpec.Ports (preserving all non-managed ports untouched)
        var removedPortKeys = new HashSet<string>(
            removedManaged.Select(p => $"{p.Port}/{p.Protocol}"),
            StringComparer.OrdinalIgnoreCase);

        var existingPorts = spec.EndpointSpec?.Ports ?? [];
        var updatedPorts = existingPorts
            .Where(p => !removedPortKeys.Contains($"{p.PublishedPort}/{NormalizeProtocol(p.Protocol)}"))
            .ToList();

        var portsChanged = updatedPorts.Count != existingPorts.Count;

        foreach (var (port, protocol) in desiredParsed)
        {
            var alreadyPublished = updatedPorts.Any(p =>
                p.PublishedPort == (uint)port &&
                string.Equals(NormalizeProtocol(p.Protocol), protocol, StringComparison.OrdinalIgnoreCase));

            if (!alreadyPublished)
            {
                updatedPorts.Add(new PortConfig
                {
                    Protocol = protocol,
                    TargetPort = (uint)port,
                    PublishedPort = (uint)port,
                    PublishMode = "ingress"
                });
                portsChanged = true;
            }
        }

        var sortedDesiredLabel = string.Join(",", desiredParsed.Select(p => $"{p.Port}/{p.Protocol}"));
        var previousLabelValue = existingLabels.TryGetValue(ManagedPortsLabelKey, out var prevVal) ? prevVal : string.Empty;
        var labelChanged = !string.Equals(previousLabelValue, sortedDesiredLabel, StringComparison.OrdinalIgnoreCase);

        if (!argsChanged && !portsChanged && !labelChanged)
        {
            logger.LogDebug(
                "Traefik Swarm service '{ServiceName}' already has all {Count} managed Windows NLB entrypoint(s); no restart needed.",
                service.Spec?.Name ?? networkOptions.TraefikServiceName,
                desiredParsed.Count);
            return;
        }

        if (string.IsNullOrEmpty(sortedDesiredLabel))
        {
            existingLabels.Remove(ManagedPortsLabelKey);
        }
        else
        {
            existingLabels[ManagedPortsLabelKey] = sortedDesiredLabel;
        }

        var currentForce = spec.TaskTemplate?.ForceUpdate ?? 0;
        var updateSpec = new ServiceSpec
        {
            Name = spec.Name ?? networkOptions.TraefikServiceName,
            Labels = existingLabels,
            TaskTemplate = new TaskSpec
            {
                ContainerSpec = new ContainerSpec
                {
                    Args = updatedArgs
                },
                ForceUpdate = currentForce + 1
            },
            EndpointSpec = new EndpointSpec
            {
                Ports = updatedPorts
            }
        };

        await serviceOperations.UpdateServiceAsync(
            service.ID,
            new ServiceUpdateParameters
            {
                Service = updateSpec,
                Version = (long)(service.Version?.Index ?? 0)
            },
            cancellationToken).ConfigureAwait(false);

        logger.LogInformation(
            "Updated Traefik Swarm service '{ServiceName}' ({ServiceId}) entrypoints & published ports ({ManagedPorts}) and triggered rolling restart.",
            spec.Name ?? networkOptions.TraefikServiceName,
            service.ID,
            string.IsNullOrEmpty(sortedDesiredLabel) ? "<none>" : sortedDesiredLabel);
    }

    private async Task<SwarmService?> ResolveTraefikSwarmServiceAsync(CancellationToken cancellationToken)
    {
        var serviceName = networkOptions.TraefikServiceName!.Trim();
        var services = await serviceOperations!.ListServicesAsync(serviceName: serviceName, cancellationToken: cancellationToken).ConfigureAwait(false);
        var match = services?.FirstOrDefault(s => string.Equals(s.Spec?.Name, serviceName, StringComparison.OrdinalIgnoreCase));

        if (match is null)
        {
            // Fallback: list all services and match case-insensitively (handles stack-prefixed or case differences)
            var allServices = await serviceOperations.ListServicesAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            match = allServices?.FirstOrDefault(s => string.Equals(s.Spec?.Name, serviceName, StringComparison.OrdinalIgnoreCase));
        }

        if (match is null)
        {
            return null;
        }

        // Ensure we have full ContainerSpec.Args & Labels if the list response omitted details
        if (match.Spec?.TaskTemplate?.ContainerSpec is null)
        {
            return await serviceOperations.InspectServiceAsync(match.ID, cancellationToken).ConfigureAwait(false);
        }

        return match;
    }

    private void ReadPortKeysFromFile(string file, HashSet<string> keys)
    {
        try
        {
            var content = File.ReadAllText(file);
            foreach (Match match in RouterPortRegex().Matches(content))
            {
                var protocol = match.Groups["proto"].Value.ToLowerInvariant();
                var port = match.Groups["port"].Value;
                keys.Add($"{port}/{protocol}");
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not inspect Traefik NLB file '{File}' for active ports", file);
        }
    }

    private string FormatEntryPointForProtocol(int port, string protocol) =>
        string.Equals(protocol, "udp", StringComparison.OrdinalIgnoreCase)
            ? FormatEntryPoint(networkOptions.TraefikUdpEntryPointFormat, "udp-{port}", port)
            : FormatEntryPoint(networkOptions.TraefikTcpEntryPointFormat, "tcp-{port}", port);

    private static HashSet<string> ParseManagedPortKeysLabel(IDictionary<string, string> labels)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!labels.TryGetValue(ManagedPortsLabelKey, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return set;
        }

        foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parsed = TryParsePortKey(token);
            if (parsed.HasValue)
            {
                set.Add($"{parsed.Value.Port}/{parsed.Value.Protocol}");
            }
        }

        return set;
    }

    private static (int Port, string Protocol)? TryParsePortKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        var parts = key.Split('/', 2, StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) || port <= 0 || port > 65535)
        {
            return null;
        }

        var protocol = NormalizeProtocol(parts[1]);
        return (port, protocol);
    }

    private static string NormalizeProtocol(string? protocol) =>
        string.Equals(protocol, "udp", StringComparison.OrdinalIgnoreCase) ? "udp" : "tcp";

    private string ResolveRouteFilePath(string serverId)
    {
        var baseDir = Path.GetFullPath(networkOptions.TraefikDynamicConfigDirectory!);
        var fileName = BuildRouteFileName(serverId);
        var fullPath = Path.GetFullPath(Path.Combine(baseDir, fileName));

        var normalizedBase = baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(normalizedBase, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("ServerId resolved outside TraefikDynamicConfigDirectory.", nameof(serverId));
        }

        return fullPath;
    }

    public static string BuildRouteFileName(string serverId) => $"{FilePrefix}{SanitizeIdentifier(serverId)}{FileSuffix}";

    private static string FormatEntryPoint(string? template, string fallbackTemplate, int port)
    {
        var effective = string.IsNullOrWhiteSpace(template) ? fallbackTemplate : template.Trim();
        return effective.Replace("{port}", port.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatHost(string agentHost)
    {
        var trimmed = agentHost.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            trimmed = uri.Host;
        }

        // Wrap bare IPv6 literals in brackets for host:port syntax
        if (trimmed.Contains(':') && !trimmed.StartsWith('[') && !trimmed.EndsWith(']'))
        {
            return $"[{trimmed}]";
        }

        return trimmed;
    }

    private static string SanitizeIdentifier(string value)
    {
        var chars = value.Trim().ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) ? c : '-')
            .ToArray();
        var slug = string.Concat(chars);
        while (slug.Contains("--", StringComparison.Ordinal))
        {
            slug = slug.Replace("--", "-", StringComparison.Ordinal);
        }

        slug = slug.Trim('-');
        return string.IsNullOrEmpty(slug) ? "server" : slug;
    }

    private static string SanitizeComment(string value) =>
        value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    [GeneratedRegex(@"^\s+win-[a-z0-9-]+-(?<proto>tcp|udp)-(?<port>\d+):\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex RouterPortRegex();
}
