using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using GameServer.API.Configurations;
using GameServer.API.Interfaces;

namespace GameServer.API.Services.V2;

/// <summary>
/// Writes and removes per-server Traefik dynamic file-provider YAML files for forwarding
/// TCP and UDP traffic to Windows Agent IP:Port endpoints.
/// </summary>
public sealed partial class TraefikWindowsNlbService(
    NetworkOptions networkOptions,
    ILogger<TraefikWindowsNlbService> logger) : ITraefikWindowsNlbService
{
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

        if (string.IsNullOrWhiteSpace(networkOptions.TraefikDynamicConfigDirectory))
        {
            logger.LogWarning(
                "NetworkOptions:TraefikDynamicConfigDirectory is not configured; cannot write Traefik NLB forwarding file for Windows server {ServerId}",
                spec.ServerId);
            return null;
        }

        if (spec.Ports.Count == 0)
        {
            await RemoveRouteAsync(spec.ServerId, cancellationToken).ConfigureAwait(false);
            return null;
        }

        var targetPath = ResolveRouteFilePath(spec.ServerId);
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

        return targetPath;
    }

    public Task RemoveRouteAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(networkOptions.TraefikDynamicConfigDirectory))
        {
            return Task.CompletedTask;
        }

        var targetPath = ResolveRouteFilePath(serverId);
        if (File.Exists(targetPath))
        {
            File.Delete(targetPath);
            logger.LogInformation("Removed Traefik Windows NLB route file '{FilePath}' for server {ServerId}", targetPath, serverId);
        }

        return Task.CompletedTask;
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

        return keys;
    }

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
