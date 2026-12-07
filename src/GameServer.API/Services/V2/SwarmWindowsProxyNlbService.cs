using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Docker.DotNet.Models;
using GameServer.API.Configurations;
using GameServer.API.Interfaces;

namespace GameServer.API.Services.V2;

/// <summary>
/// Manages lightweight per-server Docker Swarm TCP/UDP stream proxy services (<c>winproxy-{serverId}</c>)
/// using <c>nginx:alpine</c> to forward Swarm ingress ports to Windows Agent host endpoints.
/// Never modifies or restarts Traefik, isolating each Windows game server's lifecycle and ports.
/// </summary>
public sealed partial class SwarmWindowsProxyNlbService(
    NetworkOptions networkOptions,
    ILogger<SwarmWindowsProxyNlbService> logger,
    IServiceOperations? serviceOperations = null) : ITraefikWindowsNlbService
{
    public const string ProxyLabelKey = "gameserver.windows.proxy";
    public const string ProxyServerIdLabelKey = "gameserver.windows.proxy.server_id";
    public const string ManagedPortsLabelKey = TraefikWindowsNlbService.ManagedPortsLabelKey;
    private const string NginxConfigEnvKey = "NGINX_CONF";

    private readonly ConcurrentDictionary<string, HashSet<string>> _activeRoutes = new(StringComparer.OrdinalIgnoreCase);

    public string GetProxyServiceName(string serverId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        var prefix = string.IsNullOrWhiteSpace(networkOptions.WindowsProxyServicePrefix)
            ? "winproxy-"
            : networkOptions.WindowsProxyServicePrefix.Trim();
        var sanitized = SanitizeIdentifier(serverId);
        var combined = $"{prefix}{sanitized}";
        return combined.Length <= 63 ? combined : combined[..63].TrimEnd('-');
    }

    /// <summary>
    /// Renders the <c>nginx.conf</c> stream configuration for the given Windows server route specification.
    /// </summary>
    public string BuildNginxStreamConfig(WindowsNlbRouteSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.ServerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.AgentHost);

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
        sb.AppendLine("worker_processes auto;");
        sb.AppendLine("error_log /dev/stderr warn;");
        sb.AppendLine("pid /tmp/nginx.pid;");
        sb.AppendLine();
        sb.AppendLine("events {");
        sb.AppendLine("    worker_connections 2048;");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("stream {");

        foreach (var port in tcpPorts)
        {
            sb.AppendLine("    server {");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"        listen {port.NlbPort};"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"        proxy_pass {host}:{port.TargetPort};"));
            sb.AppendLine("        proxy_connect_timeout 10s;");
            sb.AppendLine("        proxy_timeout 10m;");
            sb.AppendLine("    }");
        }

        foreach (var port in udpPorts)
        {
            sb.AppendLine("    server {");
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"        listen {port.NlbPort} udp reuseport;"));
            sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"        proxy_pass {host}:{port.TargetPort};"));
            sb.AppendLine("        proxy_timeout 120s;");
            sb.AppendLine("    }");
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    public string BuildDynamicYaml(WindowsNlbRouteSpec spec) => BuildNginxStreamConfig(spec);

    public async Task<string?> ApplyRouteAsync(WindowsNlbRouteSpec spec, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        cancellationToken.ThrowIfCancellationRequested();

        if (!networkOptions.EnableWindowsNlbForwarding)
        {
            logger.LogDebug("Windows NLB forwarding is disabled in NetworkOptions; skipping Swarm proxy for server {ServerId}", spec.ServerId);
            return null;
        }

        var validPorts = spec.Ports
            .Where(p => p.NlbPort > 0 && p.TargetPort > 0 &&
                (string.Equals(p.Protocol, "tcp", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(p.Protocol, "udp", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (validPorts.Count == 0)
        {
            await RemoveRouteAsync(spec.ServerId, cancellationToken).ConfigureAwait(false);
            return null;
        }

        var portKeys = new HashSet<string>(
            validPorts.Select(p => $"{p.NlbPort}/{p.Protocol.ToLowerInvariant()}"),
            StringComparer.OrdinalIgnoreCase);

        if (serviceOperations is null)
        {
            logger.LogWarning(
                "IServiceOperations is unavailable; cannot create Swarm proxy service for Windows server {ServerId}",
                spec.ServerId);
            _activeRoutes[spec.ServerId] = portKeys;
            return null;
        }

        var proxyServiceName = GetProxyServiceName(spec.ServerId);
        var normalizedHost = FormatHost(spec.AgentHost);
        var normalizedSpec = spec with { AgentHost = normalizedHost, Ports = validPorts };
        var nginxConf = BuildNginxStreamConfig(normalizedSpec);
        var desiredSpec = BuildProxyServiceSpec(proxyServiceName, normalizedSpec, nginxConf, portKeys);

        var existingServices = await serviceOperations
            .ListServicesAsync(serviceName: proxyServiceName, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        var existing = existingServices?.FirstOrDefault(s =>
            string.Equals(s.Spec?.Name, proxyServiceName, StringComparison.OrdinalIgnoreCase));

        if (existing is null)
        {
            await serviceOperations.CreateServiceAsync(
                new ServiceCreateParameters { Service = desiredSpec },
                cancellationToken).ConfigureAwait(false);

            logger.LogInformation(
                "Created Windows NLB Swarm proxy service '{ProxyService}' for server {ServerId} ({PortCount} port(s) -> {AgentHost})",
                proxyServiceName,
                spec.ServerId,
                validPorts.Count,
                normalizedHost);
        }
        else if (IsProxySpecEquivalent(existing.Spec, desiredSpec))
        {
            logger.LogDebug(
                "Windows NLB Swarm proxy service '{ProxyService}' for server {ServerId} is already up to date",
                proxyServiceName,
                spec.ServerId);
        }
        else
        {
            var version = existing.Version?.Index ?? 0;
            await serviceOperations.UpdateServiceAsync(
                existing.ID,
                new ServiceUpdateParameters
                {
                    Service = desiredSpec,
                    Version = (long)version
                },
                cancellationToken).ConfigureAwait(false);

            logger.LogInformation(
                "Updated Windows NLB Swarm proxy service '{ProxyService}' for server {ServerId} ({PortCount} port(s) -> {AgentHost})",
                proxyServiceName,
                spec.ServerId,
                validPorts.Count,
                normalizedHost);
        }

        _activeRoutes[spec.ServerId] = portKeys;
        return proxyServiceName;
    }

    public async Task RemoveRouteAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        cancellationToken.ThrowIfCancellationRequested();

        _activeRoutes.TryRemove(serverId, out _);

        if (serviceOperations is null)
        {
            return;
        }

        var proxyServiceName = GetProxyServiceName(serverId);
        var existingServices = await serviceOperations
            .ListServicesAsync(serviceName: proxyServiceName, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        if (existingServices is null || existingServices.Count == 0)
        {
            return;
        }

        foreach (var service in existingServices.Where(s =>
            string.Equals(s.Spec?.Name, proxyServiceName, StringComparison.OrdinalIgnoreCase)))
        {
            await serviceOperations.RemoveServiceAsync(service.ID, cancellationToken).ConfigureAwait(false);
            logger.LogInformation(
                "Removed Windows NLB Swarm proxy service '{ProxyService}' (Id={ServiceId}) for server {ServerId}",
                proxyServiceName,
                service.ID,
                serverId);
        }
    }

    public IReadOnlySet<string> GetActiveNlbPortKeys(string? excludeServerId = null)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (serverId, ports) in _activeRoutes)
        {
            if (!string.IsNullOrWhiteSpace(excludeServerId) &&
                string.Equals(serverId, excludeServerId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var port in ports)
            {
                keys.Add(port);
            }
        }

        return keys;
    }

    public IReadOnlySet<string> GetServerNlbPortKeys(string serverId)
    {
        if (string.IsNullOrWhiteSpace(serverId))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return _activeRoutes.TryGetValue(serverId, out var ports)
            ? new HashSet<string>(ports, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    public Task<bool> RestartTraefikServiceAsync(CancellationToken cancellationToken = default)
    {
        // Per-server Swarm proxies never touch or restart Traefik.
        return Task.FromResult(false);
    }

    private ServiceSpec BuildProxyServiceSpec(
        string proxyServiceName,
        WindowsNlbRouteSpec spec,
        string nginxConf,
        HashSet<string> portKeys)
    {
        var image = string.IsNullOrWhiteSpace(networkOptions.WindowsProxyImage)
            ? "nginx:alpine"
            : networkOptions.WindowsProxyImage.Trim();

        var labels = new Dictionary<string, string>
        {
            [ProxyLabelKey] = "true",
            [ProxyServerIdLabelKey] = spec.ServerId,
            [ManagedPortsLabelKey] = string.Join(",", portKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        };

        var ports = spec.Ports
            .OrderBy(p => p.NlbPort)
            .ThenBy(p => p.Protocol, StringComparer.OrdinalIgnoreCase)
            .Select(p => new PortConfig
            {
                Protocol = p.Protocol.ToLowerInvariant(),
                TargetPort = (uint)p.NlbPort,
                PublishedPort = (uint)p.NlbPort,
                PublishMode = "ingress"
            })
            .ToList();

        return new ServiceSpec
        {
            Name = proxyServiceName,
            Labels = labels,
            TaskTemplate = new TaskSpec
            {
                ContainerSpec = new ContainerSpec
                {
                    Image = image,
                    Command = ["/bin/sh", "-c", $"printf '%s' \"${NginxConfigEnvKey}\" > /etc/nginx/nginx.conf && exec nginx -g 'daemon off;'"],
                    Env = [$"{NginxConfigEnvKey}={nginxConf}"],
                    Labels = new Dictionary<string, string>(labels)
                },
                RestartPolicy = new SwarmRestartPolicy
                {
                    Condition = "any"
                },
                Resources = new ResourceRequirements
                {
                    Limits = new SwarmLimit
                    {
                        MemoryBytes = 64 * 1024 * 1024
                    },
                    Reservations = new SwarmResources
                    {
                        MemoryBytes = 16 * 1024 * 1024
                    }
                }
            },
            Mode = new ServiceMode
            {
                Replicated = new ReplicatedService
                {
                    Replicas = 1
                }
            },
            EndpointSpec = new EndpointSpec
            {
                Mode = "vip",
                Ports = ports
            }
        };
    }

    private static bool IsProxySpecEquivalent(ServiceSpec? existing, ServiceSpec desired)
    {
        if (existing is null)
        {
            return false;
        }

        var existingImage = existing.TaskTemplate?.ContainerSpec?.Image;
        var desiredImage = desired.TaskTemplate?.ContainerSpec?.Image;
        if (!string.Equals(existingImage, desiredImage, StringComparison.Ordinal))
        {
            return false;
        }

        var existingConf = existing.TaskTemplate?.ContainerSpec?.Env?
            .FirstOrDefault(e => e.StartsWith($"{NginxConfigEnvKey}=", StringComparison.Ordinal));
        var desiredConf = desired.TaskTemplate?.ContainerSpec?.Env?
            .FirstOrDefault(e => e.StartsWith($"{NginxConfigEnvKey}=", StringComparison.Ordinal));
        if (!string.Equals(existingConf, desiredConf, StringComparison.Ordinal))
        {
            return false;
        }

        var existingPorts = (existing.EndpointSpec?.Ports ?? [])
            .Select(p => $"{p.PublishedPort}:{p.TargetPort}/{(p.Protocol ?? "tcp").ToLowerInvariant()}:{p.PublishMode ?? "ingress"}")
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var desiredPorts = (desired.EndpointSpec?.Ports ?? [])
            .Select(p => $"{p.PublishedPort}:{p.TargetPort}/{(p.Protocol ?? "tcp").ToLowerInvariant()}:{p.PublishMode ?? "ingress"}")
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return existingPorts.SequenceEqual(desiredPorts, StringComparer.OrdinalIgnoreCase);
    }

    internal static string FormatHost(string host)
    {
        var trimmed = host.Trim();

        // Extract bare host when given a full URI such as "http://192.168.54.130:5180" or "http://[::1]:5180".
        if (trimmed.Contains("://", StringComparison.Ordinal) &&
            Uri.TryCreate(trimmed, UriKind.Absolute, out var absoluteUri) &&
            !string.IsNullOrWhiteSpace(absoluteUri.Host))
        {
            trimmed = absoluteUri.Host;
        }
        else if (Uri.TryCreate($"tcp://{trimmed}", UriKind.Absolute, out var authorityUri) &&
                 !string.IsNullOrWhiteSpace(authorityUri.Host))
        {
            // Handles "host:port", "[ipv6]:port", or bare IPv4/IPv6/hostname cleanly.
            trimmed = authorityUri.Host;
        }

        // Uri.Host returns IPv6 literals already bracketed (e.g. "[fd00::10]") on .NET,
        // or unbracketed if parsed directly; normalize IPv6 literals to bracketed form for nginx upstream.
        var unbracketed = trimmed.Trim('[', ']');
        if (System.Net.IPAddress.TryParse(unbracketed, out var ip) &&
            ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return $"[{unbracketed}]";
        }

        return unbracketed;
    }

    private static string SanitizeIdentifier(string value)
    {
        var cleaned = InvalidIdentifierCharsRegex().Replace(value.Trim().ToLowerInvariant(), "-").Trim('-');
        return string.IsNullOrEmpty(cleaned) ? "server" : cleaned;
    }

    private static string SanitizeComment(string value)
        => value.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal);

    [GeneratedRegex("[^a-z0-9-]+", RegexOptions.Compiled)]
    private static partial Regex InvalidIdentifierCharsRegex();
}
