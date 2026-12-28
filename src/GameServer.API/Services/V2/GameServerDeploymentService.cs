using Docker.DotNet.Models;
using GameServer.API.Configurations;
using GameServer.Docker.Constants;
using GameServer.API.Dtos.V2;
using GameServer.API.Interfaces;
using GameServer.API.Models.V2;
using GameServer.API.Repositories.V2;
using GameServer.API.Services.V2.MountTypeHandlers;
using Microsoft.Extensions.Options;
using GameServerModel = GameServer.API.Models.V2.GameServer;

namespace GameServer.API.Services.V2;

/// <summary>
/// Deploys and updates V2 GameServers by resolving volume snapshots and translating them
/// into Swarm service parameters. Mounts are passed through <see cref="IServiceOperations"/>
/// so the orchestrator never calls the Docker daemon directly.
/// </summary>
public sealed class GameServerDeploymentService(
    IGameServerRepository gameServerRepository,
    IGameTypeRepository gameTypeRepository,
    IVolumeSetupResolver volumeSetupResolver,
    IMountTypeHandlerFactory mountTypeHandlerFactory,
    IServiceOperations serviceOperations,
    GameServerValidationService validationService,
    GameServerSpecBuilder specBuilder,
    ILogger<GameServerDeploymentService> logger,
    IGameServerResourceCollector? resourceCollector = null,
    IWindowsAgentOperations? windowsAgentOperations = null,
    INodeAgentDiscovery? nodeAgentDiscovery = null,
    ITraefikWindowsNlbService? traefikWindowsNlbService = null,
    ISwarmPortAvailabilityService? swarmPortAvailabilityService = null,
    IGameServerReadinessWatcherService? readinessWatcher = null) : IGameServerDeploymentService
{
    /// <summary>
    /// Creates the Swarm service for a V2 GameServer and marks the server as deployed.
    /// </summary>
    public async Task DeployAsync(string serverId, string volumeBindingLayout = "standard", CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        cancellationToken.ThrowIfCancellationRequested();

        var server = await gameServerRepository.GetByServerIdAsync(serverId)
            ?? throw new KeyNotFoundException($"V2 GameServer '{serverId}' was not found");

        var (gameType, revision) = await ResolveGameTypeAndRevisionAsync(server.GameTypeRevisionId, cancellationToken).ConfigureAwait(false);
        if (gameType is null || revision is null)
        {
            throw new InvalidOperationException($"GameTypeRevision '{server.GameTypeRevisionId}' was not found");
        }

        if (IsWindowsGameType(gameType))
        {
            var effectiveSettings = new Dictionary<string, string?>(BuildSettingValues(server, gameType, revision), StringComparer.OrdinalIgnoreCase);
            var windowsVolumes = WindowsServerVolumeResolver.ResolveVolumes(server.ServerId, gameType, revision, effectiveSettings).ToList();

            var winAgent = await ResolveWindowsAgentAsync(serverId, cancellationToken).ConfigureAwait(false);
            if (winAgent != null && windowsAgentOperations != null)
            {
                await ConfigureWindowsNlbForwardingAsync(server, gameType, revision, winAgent, effectiveSettings, cancellationToken).ConfigureAwait(false);

                var launchPlan = WindowsServerLaunchPlanner.Build(server, gameType, revision, effectiveSettings);

                if (launchPlan.SteamInstallRequest is not null)
                {
                    logger.LogInformation("Installing/updating SteamCMD App {AppId} for Windows server {ServerId} on {AgentUrl}",
                        launchPlan.SteamInstallRequest.AppId, serverId, winAgent.InternalUrl);
                    var installResult = await windowsAgentOperations
                        .InstallOrUpdateSteamAppAsync(winAgent.InternalUrl, launchPlan.SteamInstallRequest, cancellationToken)
                        .ConfigureAwait(false);

                    if (installResult is null || !installResult.Success)
                    {
                        throw new InvalidOperationException(
                            $"SteamCMD installation failed for server '{serverId}' (AppId {launchPlan.SteamInstallRequest.AppId}): {installResult?.Message ?? "Windows Agent did not return a valid result."}");
                    }
                }

                await ApplyWindowsBepInExAsync(winAgent.InternalUrl, server.ServerId, launchPlan.BepInExInstallRequest, cancellationToken).ConfigureAwait(false);
                await WriteWindowsConfigFilesAsync(winAgent.InternalUrl, server.ServerId, launchPlan.GeneratedConfigFiles, cancellationToken).ConfigureAwait(false);
                await windowsAgentOperations.StartServerAsync(winAgent.InternalUrl, launchPlan.StartRequest, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                logger.LogWarning("No Windows Agent available for server {ServerId}", serverId);
            }

            server = server with
            {
                Status = "Starting",
                LastDeployedAt = DateTime.UtcNow,
                Volumes = windowsVolumes
            };

            await gameServerRepository.UpdateAsync(server).ConfigureAwait(false);
            logger.LogInformation("Deployed Windows V2 GameServer {ServerId}", serverId);
            _ = resourceCollector?.TriggerImmediateCollectionAsync(serverId, CancellationToken.None);
            return;
        }

        var saveRequest = CreateSaveRequest(server, volumeBindingLayout);

        var resolutionContext = await validationService.ResolveAsync(saveRequest, cancellationToken).ConfigureAwait(false);

        var dockerEffectiveSettings = BuildSettingValues(server, gameType, revision);
        var resolutions = await volumeSetupResolver
            .ResolveForCreateAsync(server.ServerId, gameType.Key, revision.Volumes, volumeBindingLayout, driverOverrides: null, settingValues: dockerEffectiveSettings, cancellationToken)
            .ConfigureAwait(false);

        var effectiveImage = !string.IsNullOrWhiteSpace(revision.VersionTag) ? $"{revision.ImageReference}:{revision.VersionTag}" : revision.ImageReference;

        // Provision each volume (one-time host-side work for NFS targets, no-op for named
        // volumes) on the API host before asking the agent to create the service.
        await ProvisionVolumesAsync(resolutions, effectiveImage, cancellationToken).ConfigureAwait(false);

        var parameters = specBuilder.BuildCreateParameters(saveRequest, resolutionContext);

        var volumes = resolutions.Select(r => r.Snapshot with { IsProvisioned = true }).ToList();

        if (parameters.Service?.TaskTemplate?.ContainerSpec is not null)
        {
            parameters.Service.TaskTemplate.ContainerSpec.Mounts = BuildDockerMounts(volumes);
        }

        var response = await serviceOperations.CreateServiceAsync(parameters, cancellationToken).ConfigureAwait(false);

        server = server with
        {
            Status = "Preparing",
            LastDeployedAt = DateTime.UtcNow,
            Volumes = volumes
        };

        await gameServerRepository.UpdateAsync(server).ConfigureAwait(false);

        logger.LogInformation("Deployed V2 GameServer {ServerId} as service {ServiceId}", serverId, response.ID);
        _ = resourceCollector?.TriggerImmediateCollectionAsync(serverId, CancellationToken.None);
    }

    /// <summary>
    /// Starts the Swarm service for a V2 GameServer (or deploys it if it does not yet exist).
    /// </summary>
    public async Task StartAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        cancellationToken.ThrowIfCancellationRequested();

        var server = await gameServerRepository.GetByServerIdAsync(serverId)
            ?? throw new KeyNotFoundException($"V2 GameServer '{serverId}' was not found");

        var (gameType, revision) = await ResolveGameTypeAndRevisionAsync(server.GameTypeRevisionId, cancellationToken).ConfigureAwait(false);
        if (gameType != null && revision != null && IsWindowsGameType(gameType))
        {
            var effectiveSettings = new Dictionary<string, string?>(BuildSettingValues(server, gameType, revision), StringComparer.OrdinalIgnoreCase);
            var windowsVolumes = WindowsServerVolumeResolver.ResolveVolumes(server.ServerId, gameType, revision, effectiveSettings).ToList();

            var winAgent = await ResolveWindowsAgentAsync(serverId, cancellationToken).ConfigureAwait(false);
            if (winAgent != null && windowsAgentOperations != null)
            {
                await ConfigureWindowsNlbForwardingAsync(server, gameType, revision, winAgent, effectiveSettings, cancellationToken).ConfigureAwait(false);

                var launchPlan = WindowsServerLaunchPlanner.Build(server, gameType, revision, effectiveSettings);

                await ApplyWindowsBepInExAsync(winAgent.InternalUrl, server.ServerId, launchPlan.BepInExInstallRequest, cancellationToken).ConfigureAwait(false);
                await WriteWindowsConfigFilesAsync(winAgent.InternalUrl, server.ServerId, launchPlan.GeneratedConfigFiles, cancellationToken).ConfigureAwait(false);
                var started = await windowsAgentOperations.StartServerAsync(winAgent.InternalUrl, launchPlan.StartRequest, cancellationToken).ConfigureAwait(false);

                // If start failed because binaries haven't been installed yet and SteamCMD is configured, install and retry once.
                if (started is null && launchPlan.SteamInstallRequest is not null)
                {
                    logger.LogInformation("Initial start returned no process for Windows server {ServerId}; running SteamCMD App {AppId} install and retrying start",
                        serverId, launchPlan.SteamInstallRequest.AppId);
                    var installResult = await windowsAgentOperations
                        .InstallOrUpdateSteamAppAsync(winAgent.InternalUrl, launchPlan.SteamInstallRequest, cancellationToken)
                        .ConfigureAwait(false);

                    if (installResult is null || !installResult.Success)
                    {
                        throw new InvalidOperationException(
                            $"SteamCMD installation failed for server '{serverId}' (AppId {launchPlan.SteamInstallRequest.AppId}): {installResult?.Message ?? "Windows Agent did not return a valid result."}");
                    }

                    await ApplyWindowsBepInExAsync(winAgent.InternalUrl, server.ServerId, launchPlan.BepInExInstallRequest, cancellationToken).ConfigureAwait(false);
                    await WriteWindowsConfigFilesAsync(winAgent.InternalUrl, server.ServerId, launchPlan.GeneratedConfigFiles, cancellationToken).ConfigureAwait(false);
                    await windowsAgentOperations.StartServerAsync(winAgent.InternalUrl, launchPlan.StartRequest, cancellationToken).ConfigureAwait(false);
                }
            }

            server = server with { Status = "Starting", Volumes = windowsVolumes };
            await gameServerRepository.UpdateAsync(server).ConfigureAwait(false);
            logger.LogInformation("Started Windows V2 GameServer {ServerId}", serverId);
            _ = resourceCollector?.TriggerImmediateCollectionAsync(serverId, CancellationToken.None);
            return;
        }

        var existingServices = await serviceOperations.ListServicesAsync(serviceName: server.ServiceName, cancellationToken: cancellationToken).ConfigureAwait(false);
        var existing = existingServices.FirstOrDefault(s => string.Equals(s.Spec?.Name, server.ServiceName, StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            var updateParams = new ServiceUpdateParameters
            {
                Service = new ServiceSpec
                {
                    Name = server.ServiceName,
                    Mode = new ServiceMode
                    {
                        Replicated = new ReplicatedService { Replicas = 1 }
                    }
                }
            };
            await serviceOperations.UpdateServiceAsync(server.ServiceName, updateParams, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await DeployAsync(serverId, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        server = server with { Status = existing != null ? "Starting" : "Preparing" };
        await gameServerRepository.UpdateAsync(server).ConfigureAwait(false);
        logger.LogInformation("Started V2 GameServer {ServerId} service {ServiceName}", serverId, server.ServiceName);
        _ = resourceCollector?.TriggerImmediateCollectionAsync(serverId, CancellationToken.None);
    }

    /// <summary>
    /// Stops the Swarm service for a V2 GameServer by scaling replicas to 0.
    /// </summary>
    public async Task StopAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        cancellationToken.ThrowIfCancellationRequested();

        var server = await gameServerRepository.GetByServerIdAsync(serverId)
            ?? throw new KeyNotFoundException($"V2 GameServer '{serverId}' was not found");

        var (gameType, _) = await ResolveGameTypeAndRevisionAsync(server.GameTypeRevisionId, cancellationToken).ConfigureAwait(false);
        if (IsWindowsGameType(gameType))
        {
            var winAgent = await ResolveWindowsAgentAsync(serverId, cancellationToken).ConfigureAwait(false);
            if (winAgent != null && windowsAgentOperations != null)
            {
                await windowsAgentOperations.StopServerAsync(winAgent.InternalUrl, serverId, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            if (traefikWindowsNlbService is not null)
            {
                await traefikWindowsNlbService.RemoveRouteAsync(serverId, cancellationToken).ConfigureAwait(false);
            }

            readinessWatcher?.ResetReadiness(serverId);

            server = server with { Status = "Stopped" };
            await gameServerRepository.UpdateAsync(server).ConfigureAwait(false);
            if (resourceCollector is not null)
            {
                try
                {
                    await resourceCollector.TriggerImmediateCollectionAsync(serverId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Immediate post-stop resource refresh failed for Windows server {ServerId}", serverId);
                }
            }

            logger.LogInformation("Stopped Windows V2 GameServer {ServerId}", serverId);
            return;
        }

        var existingServices = await serviceOperations.ListServicesAsync(serviceName: server.ServiceName, cancellationToken: cancellationToken).ConfigureAwait(false);
        var existing = existingServices.FirstOrDefault(s => string.Equals(s.Spec?.Name, server.ServiceName, StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            var updateParams = new ServiceUpdateParameters
            {
                Service = new ServiceSpec
                {
                    Name = server.ServiceName,
                    Mode = new ServiceMode
                    {
                        Replicated = new ReplicatedService { Replicas = 0 }
                    }
                }
            };
            await serviceOperations.UpdateServiceAsync(server.ServiceName, updateParams, cancellationToken).ConfigureAwait(false);
        }

        readinessWatcher?.ResetReadiness(serverId);

        server = server with { Status = "Stopped" };
        await gameServerRepository.UpdateAsync(server).ConfigureAwait(false);
        logger.LogInformation("Stopped V2 GameServer {ServerId} service {ServiceName}", serverId, server.ServiceName);
    }

    /// <summary>
    /// Restarts the Swarm service for a V2 GameServer by forcing a container recreation.
    /// </summary>
    public async Task RestartAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        cancellationToken.ThrowIfCancellationRequested();

        var server = await gameServerRepository.GetByServerIdAsync(serverId)
            ?? throw new KeyNotFoundException($"V2 GameServer '{serverId}' was not found");

        var (gameType, revision) = await ResolveGameTypeAndRevisionAsync(server.GameTypeRevisionId, cancellationToken).ConfigureAwait(false);
        if (IsWindowsGameType(gameType))
        {
            List<GameServerVolume>? windowsVolumes = null;
            var winAgent = await ResolveWindowsAgentAsync(serverId, cancellationToken).ConfigureAwait(false);
            if (gameType is not null && revision is not null)
            {
                var effectiveSettings = new Dictionary<string, string?>(BuildSettingValues(server, gameType, revision), StringComparer.OrdinalIgnoreCase);
                windowsVolumes = WindowsServerVolumeResolver.ResolveVolumes(server.ServerId, gameType, revision, effectiveSettings).ToList();

                if (winAgent != null && windowsAgentOperations != null)
                {
                    await windowsAgentOperations.StopServerAsync(winAgent.InternalUrl, serverId, cancellationToken: cancellationToken).ConfigureAwait(false);
                    await ConfigureWindowsNlbForwardingAsync(server, gameType, revision, winAgent, effectiveSettings, cancellationToken).ConfigureAwait(false);

                    var launchPlan = WindowsServerLaunchPlanner.Build(server, gameType, revision, effectiveSettings);
                    await ApplyWindowsBepInExAsync(winAgent.InternalUrl, server.ServerId, launchPlan.BepInExInstallRequest, cancellationToken).ConfigureAwait(false);
                    await WriteWindowsConfigFilesAsync(winAgent.InternalUrl, server.ServerId, launchPlan.GeneratedConfigFiles, cancellationToken).ConfigureAwait(false);
                    await windowsAgentOperations.StartServerAsync(winAgent.InternalUrl, launchPlan.StartRequest, cancellationToken).ConfigureAwait(false);
                }
            }
            else if (winAgent != null && windowsAgentOperations != null)
            {
                await windowsAgentOperations.RestartServerAsync(winAgent.InternalUrl, serverId, cancellationToken).ConfigureAwait(false);
            }

            server = server with
            {
                Status = "Starting",
                Volumes = windowsVolumes ?? server.Volumes
            };
            await gameServerRepository.UpdateAsync(server).ConfigureAwait(false);
            logger.LogInformation("Restarted Windows V2 GameServer {ServerId}", serverId);
            _ = resourceCollector?.TriggerImmediateCollectionAsync(serverId, CancellationToken.None);
            return;
        }

        var existingServices = await serviceOperations.ListServicesAsync(serviceName: server.ServiceName, cancellationToken: cancellationToken).ConfigureAwait(false);
        var existing = existingServices.FirstOrDefault(s => string.Equals(s.Spec?.Name, server.ServiceName, StringComparison.OrdinalIgnoreCase));

        if (existing != null)
        {
            var saveRequest = CreateSaveRequest(server, "standard");
            var resolutionContext = await validationService.ResolveAsync(saveRequest, cancellationToken).ConfigureAwait(false);
            var desiredCreateParameters = specBuilder.BuildCreateParameters(saveRequest, resolutionContext);
            var desiredServiceSpec = desiredCreateParameters.Service;

            if (desiredServiceSpec.TaskTemplate?.ContainerSpec is not null)
            {
                desiredServiceSpec.TaskTemplate.ContainerSpec.Mounts = BuildDockerMounts(server.Volumes);
            }

            if (desiredServiceSpec.TaskTemplate != null)
            {
                desiredServiceSpec.TaskTemplate.ForceUpdate = (ulong)DateTime.UtcNow.Ticks;
            }

            desiredServiceSpec.Mode ??= new ServiceMode();
            desiredServiceSpec.Mode.Replicated ??= new ReplicatedService();
            desiredServiceSpec.Mode.Replicated.Replicas = 1;

            var updateParams = new ServiceUpdateParameters
            {
                Service = desiredServiceSpec
            };
            await serviceOperations.UpdateServiceAsync(server.ServiceName, updateParams, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await DeployAsync(serverId, cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        server = server with { Status = "Preparing" };
        await gameServerRepository.UpdateAsync(server).ConfigureAwait(false);
        logger.LogInformation("Restarted V2 GameServer {ServerId} service {ServiceName}", serverId, server.ServiceName);
        _ = resourceCollector?.TriggerImmediateCollectionAsync(serverId, CancellationToken.None);
    }

    /// <summary>
    /// Removes the Swarm service for a V2 GameServer if it exists. Missing services are treated
    /// as already-removed and logged at debug level.
    /// </summary>
    public async Task RemoveAsync(string serverId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        cancellationToken.ThrowIfCancellationRequested();

        var server = await gameServerRepository.GetByServerIdAsync(serverId).ConfigureAwait(false);
        if (server is null)
        {
            logger.LogDebug("No service to remove for V2 GameServer {ServerId}", serverId);
            return;
        }

        var (gameType, _) = await ResolveGameTypeAndRevisionAsync(server.GameTypeRevisionId, cancellationToken).ConfigureAwait(false);
        if (IsWindowsGameType(gameType))
        {
            var winAgent = await ResolveWindowsAgentAsync(serverId, cancellationToken).ConfigureAwait(false);
            if (winAgent != null && windowsAgentOperations != null)
            {
                await windowsAgentOperations.StopServerAsync(
                    winAgent.InternalUrl,
                    serverId,
                    new WindowsStopServerRequest { Force = true },
                    cancellationToken).ConfigureAwait(false);
            }

            if (traefikWindowsNlbService is not null)
            {
                await traefikWindowsNlbService.RemoveRouteAsync(serverId, cancellationToken).ConfigureAwait(false);
            }

            logger.LogInformation("Stopped Windows V2 GameServer {ServerId} during removal", serverId);
            return;
        }

        if (string.IsNullOrWhiteSpace(server.ServiceName))
        {
            logger.LogDebug("No Swarm service to remove for V2 GameServer {ServerId}", serverId);
            return;
        }

        try
        {
            var existingServices = await serviceOperations.ListServicesAsync(serviceName: server.ServiceName, cancellationToken: cancellationToken).ConfigureAwait(false);
            var existing = existingServices.FirstOrDefault(s => string.Equals(s.Spec?.Name, server.ServiceName, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                logger.LogDebug("Swarm service {ServiceName} for V2 GameServer {ServerId} was already removed", server.ServiceName, serverId);
                return;
            }

            await serviceOperations.RemoveServiceAsync(existing.ID, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Removed Swarm service {ServiceName} ({ServiceId}) for V2 GameServer {ServerId}", server.ServiceName, existing.ID, serverId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to remove Swarm service {ServiceName} for V2 GameServer {ServerId}", server.ServiceName, serverId);
            throw;
        }
    }

    /// <summary>
    /// Updates the Swarm service for a V2 GameServer, preserving existing volume snapshots
    /// and applying only newly introduced mounts.
    /// </summary>
    public async Task UpdateDeploymentAsync(
        string serverId,
        string? imageReference = null,
        string? volumeBindingLayout = null,
        bool forceUpdate = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverId);
        cancellationToken.ThrowIfCancellationRequested();

        var server = await gameServerRepository.GetByServerIdAsync(serverId)
            ?? throw new KeyNotFoundException($"V2 GameServer '{serverId}' was not found");

        var (gameType, revision) = await ResolveGameTypeAndRevisionAsync(server.GameTypeRevisionId, cancellationToken).ConfigureAwait(false);
        if (gameType is null || revision is null)
        {
            throw new InvalidOperationException($"GameTypeRevision '{server.GameTypeRevisionId}' was not found");
        }

        if (IsWindowsGameType(gameType))
        {
            var effectiveSettings = new Dictionary<string, string?>(BuildSettingValues(server, gameType, revision), StringComparer.OrdinalIgnoreCase);
            var windowsVolumes = WindowsServerVolumeResolver.ResolveVolumes(server.ServerId, gameType, revision, effectiveSettings).ToList();

            var winAgent = await ResolveWindowsAgentAsync(serverId, cancellationToken).ConfigureAwait(false);
            if (winAgent != null && windowsAgentOperations != null)
            {
                await windowsAgentOperations.StopServerAsync(winAgent.InternalUrl, serverId, cancellationToken: cancellationToken).ConfigureAwait(false);

                await ConfigureWindowsNlbForwardingAsync(server, gameType, revision, winAgent, effectiveSettings, cancellationToken).ConfigureAwait(false);

                var launchPlan = WindowsServerLaunchPlanner.Build(server, gameType, revision, effectiveSettings);

                if (launchPlan.SteamInstallRequest is not null)
                {
                    logger.LogInformation("Updating SteamCMD App {AppId} for Windows server {ServerId} on {AgentUrl}",
                        launchPlan.SteamInstallRequest.AppId, serverId, winAgent.InternalUrl);
                    var updateResult = await windowsAgentOperations
                        .InstallOrUpdateSteamAppAsync(winAgent.InternalUrl, launchPlan.SteamInstallRequest, cancellationToken)
                        .ConfigureAwait(false);

                    if (updateResult is null || !updateResult.Success)
                    {
                        throw new InvalidOperationException(
                            $"SteamCMD update failed for server '{serverId}' (AppId {launchPlan.SteamInstallRequest.AppId}): {updateResult?.Message ?? "Windows Agent did not return a valid result."}");
                    }
                }

                await ApplyWindowsBepInExAsync(winAgent.InternalUrl, server.ServerId, launchPlan.BepInExInstallRequest, cancellationToken).ConfigureAwait(false);
                await WriteWindowsConfigFilesAsync(winAgent.InternalUrl, server.ServerId, launchPlan.GeneratedConfigFiles, cancellationToken).ConfigureAwait(false);
                await windowsAgentOperations.StartServerAsync(winAgent.InternalUrl, launchPlan.StartRequest, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                logger.LogWarning("No Windows Agent available to update server {ServerId}", serverId);
            }

            server = server with
            {
                Status = "Starting",
                LastDeployedAt = DateTime.UtcNow,
                Volumes = windowsVolumes
            };
            await gameServerRepository.UpdateAsync(server).ConfigureAwait(false);
            logger.LogInformation("Updated Windows V2 GameServer {ServerId} deployment", serverId);
            _ = resourceCollector?.TriggerImmediateCollectionAsync(serverId, CancellationToken.None);
            return;
        }

        var layout = volumeBindingLayout ?? "standard";
        var saveRequest = CreateSaveRequest(server, layout);

        var resolutionContext = await validationService.ResolveAsync(saveRequest, cancellationToken).ConfigureAwait(false);

        var newResolutions = await ResolveNewServerVolumesAsync(server, gameType, revision, layout, cancellationToken).ConfigureAwait(false);
        var newVolumes = newResolutions.Select(r => r.Snapshot with { IsProvisioned = true }).ToList();
        var allVolumes = server.Volumes.Concat(newVolumes).ToList();

        var effectiveImage = !string.IsNullOrWhiteSpace(imageReference)
            ? imageReference
            : (!string.IsNullOrWhiteSpace(revision.VersionTag) ? $"{revision.ImageReference}:{revision.VersionTag}" : revision.ImageReference);

        // Provision newly introduced volumes before updating the service.
        await ProvisionVolumesAsync(newResolutions, effectiveImage, cancellationToken).ConfigureAwait(false);

        // Build the desired parameters using GameServerSpecBuilder as single source of truth for Labels, Networks, Env, Ports, TTY, Mounts
        var desiredCreateParameters = specBuilder.BuildCreateParameters(saveRequest, resolutionContext);
        var desiredServiceSpec = desiredCreateParameters.Service;

        if (!string.IsNullOrWhiteSpace(imageReference) && desiredServiceSpec.TaskTemplate?.ContainerSpec is not null)
        {
            desiredServiceSpec.TaskTemplate.ContainerSpec.Image = imageReference;
        }

        if (desiredServiceSpec.TaskTemplate?.ContainerSpec is not null)
        {
            desiredServiceSpec.TaskTemplate.ContainerSpec.Mounts = BuildDockerMounts(allVolumes);
        }

        var existingServices = await serviceOperations.ListServicesAsync(serviceName: server.ServiceName, cancellationToken: cancellationToken).ConfigureAwait(false);
        var existingService = existingServices.FirstOrDefault(s => string.Equals(s.Spec?.Name, server.ServiceName, StringComparison.OrdinalIgnoreCase));

        if (existingService != null)
        {
            if (forceUpdate || HasSpecChanged(existingService.Spec, desiredServiceSpec))
            {
                var updateParams = new ServiceUpdateParameters
                {
                    Service = desiredServiceSpec
                };
                if (updateParams.Service.TaskTemplate != null)
                {
                    updateParams.Service.TaskTemplate.ForceUpdate = (ulong)DateTime.UtcNow.Ticks;
                }
                await serviceOperations.UpdateServiceAsync(server.ServiceName, updateParams, cancellationToken).ConfigureAwait(false);
                logger.LogInformation("Updated V2 GameServer {ServerId} service deployment with new spec (ForceUpdate={Force})", serverId, forceUpdate);
            }
            else
            {
                logger.LogInformation("V2 GameServer {ServerId} service deployment is already up to date; skipping Docker service update", serverId);
            }
        }
        else
        {
            var response = await serviceOperations.CreateServiceAsync(desiredCreateParameters, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Created V2 GameServer {ServerId} service deployment {ServiceId}", serverId, response?.ID);
        }

        server = server with
        {
            Status = "Preparing",
            LastDeployedAt = DateTime.UtcNow,
            Volumes = allVolumes
        };
        await gameServerRepository.UpdateAsync(server).ConfigureAwait(false);

        logger.LogInformation("Updated V2 GameServer {ServerId} service deployment", serverId);
        _ = resourceCollector?.TriggerImmediateCollectionAsync(serverId, CancellationToken.None);
    }

    /// <summary>
    /// Compares an existing Docker Swarm ServiceSpec with a desired ServiceSpec to determine
    /// if Labels, Networks, Environment Variables, Ports, Mounts, Image, or TTY have changed.
    /// </summary>
    public static bool HasSpecChanged(ServiceSpec? existing, ServiceSpec? desired)
    {
        if (existing is null && desired is null)
        {
            return false;
        }

        if (existing is null || desired is null)
        {
            return true;
        }

        // 1. Labels on ServiceSpec
        if (!DictionariesEqual(existing.Labels, desired.Labels))
        {
            return true;
        }

        var existingContainer = existing.TaskTemplate?.ContainerSpec;
        var desiredContainer = desired.TaskTemplate?.ContainerSpec;

        if (existingContainer is null != (desiredContainer is null))
        {
            return true;
        }

        if (existingContainer is not null && desiredContainer is not null)
        {
            // Image
            if (!string.Equals(existingContainer.Image, desiredContainer.Image, StringComparison.Ordinal))
            {
                return true;
            }

            // TTY
            if (existingContainer.TTY != desiredContainer.TTY)
            {
                return true;
            }

            // ContainerSpec Labels
            if (!DictionariesEqual(existingContainer.Labels, desiredContainer.Labels))
            {
                return true;
            }

            // Environment variables
            if (!EnvListsEqual(existingContainer.Env, desiredContainer.Env))
            {
                return true;
            }

            // Mounts
            if (!MountsEqual(existingContainer.Mounts, desiredContainer.Mounts))
            {
                return true;
            }

            // User
            if (!string.Equals(existingContainer.User, desiredContainer.User, StringComparison.Ordinal))
            {
                return true;
            }

            // DNSConfig
            if (!DNSConfigEqual(existingContainer.DNSConfig, desiredContainer.DNSConfig))
            {
                return true;
            }
        }

        // 2. Networks on TaskTemplate
        if (!NetworksEqual(existing.TaskTemplate?.Networks, desired.TaskTemplate?.Networks))
        {
            return true;
        }

        // 3. EndpointSpec Ports
        if (!PortsEqual(existing.EndpointSpec?.Ports, desired.EndpointSpec?.Ports))
        {
            return true;
        }

        return false;
    }

    private static bool DictionariesEqual(IDictionary<string, string>? a, IDictionary<string, string>? b)
    {
        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA == 0 && countB == 0) return true;
        if (countA != countB || a is null || b is null) return false;

        foreach (var (key, val) in a)
        {
            if (!b.TryGetValue(key, out var bVal) || !string.Equals(val, bVal, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static bool EnvListsEqual(IList<string>? a, IList<string>? b)
    {
        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA == 0 && countB == 0) return true;
        if (countA != countB || a is null || b is null) return false;

        var setA = new HashSet<string>(a, StringComparer.Ordinal);
        var setB = new HashSet<string>(b, StringComparer.Ordinal);
        return setA.SetEquals(setB);
    }

    private static bool NetworksEqual(IList<NetworkAttachmentConfig>? a, IList<NetworkAttachmentConfig>? b)
    {
        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA == 0 && countB == 0) return true;
        if (countA != countB || a is null || b is null) return false;

        var setA = a.Select(n => n.Target ?? string.Empty).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var setB = b.Select(n => n.Target ?? string.Empty).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return setA.SetEquals(setB);
    }

    private static bool MountsEqual(IList<Mount>? a, IList<Mount>? b)
    {
        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA == 0 && countB == 0) return true;
        if (countA != countB || a is null || b is null) return false;

        var listA = a.Select(m => $"{m.Type}|{m.Source}|{m.Target}|{m.ReadOnly}").ToHashSet(StringComparer.Ordinal);
        var listB = b.Select(m => $"{m.Type}|{m.Source}|{m.Target}|{m.ReadOnly}").ToHashSet(StringComparer.Ordinal);
        return listA.SetEquals(listB);
    }

    private static bool PortsEqual(IList<PortConfig>? a, IList<PortConfig>? b)
    {
        var countA = a?.Count ?? 0;
        var countB = b?.Count ?? 0;
        if (countA == 0 && countB == 0) return true;
        if (countA != countB || a is null || b is null) return false;

        var listA = a.Select(p => $"{p.Protocol?.ToLowerInvariant()}|{p.TargetPort}|{p.PublishedPort}|{p.PublishMode}").ToHashSet(StringComparer.Ordinal);
        var listB = b.Select(p => $"{p.Protocol?.ToLowerInvariant()}|{p.TargetPort}|{p.PublishedPort}|{p.PublishMode}").ToHashSet(StringComparer.Ordinal);
        return listA.SetEquals(listB);
    }

    private static SaveGameServerRequestDto CreateSaveRequest(GameServerModel server, string volumeBindingLayout)
    {
        return new SaveGameServerRequestDto
        {
            ServerId = server.ServerId,
            Name = server.Name,
            Description = server.Description,
            GameTypeRevisionId = server.GameTypeRevisionId,
            ServiceName = server.ServiceName,
            Status = server.Status,
            VolumeBindingLayout = volumeBindingLayout,
            Ports = server.Ports
                .Select(p => new GameServerPortDto
                {
                    ContainerPort = p.ContainerPort,
                    Protocol = p.Protocol,
                    PublishedPort = p.PublishedPort
                })
                .ToList(),
            Settings = server.Settings
                .Select(s => new GameServerSettingDto
                {
                    SettingKey = s.SettingKey,
                    Value = s.Value
                })
                .ToList()
        };
    }

    private async Task<List<VolumeSetupResolution>> ResolveNewServerVolumesAsync(
        GameServerModel server,
        GameType gameType,
        GameTypeRevision revision,
        string layout,
        CancellationToken cancellationToken)
    {
        var resolved = await volumeSetupResolver
            .ResolveForUpdateAsync(server.ServerId, gameType.Key, revision.Volumes, server.Volumes, layout, driverOverrides: null, settingValues: BuildSettingValues(server, gameType, revision), cancellationToken)
            .ConfigureAwait(false);

        return resolved.ToList();
    }

    private async Task ProvisionVolumesAsync(
        IReadOnlyList<VolumeSetupResolution> resolutions,
        string? imageReference,
        CancellationToken cancellationToken)
    {
        foreach (var resolution in resolutions)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var provisioning = resolution.Provisioning;
            if (!string.IsNullOrWhiteSpace(imageReference) && string.IsNullOrWhiteSpace(provisioning.ImageReference))
            {
                provisioning = provisioning with { ImageReference = imageReference };
            }

            var handler = mountTypeHandlerFactory.GetHandler(provisioning.MountType);
            await handler.PrepareAsync(provisioning, cancellationToken).ConfigureAwait(false);
        }
    }

    private static IReadOnlyDictionary<string, string?> BuildSettingValues(
        GameServerModel server,
        GameType gameType,
        GameTypeRevision revision)
    {
        var tokenValues = ServerVariableExpander.BuildTokenValues(server, gameType, revision);

        var serverVariableKeys = revision.SettingDefinitions
            .Where(definition => string.Equals(definition.Metadata?.DataType, ServerVariableExpander.ServerVariableDataType, StringComparison.OrdinalIgnoreCase))
            .Select(definition => definition.SettingKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in revision.SettingDefinitions)
        {
            if (string.IsNullOrWhiteSpace(definition.SettingKey) || definition.DefaultValue is null)
            {
                continue;
            }

            values[definition.SettingKey] = serverVariableKeys.Contains(definition.SettingKey)
                ? ServerVariableExpander.Resolve(definition.DefaultValue, tokenValues)
                : definition.DefaultValue;
        }

        foreach (var setting in server.Settings)
        {
            if (string.IsNullOrWhiteSpace(setting.SettingKey))
            {
                continue;
            }

            values[setting.SettingKey] = serverVariableKeys.Contains(setting.SettingKey)
                ? ServerVariableExpander.Resolve(setting.Value, tokenValues)
                : setting.Value;
        }

        return values;
    }

    private async Task<(GameType? GameType, GameTypeRevision? Revision)> ResolveGameTypeAndRevisionAsync(
        int revisionId,
        CancellationToken cancellationToken)
    {
        var gameTypes = await gameTypeRepository.GetAllAsync(includeInactive: true).ConfigureAwait(false) ?? new List<GameType>();
        cancellationToken.ThrowIfCancellationRequested();

        var match = gameTypes
            .Where(gt => gt?.Revisions != null)
            .SelectMany(gt => gt.Revisions.Select(rev => (GameType: gt, Revision: rev)))
            .FirstOrDefault(t => t.Revision?.Id == revisionId);

        return match;
    }

    private List<Mount> BuildDockerMounts(IReadOnlyList<GameServerVolume> volumes)
    {
        return volumes
            .Select(volume => mountTypeHandlerFactory.GetHandler(volume.MountType).BuildMount(volume))
            .ToList();
    }

    private static bool DNSConfigEqual(DNSConfig? a, DNSConfig? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;

        var nsA = a.Nameservers ?? (IList<string>)Array.Empty<string>();
        var nsB = b.Nameservers ?? (IList<string>)Array.Empty<string>();

        return nsA.SequenceEqual(nsB, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsWindowsGameType(GameType? gameType) =>
        gameType != null && string.Equals(gameType.Type, "windows", StringComparison.OrdinalIgnoreCase);

    private async Task<Models.NodeAgentEndpoint?> ResolveWindowsAgentAsync(string serverId, CancellationToken cancellationToken)
    {
        if (nodeAgentDiscovery == null)
        {
            return null;
        }

        var agent = await nodeAgentDiscovery.GetAgentForServerAsync(serverId).ConfigureAwait(false);
        if (agent != null && string.Equals(agent.HostType, "windows", StringComparison.OrdinalIgnoreCase))
        {
            return agent;
        }

        var allAgents = await nodeAgentDiscovery.DiscoverAgentsAsync().ConfigureAwait(false);
        return allAgents.FirstOrDefault(a => string.Equals(a.HostType, "windows", StringComparison.OrdinalIgnoreCase) && a.IsHealthy)
            ?? allAgents.FirstOrDefault(a => string.Equals(a.HostType, "windows", StringComparison.OrdinalIgnoreCase));
    }

    private async Task ApplyWindowsBepInExAsync(
        string agentUrl,
        string serverId,
        WindowsBepInExInstallRequest? request,
        CancellationToken cancellationToken)
    {
        if (windowsAgentOperations is null || request is null)
        {
            return;
        }

        logger.LogInformation("Applying BepInEx configuration (Enabled={Enabled}) for Windows server {ServerId} on {AgentUrl}",
            request.Enabled, serverId, agentUrl);

        WindowsBepInExInstallResult? result;
        if (request.Enabled && GameTypeAssetStore.TryParseAssetUri(request.DownloadUrl, out var assetGameTypeKey, out var assetFileName))
        {
            if (!GameTypeAssetStore.TryResolveAssetFile(assetGameTypeKey, assetFileName, out var assetPath))
            {
                throw new FileNotFoundException(
                    $"Bundled GameType asset '{assetGameTypeKey}/{assetFileName}' was not found under 'Assets/GameTypes/{assetGameTypeKey}/{assetFileName}' in GameServer.API. Place the BepInEx archive there or set BEPINEX_DOWNLOAD_URL to an external URL or Windows local zip path.");
            }

            logger.LogInformation("Streaming bundled GameType asset '{AssetPath}' for Windows server {ServerId} to {AgentUrl}",
                assetPath, serverId, agentUrl);

            await using var assetStream = File.OpenRead(assetPath);
            result = await windowsAgentOperations
                .InstallBepInExArchiveAsync(agentUrl, request, assetStream, assetFileName, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            result = await windowsAgentOperations
                .InstallBepInExAsync(agentUrl, request, cancellationToken)
                .ConfigureAwait(false);
        }

        if (result is null || !result.Success)
        {
            throw new InvalidOperationException(
                $"BepInEx setup failed for Windows server '{serverId}': {result?.Message ?? "Windows Agent did not return a valid result."}");
        }

        logger.LogInformation("BepInEx configuration completed for Windows server {ServerId}: {Message}", serverId, result.Message);
    }

    private async Task WriteWindowsConfigFilesAsync(
        string agentUrl,
        string serverId,
        IReadOnlyList<WindowsGeneratedFile> files,
        CancellationToken cancellationToken)
    {
        if (windowsAgentOperations is null || files.Count == 0)
        {
            return;
        }

        foreach (var file in files)
        {
            var written = string.IsNullOrWhiteSpace(file.RootPath)
                ? await windowsAgentOperations
                    .WriteServerFileAsync(agentUrl, serverId, file.SubPath, file.Content, cancellationToken)
                    .ConfigureAwait(false)
                : await windowsAgentOperations
                    .WriteServerFileAsync(agentUrl, serverId, file.SubPath, file.Content, file.RootPath, cancellationToken)
                    .ConfigureAwait(false);

            if (!written)
            {
                throw new InvalidOperationException($"Failed to write configuration file '{file.SubPath}' for Windows server '{serverId}'.");
            }

            logger.LogInformation("Wrote Windows server configuration file '{SubPath}' (root='{RootPath}') for server {ServerId}",
                file.SubPath, file.RootPath ?? WindowsServerVolumeResolver.InstanceRootToken, serverId);
        }
    }

    private async Task ConfigureWindowsNlbForwardingAsync(
        GameServerModel server,
        GameType gameType,
        GameTypeRevision revision,
        Models.NodeAgentEndpoint winAgent,
        Dictionary<string, string?> effectiveSettings,
        CancellationToken cancellationToken)
    {
        var desiredPorts = BuildDesiredWindowsPorts(server, revision, effectiveSettings);
        if (desiredPorts.Count == 0)
        {
            return;
        }

        // 1. Validate all NLB (Swarm-exposed) ports are available on Docker Swarm.
        if (swarmPortAvailabilityService is not null)
        {
            var swarmChecks = desiredPorts
                .Select(p => new SwarmPortCheckRequest(p.NlbPort, p.Protocol))
                .ToList();
            var swarmResults = await swarmPortAvailabilityService
                .CheckPortsAsync(swarmChecks, server.ServerId, cancellationToken)
                .ConfigureAwait(false);

            var unavailableOnSwarm = swarmResults.FirstOrDefault(r => !r.IsAvailable);
            if (unavailableOnSwarm is not null)
            {
                throw new InvalidOperationException(
                    unavailableOnSwarm.Reason ?? $"Port {unavailableOnSwarm.Port}/{unavailableOnSwarm.Protocol} is not available on Docker Swarm.");
            }
        }

        // 2. Check target ports on the Windows Agent (skip if this exact server is already running there).
        var runningInfo = windowsAgentOperations is not null
            ? await windowsAgentOperations.GetServerInfoAsync(winAgent.InternalUrl, server.ServerId, cancellationToken).ConfigureAwait(false)
            : null;
        var isAlreadyRunning = runningInfo is not null && string.Equals(runningInfo.Status, "Running", StringComparison.OrdinalIgnoreCase);

        var occupiedOnWindows = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!isAlreadyRunning && windowsAgentOperations is not null)
        {
            var hostChecks = desiredPorts.Select(p => (p.TargetPort, p.Protocol)).Distinct().ToList();
            var hostUsages = await windowsAgentOperations
                .CheckPortsBatchAsync(winAgent.InternalUrl, hostChecks, cancellationToken)
                .ConfigureAwait(false);

            foreach (var usage in (hostUsages ?? []).Where(u => u.IsInUse))
            {
                occupiedOnWindows.Add($"{usage.Port}/{usage.Protocol.ToLowerInvariant()}");
            }
        }

        var forwards = new List<WindowsNlbPortForward>(desiredPorts.Count);
        var allocatedLocalTcpPorts = new HashSet<int>();

        foreach (var port in desiredPorts)
        {
            var isUdp = string.Equals(port.Protocol, "udp", StringComparison.OrdinalIgnoreCase);
            if (isUdp)
            {
                if (port.NlbPort != port.TargetPort)
                {
                    throw new InvalidOperationException(
                        $"UDP port {port.NlbPort}/udp on Windows server '{server.ServerId}' must use the same port on both the NLB and Windows Agent (target was {port.TargetPort}).");
                }

                if (occupiedOnWindows.Contains($"{port.TargetPort}/udp"))
                {
                    throw new InvalidOperationException(
                        $"UDP port {port.TargetPort}/udp is already in use on Windows Agent '{winAgent.NodeName}'.");
                }

                forwards.Add(new WindowsNlbPortForward(port.NlbPort, port.TargetPort, "udp"));
                if (port.TargetPort != port.OriginalContainerPort)
                {
                    UpdateMappedSettingForPort(revision, effectiveSettings, port.OriginalContainerPort, "udp", port.TargetPort);
                }
            }
            else
            {
                var targetTcpPort = port.TargetPort;
                if (occupiedOnWindows.Contains($"{targetTcpPort}/tcp") || allocatedLocalTcpPorts.Contains(targetTcpPort))
                {
                    var remapped = windowsAgentOperations is not null
                        ? await windowsAgentOperations.AllocateLocalPortAsync(winAgent.InternalUrl, "tcp", targetTcpPort + 1, cancellationToken).ConfigureAwait(false)
                        : null;

                    if (!remapped.HasValue || allocatedLocalTcpPorts.Contains(remapped.Value))
                    {
                        throw new InvalidOperationException(
                            $"TCP port {targetTcpPort}/tcp is in use on Windows Agent '{winAgent.NodeName}' and no alternate local TCP port could be allocated.");
                    }

                    logger.LogInformation(
                        "Remapped Windows Agent TCP target port for server {ServerId}: NLB {NlbPort}/tcp -> Windows {TargetPort}/tcp (requested {RequestedPort}/tcp was busy)",
                        server.ServerId, port.NlbPort, remapped.Value, targetTcpPort);

                    UpdateMappedSettingForPort(revision, effectiveSettings, port.OriginalContainerPort, "tcp", remapped.Value);
                    targetTcpPort = remapped.Value;
                }

                allocatedLocalTcpPorts.Add(targetTcpPort);
                forwards.Add(new WindowsNlbPortForward(port.NlbPort, targetTcpPort, "tcp"));
            }
        }

        if (traefikWindowsNlbService is not null)
        {
            var routeSpec = new WindowsNlbRouteSpec(
                ServerId: server.ServerId,
                ServiceName: string.IsNullOrWhiteSpace(server.ServiceName) ? $"{gameType.Key}-{server.ServerId}" : server.ServiceName,
                AgentHost: SwarmWindowsProxyNlbService.FormatHost(winAgent.InternalUrl),
                Ports: forwards);

            await traefikWindowsNlbService.ApplyRouteAsync(routeSpec, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed record DesiredWindowsPort(int OriginalContainerPort, int NlbPort, int TargetPort, string Protocol);

    private static List<DesiredWindowsPort> BuildDesiredWindowsPorts(
        GameServerModel server,
        GameTypeRevision revision,
        IReadOnlyDictionary<string, string?> effectiveSettings)
    {
        var desired = new List<DesiredWindowsPort>();

        if (server.Ports is { Count: > 0 })
        {
            foreach (var p in server.Ports)
            {
                var proto = string.Equals(p.Protocol, "udp", StringComparison.OrdinalIgnoreCase) ? "udp" : "tcp";
                var nlbPort = p.PublishedPort > 0 ? p.PublishedPort : p.ContainerPort;
                // UDP on Windows Agent has no NAT translation and must bind the same port as the NLB.
                // TCP can bind the template port (or be remapped if busy on the Windows host).
                var targetPort = proto == "udp"
                    ? nlbPort
                    : (p.ContainerPort > 0 ? p.ContainerPort : nlbPort);

                if (nlbPort > 0)
                {
                    desired.Add(new DesiredWindowsPort(p.ContainerPort > 0 ? p.ContainerPort : nlbPort, nlbPort, targetPort, proto));
                }
            }
        }
        else
        {
            foreach (var revPort in revision.Ports.OrderBy(p => p.DisplayOrder))
            {
                var proto = string.Equals(revPort.Protocol, "udp", StringComparison.OrdinalIgnoreCase) ? "udp" : "tcp";
                var resolvedPort = revPort.ContainerPort;

                // Honor port-mapped setting overrides when server.Ports is empty
                var mappedSetting = revision.SettingDefinitions.FirstOrDefault(def =>
                    def.Metadata?.PortMappings?.Any(pm =>
                        pm.TargetContainerPort == revPort.ContainerPort &&
                        string.Equals(pm.TargetProtocol, proto, StringComparison.OrdinalIgnoreCase)) == true);

                if (mappedSetting is not null &&
                    effectiveSettings.TryGetValue(mappedSetting.SettingKey, out var rawVal) &&
                    int.TryParse(rawVal, out var settingPort) &&
                    settingPort > 0)
                {
                    resolvedPort = settingPort;
                }

                if (resolvedPort > 0)
                {
                    desired.Add(new DesiredWindowsPort(revPort.ContainerPort, resolvedPort, resolvedPort, proto));
                }
            }
        }

        return desired;
    }

    private static void UpdateMappedSettingForPort(
        GameTypeRevision revision,
        Dictionary<string, string?> effectiveSettings,
        int originalContainerPort,
        string protocol,
        int newTargetPort)
    {
        foreach (var def in revision.SettingDefinitions)
        {
            var matchesMapping = def.Metadata?.PortMappings?.Any(pm =>
                pm.TargetContainerPort == originalContainerPort &&
                string.Equals(pm.TargetProtocol, protocol, StringComparison.OrdinalIgnoreCase)) == true;

            if (matchesMapping)
            {
                effectiveSettings[def.SettingKey] = newTargetPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }
    }
}
