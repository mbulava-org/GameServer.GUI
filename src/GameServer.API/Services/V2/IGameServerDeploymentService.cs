namespace GameServer.API.Services.V2;

/// <summary>
/// Abstraction for V2 GameServer deployment lifecycle operations used by background monitors.
/// </summary>
public interface IGameServerDeploymentService
{
    /// <summary>
    /// Removes the Swarm service (or stops the Windows agent process) for a V2 GameServer if it exists.
    /// </summary>
    Task RemoveAsync(string serverId, CancellationToken cancellationToken = default);
}
