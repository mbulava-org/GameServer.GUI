using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GameServer.API.Client.Interfaces;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;

namespace GameServer.API.Client.Services
{
    /// <summary>
    /// SignalR client for communicating with GameServer.API's AgentRegistrationHub (/hubs/agentregistration).
    /// </summary>
    public sealed class AgentRegistrationClient : IAgentRegistrationClient
    {
        private readonly HubConnection _hubConnection;
        private readonly ILogger<AgentRegistrationClient>? _logger;

        public bool IsConnected => _hubConnection.State == HubConnectionState.Connected;
        public HubConnectionState State => _hubConnection.State;

        public event Func<Exception?, Task>? Reconnecting
        {
            add => _hubConnection.Reconnecting += value;
            remove => _hubConnection.Reconnecting -= value;
        }

        public event Func<string?, Task>? Reconnected
        {
            add => _hubConnection.Reconnected += value;
            remove => _hubConnection.Reconnected -= value;
        }

        public event Func<Exception?, Task>? Closed
        {
            add => _hubConnection.Closed += value;
            remove => _hubConnection.Closed -= value;
        }

        public AgentRegistrationClient(
            string hubUrl,
            int[]? reconnectDelaySeconds = null,
            ILogger<AgentRegistrationClient>? logger = null)
        {
            if (string.IsNullOrWhiteSpace(hubUrl))
                throw new ArgumentException("Hub URL cannot be null or empty.", nameof(hubUrl));

            _logger = logger;

            var delays = (reconnectDelaySeconds != null && reconnectDelaySeconds.Length > 0
                    ? reconnectDelaySeconds
                    : new[] { 2, 5, 10, 30, 60 })
                .Select(s => TimeSpan.FromSeconds(s))
                .ToArray();

            _hubConnection = new HubConnectionBuilder()
                .WithUrl(hubUrl)
                .WithAutomaticReconnect(delays)
                .Build();
        }

        public AgentRegistrationClient(
            HubConnection hubConnection,
            ILogger<AgentRegistrationClient>? logger = null)
        {
            _hubConnection = hubConnection ?? throw new ArgumentNullException(nameof(hubConnection));
            _logger = logger;
        }

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            _logger?.LogDebug("Starting AgentRegistrationClient SignalR connection.");
            return _hubConnection.StartAsync(cancellationToken);
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            _logger?.LogDebug("Stopping AgentRegistrationClient SignalR connection.");
            return _hubConnection.StopAsync(cancellationToken);
        }

        public Task RegisterAgentAsync(AgentRegistrationPayload registration, CancellationToken cancellationToken = default)
        {
            if (registration == null)
                throw new ArgumentNullException(nameof(registration));

            return _hubConnection.InvokeAsync("RegisterAgent", registration, cancellationToken);
        }

        public Task SendHeartbeatAsync(AgentHeartbeatPayload heartbeat, CancellationToken cancellationToken = default)
        {
            if (heartbeat == null)
                throw new ArgumentNullException(nameof(heartbeat));

            return _hubConnection.InvokeAsync("SendHeartbeat", heartbeat, cancellationToken);
        }

        public async Task<IReadOnlyList<SwarmPortAvailabilityResult>> CheckSwarmPortsAvailabilityAsync(
            IEnumerable<SwarmPortCheckRequest> ports,
            string? excludeServerId = null,
            CancellationToken cancellationToken = default)
        {
            if (ports == null)
                throw new ArgumentNullException(nameof(ports));

            var portList = ports.ToList();
            if (portList.Count == 0)
            {
                return Array.Empty<SwarmPortAvailabilityResult>();
            }

            var results = await _hubConnection
                .InvokeAsync<List<SwarmPortAvailabilityResult>>(
                    "CheckSwarmPortsAvailability",
                    portList,
                    excludeServerId,
                    cancellationToken)
                .ConfigureAwait(false);

            return results ?? new List<SwarmPortAvailabilityResult>();
        }

        public async Task<Dictionary<string, string?>> GetDistributedConfigurationAsync(
            CancellationToken cancellationToken = default)
        {
            var snapshot = await _hubConnection
                .InvokeAsync<Dictionary<string, string?>?>("GetDistributedConfiguration", cancellationToken)
                .ConfigureAwait(false);

            return snapshot ?? new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        }

        public Task UpdateManagedContainersAsync(object snapshot, CancellationToken cancellationToken = default)
        {
            if (snapshot == null)
                throw new ArgumentNullException(nameof(snapshot));

            return _hubConnection.InvokeAsync("UpdateManagedContainers", snapshot, cancellationToken);
        }

        public IDisposable OnPrimaryServiceShuttingDown(Func<string?, Task> handler)
        {
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));

            return _hubConnection.On<string>("PrimaryServiceShuttingDown", message => handler(message));
        }

        public ValueTask DisposeAsync()
        {
            return _hubConnection.DisposeAsync();
        }
    }
}
