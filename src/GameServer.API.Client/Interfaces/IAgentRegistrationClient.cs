using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR.Client;

namespace GameServer.API.Client.Interfaces
{
    /// <summary>
    /// Payload sent by a Docker or Windows node agent when registering with GameServer.API.
    /// </summary>
    public sealed class AgentRegistrationPayload
    {
        public string NodeId { get; set; } = string.Empty;
        public string NodeName { get; set; } = string.Empty;
        public string InternalUrl { get; set; } = string.Empty;
        public List<string> Capabilities { get; set; } = new();
        public DateTime RegisteredAt { get; set; } = DateTime.UtcNow;
        public string HostType { get; set; } = "docker";
        public bool IsManagerNode { get; set; }
        public Dictionary<string, string> NodeLabels { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public string? AgentVersion { get; set; }
    }

    /// <summary>
    /// Periodic heartbeat payload sent by a node agent to GameServer.API.
    /// </summary>
    public sealed class AgentHeartbeatPayload
    {
        public string NodeId { get; set; } = string.Empty;
        public List<string>? ContainerIds { get; set; }
        public List<string>? ServerIds { get; set; }
        public string Health { get; set; } = "healthy";
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
        public object? SystemMetrics { get; set; }
    }

    /// <summary>
    /// SignalR client for node agent registration, heartbeats, and Swarm port checks against /hubs/agentregistration.
    /// </summary>
    public interface IAgentRegistrationClient : IAsyncDisposable
    {
        bool IsConnected { get; }
        HubConnectionState State { get; }

        event Func<Exception?, Task>? Reconnecting;
        event Func<string?, Task>? Reconnected;
        event Func<Exception?, Task>? Closed;

        Task StartAsync(CancellationToken cancellationToken = default);
        Task StopAsync(CancellationToken cancellationToken = default);
        Task RegisterAgentAsync(AgentRegistrationPayload registration, CancellationToken cancellationToken = default);
        Task SendHeartbeatAsync(AgentHeartbeatPayload heartbeat, CancellationToken cancellationToken = default);
        Task<IReadOnlyList<SwarmPortAvailabilityResult>> CheckSwarmPortsAvailabilityAsync(
            IEnumerable<SwarmPortCheckRequest> ports,
            string? excludeServerId = null,
            CancellationToken cancellationToken = default);
        Task<Dictionary<string, string?>> GetDistributedConfigurationAsync(CancellationToken cancellationToken = default);
        Task UpdateManagedContainersAsync(object snapshot, CancellationToken cancellationToken = default);
        IDisposable OnPrimaryServiceShuttingDown(Func<string?, Task> handler);
    }
}
