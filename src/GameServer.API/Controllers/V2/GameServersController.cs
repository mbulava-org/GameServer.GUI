using GameServer.API.Dtos.V2;
using GameServer.API.Services.V2;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GameServer.API.Controllers.V2;

[ApiController]
[Route("api/v2/gameservers")]
[Authorize]
public sealed class GameServersController(
    GameServerQueryService queryService,
    GameServerCommandService commandService,
    ILogger<GameServersController> logger,
    IServerAuthorizationService? serverAuthorizationService = null,
    Repositories.V2.IGameServerResourceUtilizationRepository? resourceUtilizationRepository = null,
    IGameServerResourceCollector? resourceCollector = null,
    Interfaces.IServerResourceMonitor? resourceMonitor = null,
    Repositories.V2.IGroupRepository? groupRepository = null,
    Interfaces.IServiceOperations? serviceOperations = null,
    Services.NodeAgentClient? nodeAgentClient = null,
    Interfaces.INodeAgentDiscovery? nodeAgentDiscovery = null,
    IContainerImageUpdateService? imageUpdateService = null,
    Interfaces.IWindowsAgentOperations? windowsAgentOperations = null,
    Repositories.V2.IGameTypeRepository? gameTypeRepository = null) : ControllerBase
{
    /// <summary>
    /// Gets the V2 GameServer list.
    /// </summary>
    [HttpGet]
    [ProducesResponseType(200, Type = typeof(IEnumerable<GameServerListItemDto>))]
    public async Task<ActionResult<IReadOnlyList<GameServerListItemDto>>> GetAll([FromQuery] bool includeDeleted = false, CancellationToken cancellationToken = default)
    {
        _ = nodeAgentClient;
        logger.LogDebug("Getting V2 game servers (IncludeDeleted={IncludeDeleted})", includeDeleted);
        var servers = await queryService.GetListAsync(includeDeleted, cancellationToken);
        if (serverAuthorizationService is not null)
        {
            var accessibleServerIds = await serverAuthorizationService.GetAccessibleServerIdsAsync(User, cancellationToken);
            if (accessibleServerIds is not null)
            {
                var accessibleSet = accessibleServerIds.ToHashSet();
                servers = servers.Where(s => accessibleSet.Contains(s.ServerId)).ToList();
            }
        }

        if (imageUpdateService is not null)
        {
            servers = servers.Select(s =>
            {
                var cached = imageUpdateService.GetCachedUpdateStatus(s.ServerId);
                return cached is not null
                    ? s with
                    {
                        IsUpdateAvailable = cached.IsUpdateAvailable,
                        ImageDigest = cached.CurrentDigest,
                        LatestImageDigest = cached.LatestDigest
                    }
                    : s;
            }).ToList();
        }

        return Ok(servers);
    }

    /// <summary>
    /// Gets the V2 GameServer detail payload for a specific server id.
    /// </summary>
    [HttpGet("{serverId}")]
    [ProducesResponseType(200, Type = typeof(GameServerDetailDto))]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<ActionResult<GameServerDetailDto>> GetByServerId(string serverId, CancellationToken cancellationToken = default)
    {
        if (serverAuthorizationService is not null && !await serverAuthorizationService.CanViewServerAsync(User, serverId, cancellationToken))
        {
            return Forbid();
        }

        var server = await queryService.GetByServerIdAsync(serverId, User, cancellationToken);
        if (server is null)
        {
            logger.LogDebug("V2 game server '{ServerId}' was not found", serverId);
            return NotFound();
        }

        if (imageUpdateService is not null)
        {
            var cached = imageUpdateService.GetCachedUpdateStatus(serverId);
            if (cached is not null)
            {
                server = server with
                {
                    IsUpdateAvailable = cached.IsUpdateAvailable,
                    ImageDigest = cached.CurrentDigest,
                    LatestImageDigest = cached.LatestDigest,
                    ImageUpdateStatus = cached
                };
            }
        }

        return Ok(server);
    }

    /// <summary>
    /// Validates a V2 GameServer request.
    /// </summary>
    [HttpPost("validate")]
    [ProducesResponseType(200, Type = typeof(GameServerValidationResultDto))]
    [ProducesResponseType(400)]
    public async Task<ActionResult<GameServerValidationResultDto>> Validate([FromBody] SaveGameServerRequestDto request, CancellationToken cancellationToken = default)
    {
        try
        {
            var validation = await commandService.ValidateAsync(request, cancellationToken);
            return Ok(validation);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    /// <summary>
    /// Produces a dry-run preview of the Swarm service that would be created for a request.
    /// </summary>
    [HttpPost("preview")]
    [ProducesResponseType(200, Type = typeof(GameServerDeploymentPreviewDto))]
    [ProducesResponseType(400)]
    public async Task<ActionResult<GameServerDeploymentPreviewDto>> Preview([FromBody] SaveGameServerRequestDto request, CancellationToken cancellationToken = default)
    {
        try
        {
            var preview = await commandService.PreviewAsync(request, cancellationToken);
            return Ok(preview);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    /// <summary>
    /// Checks whether the supplied published ports are available for the given server.
    /// </summary>
    [HttpPost("ports/availability")]
    [ProducesResponseType(200, Type = typeof(GameServerPortAvailabilityResultDto))]
    [ProducesResponseType(400)]
    public async Task<ActionResult<GameServerPortAvailabilityResultDto>> CheckPortAvailability([FromBody] GameServerPortAvailabilityRequestDto request, CancellationToken cancellationToken = default)
    {
        try
        {
            var availability = await commandService.CheckPortAvailabilityAsync(request, cancellationToken);
            return Ok(availability);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    /// <summary>
    /// Creates a V2 GameServer.
    /// </summary>
    [HttpPost]
    [ProducesResponseType(201, Type = typeof(GameServerDetailDto))]
    [ProducesResponseType(400)]
    public async Task<ActionResult<GameServerDetailDto>> Create([FromBody] SaveGameServerRequestDto request, CancellationToken cancellationToken = default)
    {
        try
        {
            var currentUserIdClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            int? currentUserId = int.TryParse(currentUserIdClaim, out var parsedId) ? parsedId : null;

            var created = await commandService.CreateAsync(request, currentUserId, User, cancellationToken);

            if (request.InitialGroupId.HasValue && groupRepository is not null)
            {
                if (!User.IsInRole("Admin"))

                {

                    if (currentUserId is null)

                    {

                        return Forbid();

                    }



                    var userGroupIds = await groupRepository.GetUserGroupIdsAsync(currentUserId.Value, cancellationToken).ConfigureAwait(false);

                    if (!userGroupIds.Contains(request.InitialGroupId.Value))

                    {

                        return Forbid();

                    }

                }



                var accessLevel = string.Equals(request.InitialGroupAccessLevel, "View", StringComparison.OrdinalIgnoreCase) ? "View" : "Edit";
                await groupRepository.AddOrUpdateServerAccessAsync(
                    request.InitialGroupId.Value,
                    created.ServerId,
                    accessLevel,
                    cancellationToken).ConfigureAwait(false);

            }

            return CreatedAtAction(nameof(GetByServerId), new { serverId = created.ServerId }, created);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
    }

    /// <summary>
    /// Updates a V2 GameServer.
    /// </summary>
    [HttpPut("{serverId}")]
    [ProducesResponseType(200, Type = typeof(GameServerDetailDto))]
    [ProducesResponseType(400)]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<ActionResult<GameServerDetailDto>> Update(string serverId, [FromBody] SaveGameServerRequestDto request, CancellationToken cancellationToken = default)
    {
        if (serverAuthorizationService is not null && !await serverAuthorizationService.CanEditServerAsync(User, serverId, cancellationToken))
        {
            return Forbid();
        }

        try
        {
            var updated = await commandService.UpdateAsync(serverId, request, User, cancellationToken);
            return Ok(updated);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(ex.Message);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    /// <summary>
    /// Starts the Swarm service for a V2 GameServer.
    /// </summary>
    [HttpPost("{serverId}/start")]
    [ProducesResponseType(200, Type = typeof(GameServerDetailDto))]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<ActionResult<GameServerDetailDto>> Start(string serverId, CancellationToken cancellationToken = default)
    {
        if (serverAuthorizationService is not null && !await serverAuthorizationService.CanEditServerAsync(User, serverId, cancellationToken))
        {
            return Forbid();
        }

        try
        {
            var server = await commandService.StartAsync(serverId, User, cancellationToken);
            return Ok(server);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    /// <summary>
    /// Stops the Swarm service for a V2 GameServer.
    /// </summary>
    [HttpPost("{serverId}/stop")]
    [ProducesResponseType(200, Type = typeof(GameServerDetailDto))]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<ActionResult<GameServerDetailDto>> Stop(string serverId, CancellationToken cancellationToken = default)
    {
        if (serverAuthorizationService is not null && !await serverAuthorizationService.CanEditServerAsync(User, serverId, cancellationToken))
        {
            return Forbid();
        }

        try
        {
            var server = await commandService.StopAsync(serverId, User, cancellationToken);
            return Ok(server);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    /// <summary>
    /// Restarts the Swarm service for a V2 GameServer.
    /// </summary>
    [HttpPost("{serverId}/restart")]
    [ProducesResponseType(200, Type = typeof(GameServerDetailDto))]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<ActionResult<GameServerDetailDto>> Restart(string serverId, CancellationToken cancellationToken = default)
    {
        if (serverAuthorizationService is not null && !await serverAuthorizationService.CanEditServerAsync(User, serverId, cancellationToken))
        {
            return Forbid();
        }

        try
        {
            var server = await commandService.RestartAsync(serverId, User, cancellationToken);
            return Ok(server);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    /// <summary>
    /// Redeploys and updates the Swarm service for a V2 GameServer.
    /// </summary>
    [HttpPost("{serverId}/redeploy")]
    [ProducesResponseType(200, Type = typeof(GameServerDetailDto))]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<ActionResult<GameServerDetailDto>> Redeploy(string serverId, CancellationToken cancellationToken = default)
    {
        if (serverAuthorizationService is not null && !await serverAuthorizationService.CanEditServerAsync(User, serverId, cancellationToken))
        {
            return Forbid();
        }

        try
        {
            var server = await commandService.RedeployAsync(serverId, User, cancellationToken);
            return Ok(server);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    /// <summary>
    /// Deletes a V2 GameServer.
    /// </summary>
    [HttpDelete("{serverId}")]
    [ProducesResponseType(204)]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> Delete(string serverId, [FromQuery] bool softDelete = true, CancellationToken cancellationToken = default)
    {
        if (serverAuthorizationService is not null && !await serverAuthorizationService.CanEditServerAsync(User, serverId, cancellationToken))
        {
            return Forbid();
        }

        try
        {
            await commandService.DeleteAsync(serverId, softDelete, cancellationToken);
            return NoContent();
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    /// <summary>
    /// Gets calculated historical resource utilization points for a V2 GameServer.
    /// </summary>
    [HttpGet("{serverId}/resources/history")]
    [ProducesResponseType(200, Type = typeof(GameServerCalculatedResourceHistoryDto))]
    [ProducesResponseType(403)]
    public async Task<ActionResult<GameServerCalculatedResourceHistoryDto>> GetResourceHistory(
        string serverId,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] int maxDataPoints = 5000,
        [FromQuery] string calculation = "avg",
        CancellationToken cancellationToken = default)
    {
        if (serverAuthorizationService is not null && !await serverAuthorizationService.CanViewServerAsync(User, serverId, cancellationToken))
        {
            return Forbid();
        }

        if (to.HasValue && from.HasValue && to.Value < from.Value)
        {
            return BadRequest("The 'to' timestamp must be greater than or equal to 'from'.");
        }

        const int maxAllowed = 10000;
        maxDataPoints = Math.Clamp(maxDataPoints, 1, maxAllowed);

        var normalizedCalculation = calculation?.Trim() ?? string.Empty;
        var supportedCalculations = Enum.GetNames<Repositories.V2.ResourceHistoryCalculation>();
        if (string.IsNullOrWhiteSpace(normalizedCalculation) ||
            int.TryParse(normalizedCalculation, out _) ||
            !supportedCalculations.Any(name => name.Equals(normalizedCalculation, StringComparison.OrdinalIgnoreCase)))
        {
            var supportedValues = string.Join(
                ", ",
                supportedCalculations.Select(v => v.ToLowerInvariant()));
            return BadRequest($"Invalid calculation '{calculation}'. Supported values: {supportedValues}.");
        }

        var parsedCalculation = Enum.Parse<Repositories.V2.ResourceHistoryCalculation>(normalizedCalculation, ignoreCase: true);

        if (resourceUtilizationRepository is null)
        {
            return Ok(new GameServerCalculatedResourceHistoryDto
            {
                ServerId = serverId,
                MaxDataPoints = maxDataPoints,
                Calculation = parsedCalculation.ToString().ToLowerInvariant(),
                Points = []
            });
        }

        var result = await resourceUtilizationRepository.GetCalculatedHistoryAsync(
            serverId,
            from,
            to,
            maxDataPoints,
            parsedCalculation,
            cancellationToken);

        var dto = new GameServerCalculatedResourceHistoryDto
        {
            ServerId = result.ServerId,
            ActualFromUtc = result.ActualFromUtc,
            ActualToUtc = result.ActualToUtc,
            EffectiveBucketWidthMs = result.EffectiveBucketWidthMs,
            MaxDataPoints = result.MaxDataPoints,
            Calculation = parsedCalculation.ToString().ToLowerInvariant(),
            RawSampleCount = result.RawSampleCount,
            RatesIncomplete = result.RatesIncomplete,
            TotalsIncomplete = result.TotalsIncomplete,
            Points = result.Points.Select(p => new GameServerCalculatedResourceHistoryPointDto
            {
                Timestamp = p.Timestamp,
                SampleCount = p.SampleCount,
                CpuUsagePercent = p.CpuUsagePercent,
                MemoryUsageBytes = p.MemoryUsageBytes,
                MemoryLimitBytes = p.MemoryLimitBytes,
                MemoryUsagePercent = p.MemoryUsagePercent,
                NetworkRxKBps = p.NetworkRxKBps,
                NetworkTxKBps = p.NetworkTxKBps,
                BlockReadKBps = p.BlockReadKBps,
                BlockWriteKBps = p.BlockWriteKBps,
                NetworkRxTotalBytes = p.NetworkRxTotalBytes,
                NetworkTxTotalBytes = p.NetworkTxTotalBytes,
                BlockReadTotalBytes = p.BlockReadTotalBytes,
                BlockWriteTotalBytes = p.BlockWriteTotalBytes
            }).ToList()
        };

        return Ok(dto);
    }

    /// <summary>
    /// Gets the latest resource utilization snapshot for a V2 GameServer.
    /// </summary>
    [HttpGet("{serverId}/resources/latest")]
    [ProducesResponseType(200, Type = typeof(Models.ServerResourceUsage))]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<ActionResult<Models.ServerResourceUsage>> GetLatestResource(
        string serverId,
        CancellationToken cancellationToken = default)
    {
        if (serverAuthorizationService is not null && !await serverAuthorizationService.CanViewServerAsync(User, serverId, cancellationToken))
        {
            return Forbid();
        }

        // Try in-memory cached snapshot first
        var cached = resourceCollector?.GetCachedUsage(serverId);
        if (cached != null)
        {
            return Ok(cached);
        }

        // Fall back to on-demand snapshot
        if (resourceMonitor is not null)
        {
            var snapshot = await resourceMonitor.GetSnapshotAsync(serverId, cancellationToken);
            if (snapshot != null)
            {
                return Ok(snapshot);
            }
        }

        return NotFound();
    }

    /// <summary>
    /// Gets the per-group access for a specific server, limited to the groups the current user belongs to.
    /// Only the server's creator (or an admin) may call this endpoint.
    /// </summary>
    [HttpGet("{serverId}/group-access")]
    [ProducesResponseType(200, Type = typeof(IReadOnlyList<ServerGroupAccessRowDto>))]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<ActionResult<IReadOnlyList<ServerGroupAccessRowDto>>> GetGroupAccess(
        string serverId,
        CancellationToken cancellationToken = default)
    {
        if (groupRepository is null)
        {
            return StatusCode(StatusCodes.Status501NotImplemented);
        }

        var server = await queryService.GetByServerIdAsync(serverId, User, cancellationToken);
        if (server is null)
        {
            return NotFound();
        }

        var currentUserIdClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (!int.TryParse(currentUserIdClaim, out var currentUserId))
        {
            return Forbid();
        }

        var isAdmin = User.IsInRole("Admin");
        var isCreator = server.CreatedByUserId.HasValue && server.CreatedByUserId.Value == currentUserId;
        if (!isAdmin && !isCreator)
        {
            return Forbid();
        }

        var userGroupIds = await groupRepository.GetUserGroupIdsAsync(currentUserId, cancellationToken).ConfigureAwait(false);
        if (userGroupIds.Count == 0)
        {
            return Ok(Array.Empty<ServerGroupAccessRowDto>());
        }

        var rows = new List<ServerGroupAccessRowDto>(userGroupIds.Count);
        foreach (var groupId in userGroupIds)
        {
            var group = await groupRepository.GetByIdAsync(groupId, cancellationToken).ConfigureAwait(false);
            if (group is null)
            {
                continue;
            }

            var existing = group.ServerGroups.FirstOrDefault(sg => sg.GameServer.ServerId == serverId);
            rows.Add(new ServerGroupAccessRowDto(
                GroupId: group.Id,
                GroupName: group.Name,
                Description: group.Description,
                AccessLevel: existing?.AccessLevel ?? "None"));
        }

        return Ok(rows);
    }

    /// <summary>
    /// Sets the per-group access for a specific server for a subset of the current user's groups.
    /// Only the server's creator (or an admin) may call this endpoint.
    /// </summary>
    [HttpPut("{serverId}/group-access")]
    [ProducesResponseType(200, Type = typeof(IReadOnlyList<ServerGroupAccessRowDto>))]
    [ProducesResponseType(400)]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<ActionResult<IReadOnlyList<ServerGroupAccessRowDto>>> SetGroupAccess(
        string serverId,
        [FromBody] SetServerGroupAccessRequestDto request,
        CancellationToken cancellationToken = default)
    {
        if (groupRepository is null)
        {
            return StatusCode(StatusCodes.Status501NotImplemented);
        }

        if (request is null || request.Groups is null)
        {
            return BadRequest(new { error = "Group assignments are required." });
        }

        var server = await queryService.GetByServerIdAsync(serverId, User, cancellationToken);
        if (server is null)
        {
            return NotFound();
        }

        var currentUserIdClaim = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (!int.TryParse(currentUserIdClaim, out var currentUserId))
        {
            return Forbid();
        }

        var isAdmin = User.IsInRole("Admin");
        var isCreator = server.CreatedByUserId.HasValue && server.CreatedByUserId.Value == currentUserId;
        if (!isAdmin && !isCreator)
        {
            return Forbid();
        }

        // Defense-in-depth: only allow modifying groups the caller is a member of.
        var userGroupIds = (await groupRepository.GetUserGroupIdsAsync(currentUserId, cancellationToken).ConfigureAwait(false)).ToHashSet();

        foreach (var assignment in request.Groups)
        {
            if (!userGroupIds.Contains(assignment.GroupId))
            {
                return Forbid();
            }

            var level = assignment.AccessLevel?.Trim() ?? "None";
            if (string.Equals(level, "None", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(level))
            {
                await groupRepository.RemoveServerAccessAsync(assignment.GroupId, serverId, cancellationToken).ConfigureAwait(false);
            }
            else if (string.Equals(level, "View", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(level, "Edit", StringComparison.OrdinalIgnoreCase))
            {
                await groupRepository.AddOrUpdateServerAccessAsync(assignment.GroupId, serverId, level, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                return BadRequest(new { error = $"Invalid access level '{assignment.AccessLevel}'." });
            }
        }

        logger.LogInformation("User {UserId} updated group access for server {ServerId} ({Count} group(s)).",
            currentUserId, serverId, request.Groups.Count);

        // Return refreshed rows so the caller can update its UI.
        var refreshed = new List<ServerGroupAccessRowDto>();
        foreach (var groupId in userGroupIds)
        {
            var group = await groupRepository.GetByIdAsync(groupId, cancellationToken).ConfigureAwait(false);
            if (group is null)
            {
                continue;
            }

            var existing = group.ServerGroups.FirstOrDefault(sg => sg.GameServer.ServerId == serverId);
            refreshed.Add(new ServerGroupAccessRowDto(
                GroupId: group.Id,
                GroupName: group.Name,
                Description: group.Description,
                AccessLevel: existing?.AccessLevel ?? "None"));
        }

        return Ok(refreshed);
    }

    /// <summary>
    /// Checks for a new release of the container image tag at the source registry.
    /// </summary>
    [HttpGet("{serverId}/image-update")]
    [ProducesResponseType(200, Type = typeof(ContainerImageUpdateStatusDto))]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<ActionResult<ContainerImageUpdateStatusDto>> CheckImageUpdate(string serverId, CancellationToken cancellationToken = default)
    {
        if (serverAuthorizationService is not null && !await serverAuthorizationService.CanViewServerAsync(User, serverId, cancellationToken))
        {
            return Forbid();
        }

        if (imageUpdateService is null)
        {
            return NotFound();
        }

        try
        {
            var status = await imageUpdateService.CheckImageUpdateAsync(serverId, cancellationToken);
            return Ok(status);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    /// <summary>
    /// Updates the container to the latest image tag release and redeploys the service.
    /// </summary>
    [HttpPost("{serverId}/update-image")]
    [ProducesResponseType(200, Type = typeof(GameServerDetailDto))]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<ActionResult<GameServerDetailDto>> UpdateContainerImage(string serverId, CancellationToken cancellationToken = default)
    {
        if (serverAuthorizationService is not null && !await serverAuthorizationService.CanEditServerAsync(User, serverId, cancellationToken))
        {
            return Forbid();
        }

        if (imageUpdateService is null)
        {
            return NotFound();
        }

        try
        {
            var updated = await imageUpdateService.UpdateContainerImageAsync(serverId, User, cancellationToken);
            return Ok(updated);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to update container image for GameServer {ServerId}", serverId);
            return StatusCode(500, new ProblemDetails
            {
                Title = "Failed to update container image",
                Detail = ex.Message,
                Status = 500
            });
        }
    }

    /// <summary>
    /// Gets the list of Swarm task/container instances for a V2 GameServer.
    /// </summary>
    [HttpGet("{serverId}/instances")]
    [ProducesResponseType(200, Type = typeof(IEnumerable<GameServerInstanceInfoDto>))]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<ActionResult<IReadOnlyList<GameServerInstanceInfoDto>>> GetInstances(string serverId, CancellationToken cancellationToken = default)
    {
        if (serverAuthorizationService is not null && !await serverAuthorizationService.CanViewServerAsync(User, serverId, cancellationToken))
        {
            return Forbid();
        }

        var server = await queryService.GetByServerIdAsync(serverId, User, cancellationToken);
        if (server is null)
        {
            return NotFound();
        }

        var result = new List<GameServerInstanceInfoDto>();

        if (serviceOperations is not null && !string.IsNullOrWhiteSpace(server.ServiceName))
        {
            try
            {
                var services = await serviceOperations.ListServicesAsync(serviceName: server.ServiceName, cancellationToken: cancellationToken);
                var service = services.FirstOrDefault();
                if (service != null)
                {
                    var tasks = await serviceOperations.ListTasksAsync(
                        new global::Docker.DotNet.Models.TasksListParameters
                        {
                            Filters = new Dictionary<string, IDictionary<string, bool>>
                            {
                                ["service"] = new Dictionary<string, bool> { [service.ID] = true }
                            }
                        }, cancellationToken);

                    var hasActive = false;
                    foreach (var task in tasks.OrderByDescending(t => t.UpdatedAt ?? t.CreatedAt))
                    {
                        var containerId = task.Status?.ContainerStatus?.ContainerID;
                        var instanceId = !string.IsNullOrWhiteSpace(containerId) ? containerId : task.ID;
                        var state = task.Status?.State.ToString()?.ToLowerInvariant() ?? "unknown";
                        var isCurrent = !hasActive && (state is "running" or "starting" or "ready" or "preparing");
                        if (isCurrent)
                        {
                            hasActive = true;
                        }

                        result.Add(new GameServerInstanceInfoDto
                        {
                            InstanceId = instanceId,
                            TaskId = task.ID,
                            ContainerId = containerId,
                            NodeId = task.NodeID,
                            State = state,
                            DesiredState = task.DesiredState.ToString()?.ToLowerInvariant() ?? "unknown",
                            CreatedAt = task.CreatedAt,
                            UpdatedAt = task.UpdatedAt,
                            IsCurrent = isCurrent,
                            Slot = (int?)task.Slot,
                            Error = task.Status?.Err
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to retrieve swarm tasks for server {ServerId}", serverId);
            }
        }

        // Fallback if no tasks retrieved
        if (result.Count == 0 && resourceMonitor is not null)
        {
            try
            {
                var usage = await resourceMonitor.GetSnapshotAsync(serverId, cancellationToken);
                if (usage?.ContainerIds.Count > 0)
                {
                    for (var i = 0; i < usage.ContainerIds.Count; i++)
                    {
                        var cid = usage.ContainerIds[i];
                        result.Add(new GameServerInstanceInfoDto
                        {
                            InstanceId = cid,
                            ContainerId = cid,
                            State = "running",
                            IsCurrent = i == 0,
                            CreatedAt = usage.Timestamp,
                            UpdatedAt = usage.Timestamp
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Failed to retrieve resource snapshot for server {ServerId}", serverId);
            }
        }

        return Ok(result);
    }

    /// <summary>
    /// Gets logs for a specific instance or the active instance of a V2 GameServer.
    /// </summary>
    [HttpGet("{serverId}/logs")]
    [ProducesResponseType(200, Type = typeof(string))]
    [ProducesResponseType(403)]
    [ProducesResponseType(404)]
    public async Task<IActionResult> GetLogs(string serverId, [FromQuery] string? instanceId = null, [FromQuery] int tail = 500, CancellationToken cancellationToken = default)
    {
        if (serverAuthorizationService is not null && !await serverAuthorizationService.CanViewServerAsync(User, serverId, cancellationToken))
        {
            return Forbid();
        }

        var server = await queryService.GetByServerIdAsync(serverId, User, cancellationToken);
        if (server is null)
        {
            return NotFound();
        }

        if (nodeAgentDiscovery is null)
        {
            return Content(string.Empty, "text/plain");
        }

        try
        {
            List<string>? logs = null;

            // Check if this is a Windows server first so we never probe Docker /containers endpoints for it.
            var isWindowsServer = false;
            if (gameTypeRepository is not null)
            {
                var gameTypes = await gameTypeRepository.GetAllAsync(includeInactive: true);
                var matchingGameType = gameTypes?.FirstOrDefault(gt => gt.Revisions.Any(r => r.Id == server.GameTypeRevisionId));
                isWindowsServer = string.Equals(matchingGameType?.Type, "windows", StringComparison.OrdinalIgnoreCase);
            }

            if (isWindowsServer)
            {
                if (windowsAgentOperations is not null)
                {
                    var winAgent = await nodeAgentDiscovery.GetAgentForServerAsync(serverId);
                    if (winAgent is null || !string.Equals(winAgent.HostType, "windows", StringComparison.OrdinalIgnoreCase))
                    {
                        var allAgents = await nodeAgentDiscovery.DiscoverAgentsAsync();
                        winAgent = allAgents.FirstOrDefault(a => string.Equals(a.HostType, "windows", StringComparison.OrdinalIgnoreCase) && a.IsHealthy)
                            ?? allAgents.FirstOrDefault(a => string.Equals(a.HostType, "windows", StringComparison.OrdinalIgnoreCase));
                    }

                    if (winAgent is not null)
                    {
                        var winLogs = await windowsAgentOperations.GetServerLogsAsync(winAgent.InternalUrl, serverId, tail, cancellationToken);
                        logs = winLogs?.ToList();
                    }
                }

                var winText = logs != null && logs.Count > 0 ? string.Join("\n", logs) : string.Empty;
                return Content(winText, "text/plain; charset=utf-8");
            }

            if (!string.IsNullOrWhiteSpace(instanceId))
            {
                // Try fetching directly as a container ID
                logs = await nodeAgentDiscovery.GetContainerLogsAsync(instanceId, tail);

                // If not found and serviceOperations is available, check if instanceId was a task ID
                if (logs is null && serviceOperations is not null && !string.IsNullOrWhiteSpace(server.ServiceName))
                {
                    var services = await serviceOperations.ListServicesAsync(serviceName: server.ServiceName, cancellationToken: cancellationToken);
                    var service = services.FirstOrDefault();
                    if (service != null)
                    {
                        var tasks = await serviceOperations.ListTasksAsync(
                            new global::Docker.DotNet.Models.TasksListParameters
                            {
                                Filters = new Dictionary<string, IDictionary<string, bool>>
                                {
                                    ["service"] = new Dictionary<string, bool> { [service.ID] = true }
                                }
                            }, cancellationToken);

                        var matchingTask = tasks.FirstOrDefault(t => t.ID == instanceId);
                        var containerId = matchingTask?.Status?.ContainerStatus?.ContainerID;
                        if (!string.IsNullOrWhiteSpace(containerId))
                        {
                            logs = await nodeAgentDiscovery.GetContainerLogsAsync(containerId, tail);
                        }
                    }
                }
            }

            // Fallback: If no instance specified or container logs failed, attempt service logs or latest container logs
            if (logs is null && serviceOperations is not null && !string.IsNullOrWhiteSpace(server.ServiceName))
            {
                var services = await serviceOperations.ListServicesAsync(serviceName: server.ServiceName, cancellationToken: cancellationToken);
                var service = services.FirstOrDefault();
                if (service != null)
                {
                    logs = await nodeAgentDiscovery.GetServiceLogsAsync(service.ID, tail);
                }
            }

            var text = logs != null && logs.Count > 0 ? string.Join("\n", logs) : string.Empty;
            return Content(text, "text/plain; charset=utf-8");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to retrieve logs for server {ServerId}", serverId);
            return Content($"Error loading logs: {ex.Message}", "text/plain; charset=utf-8");
        }
    }
}
