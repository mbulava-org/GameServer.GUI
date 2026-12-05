using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Docker.DotNet.Models;
using GameServer.API.Interfaces;
using GameServer.API.Models.V2;
using Microsoft.Extensions.Logging;

namespace GameServer.API.Services.V2.MountTypeHandlers;

/// <summary>
/// Handles GlusterFS-backed bind mounts. Storage is rooted on a replicated GlusterFS volume
/// (e.g. /gluster/gv0) shared across Swarm nodes carrying the label (e.g. glusterfs=Group1).
/// </summary>
public sealed class GlusterFsMountTypeHandler(
    INodeAgentDiscovery nodeAgentDiscovery,
    IHttpClientFactory httpClientFactory,
    ILogger<GlusterFsMountTypeHandler> logger)
    : IMountTypeHandler
{
    public const string HandlerKey = "glusterfs";

    public string MountTypeKey => HandlerKey;

    public string? BuildDriverOptions(VolumeProvisioningSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var hostPath = ResolveHostPath(spec);
        var group = spec.Config.GetOption("Group") ?? "Group1";
        var nodeLabel = spec.Config.GetOption("NodeLabel") ?? "glusterfs";

        var payload = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["hostPath"] = hostPath,
            ["group"] = group,
            ["nodeLabel"] = nodeLabel,
            ["targetType"] = spec.IsFileBind ? "File" : "Folder",
            ["containerPath"] = spec.ContainerPath
        };

        return JsonSerializer.Serialize(payload);
    }

    public async Task PrepareAsync(VolumeProvisioningSpec spec, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        cancellationToken.ThrowIfCancellationRequested();

        var hostPath = ResolveHostPath(spec);
        var group = spec.Config.GetOption("Group") ?? "Group1";
        var nodeLabel = spec.Config.GetOption("NodeLabel") ?? "glusterfs";

        var agent = await nodeAgentDiscovery.GetAgentForNodeLabelAsync(nodeLabel, group).ConfigureAwait(false);

        if (agent != null)
        {
            var client = httpClientFactory.CreateClient();
            var agentBase = agent.InternalUrl.TrimEnd('/');

            if (spec.IsFileBind)
            {
                var request = new
                {
                    ImageReference = spec.ImageReference,
                    ContainerFilePath = spec.ContainerPath,
                    HostTargetPath = hostPath,
                    OwnerUid = spec.OwnerUid,
                    OwnerGid = spec.OwnerGid,
                    Permissions = spec.Permissions
                };

                var url = $"{agentBase}/api/host/files/ensure-file";
                var response = await client.PostAsJsonAsync(url, request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    var error = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    logger.LogError("Agent {Url} failed to ensure file {Path}: {Status} - {Error}", agentBase, hostPath, response.StatusCode, error);
                    throw new InvalidOperationException($"GlusterFS provisioning failed for file bind '{spec.VolumeName}' at '{hostPath}' via agent '{agentBase}': {response.StatusCode} - {error}");
                }

                logger.LogInformation("Agent {Url} ensured file bind target at {Path}", agentBase, hostPath);
            }
            else
            {
                var request = new
                {
                    Path = hostPath,
                    OwnerUid = spec.OwnerUid,
                    OwnerGid = spec.OwnerGid,
                    Permissions = spec.Permissions
                };

                var url = $"{agentBase}/api/host/files/ensure-directory";
                var response = await client.PostAsJsonAsync(url, request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    var error = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                    logger.LogError("Agent {Url} failed to ensure directory {Path}: {Status} - {Error}", agentBase, hostPath, response.StatusCode, error);
                    throw new InvalidOperationException($"GlusterFS provisioning failed for directory '{spec.VolumeName}' at '{hostPath}' via agent '{agentBase}': {response.StatusCode} - {error}");
                }

                logger.LogInformation("Agent {Url} ensured directory mount target at {Path}", agentBase, hostPath);
            }
        }
        else
        {
            // Local fallback if no agent is available (e.g. single-host or local dev)
            try
            {
                if (spec.IsFileBind)
                {
                    var parent = Path.GetDirectoryName(hostPath);
                    if (!string.IsNullOrWhiteSpace(parent) && !Directory.Exists(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }

                    if (!File.Exists(hostPath))
                    {
                        await File.WriteAllBytesAsync(hostPath, Array.Empty<byte>(), cancellationToken).ConfigureAwait(false);
                        logger.LogInformation("Created local placeholder file for GlusterFS bind: {Path}", hostPath);
                    }
                }
                else
                {
                    if (!Directory.Exists(hostPath))
                    {
                        Directory.CreateDirectory(hostPath);
                        logger.LogInformation("Created local directory for GlusterFS mount: {Path}", hostPath);
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Local fallback provisioning failed for GlusterFS path {Path}", hostPath);
                throw new InvalidOperationException($"Local fallback provisioning failed for GlusterFS volume '{spec.VolumeName}' at '{hostPath}': {ex.Message}", ex);
            }
        }
    }

    public Mount BuildMount(GameServerVolume volume)
    {
        ArgumentNullException.ThrowIfNull(volume);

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

    public static string ResolveHostPath(VolumeProvisioningSpec spec)
    {
        var config = spec.Config;
        var basePath = (config.GetOption("BasePath") ?? config.GetOption("LocalPath") ?? "/gluster/gv0")
            .Replace('\\', '/')
            .TrimEnd('/');

        var deviceFormat = config.GetOption("DevicePathFormat") ?? "gameservers/{gameTypeKey}/{serverId}";
        var devicePath = deviceFormat
            .Replace("{gameTypeKey}", spec.GameTypeKey, StringComparison.OrdinalIgnoreCase)
            .Replace("{serverId}", spec.ServerId, StringComparison.OrdinalIgnoreCase)
            .Replace("{Source}", spec.SourceToken, StringComparison.OrdinalIgnoreCase)
            .Trim('/');

        if (spec.IsFileBind)
        {
            var relativeFile = spec.ContainerPath.Replace('\\', '/').TrimStart('/');
            return $"{basePath}/{devicePath}/files/{relativeFile}";
        }

        var folderToken = spec.ContainerPath.Replace('\\', '/').TrimStart('/').Replace('/', '-');
        if (string.IsNullOrWhiteSpace(folderToken))
        {
            folderToken = "data";
        }

        return $"{basePath}/{devicePath}/folders/{folderToken}";
    }
}
