# Agent Registration Flow

Game Server Manager uses a push-based agent registration model. Each Docker node runs an instance of `GameServer.Docker.Agent`, which connects to the Primary Service and reports its state.

## Components

| Component | Project | Responsibility |
|---|---|---|
| `AgentRegistryService` | `GameServer.Docker` | In-memory registry of connected agents, their capabilities, and container/server-to-agent mappings |
| `AgentRegistrationHub` | `GameServer.Docker` | SignalR hub at `/hubs/agentregistration` that receives registrations and heartbeats |
| `AgentRegistrationService` | `GameServer.Docker.Agent` | Docker Agent background service that pushes registration/heartbeats for Docker nodes |
| `AgentRegistrationService` | `GameServer.Windows.Agent` | Windows Agent background service that pushes registration/heartbeats for Windows hosts |
| `NodeAgentHub` | `GameServer.Docker.Agent` | Docker Agent SignalR hub at `/hubs/nodeagent` used for streaming container data |
| `WindowsAgentHub` | `GameServer.Windows.Agent` | Windows Agent SignalR hub at `/hubs/windowsagent` (and `/hubs/nodeagent`) for process data |

## Registration Flow

1. The agent starts and reads its local bootstrap `AgentRegistration:PrimaryServiceUrl`.
2. `AgentRegistrationService` opens a SignalR connection to `{PrimaryServiceUrl}/hubs/agentregistration`.
3. The agent sends its bootstrap metadata:
   - Node name
   - Capabilities (e.g., `docker`, `logs`, `exec`)
   - Internal URL used for direct API calls
4. After registration, the agent pulls curated distributed overrides from the Primary Service's `DistributedAgentConfiguration` section and overlays them onto its in-memory configuration.
5. The agent re-registers so any distributed capability or heartbeat changes take effect immediately.
6. Every 30 seconds the agent sends a heartbeat.
7. If the Primary Service disconnects or restarts, the agent reconnects, refreshes the distributed configuration, and re-registers.
8. The Primary Service marks agents unhealthy if a heartbeat is missed.
9. The Primary Service stores a container-to-agent mapping so logs, terminal, and stats requests can be routed to the correct node.

## Why This Matters

- The Primary Service does not need access to the Docker socket.
- Container operations (logs, exec, stats) always go through the node that hosts the container.
- The system works across multi-node Docker Swarm deployments.

## Configuration

### Agent (`appsettings.json`)

```json
{
  "AgentRegistration": {
	"PrimaryServiceUrl": "http://primary-service:8080/"
  }
}
```

### Primary Service

The hub is registered automatically:

```csharp
app.MapHub<Hubs.AgentRegistrationHub>("/hubs/agentregistration");
```

Optional distributed agent overrides can be supplied from the Primary Service under `DistributedAgentConfiguration`. Supported keys are flattened and sent back to the agent relative to that section:

```json
{
  "DistributedAgentConfiguration": {
    "AgentRegistration": {
      "HeartbeatIntervalSeconds": 15,
      "Capabilities": [ "logs", "exec", "stats", "attach", "services" ]
    }
  }
}
```

> The bootstrap `AgentRegistration:PrimaryServiceUrl` remains local to the agent so it can find the Primary Service before any distributed overrides are fetched.

## Troubleshooting

### Agent never shows as registered

- Verify `AgentRegistration:PrimaryServiceUrl` points to the Primary Service.
- Check that the Primary Service is running and reachable on the configured URL.
- Confirm SignalR can connect (WebSockets/long polling allowed).
- Look for registration/heartbeat errors in the agent logs.

### Logs or terminal fail for a running container

- Confirm the container's host node has a running, registered agent.
- Check the Primary Service logs for "container-to-agent" lookup failures.
- Restart the agent on the affected node if its heartbeat has expired.

## Related Documentation
 
 - [Architecture Overview](../ARCHITECTURE.md)
 - [Windows Agent Setup & Communication Guide](Windows-Agent-Setup-And-Communication.md)
 - [Terminal & Console Guide](Terminal-And-Console.md)
 - [Current Features](../CURRENT-FEATURES.md)
