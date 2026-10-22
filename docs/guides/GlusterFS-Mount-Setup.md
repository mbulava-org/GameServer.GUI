# GlusterFS Mount Type Setup Guide

The `glusterfs` mount type stores game server data on a replicated GlusterFS volume that is mounted on the Swarm nodes. Each server volume is exposed to the container as a Docker **bind mount** pointing at a path on that GlusterFS mount, so data survives node failures and can follow the server between nodes in the same group.

Implementation: [GlusterFsMountTypeHandler.cs](../../src/GameServer.API/Services/V2/MountTypeHandlers/GlusterFsMountTypeHandler.cs). See also [V2-Volume-Setup.md](V2-Volume-Setup.md) for the general volume model.

## How it works

1. A `GameTypeVolume` in a revision sets `MountType = glusterfs`.
2. The resolver reads the `MountTypeConfig` with key `glusterfs` and computes a host path under `BasePath`.
3. Before deploy, the handler asks an agent on a node labeled `<NodeLabel>=<Group>` to create the directory (or empty file) with the right owner/permissions. If no agent is found it falls back to creating the path locally on the API host.
4. The spec builder emits a `bind` mount (`rprivate` propagation) from the resolved host path to the container path.
5. A placement constraint `node.labels.<NodeLabel> == <Group>` is added automatically so the service only runs on nodes that have the Gluster mount.

## Prerequisites

1. **A working GlusterFS volume** mounted at the same path on every node in the group (default `/gluster/gv0`):
   ```bash
   # on each node
   sudo mount -t glusterfs gluster-host:/gv0 /gluster/gv0
   # persist in /etc/fstab
   gluster-host:/gv0  /gluster/gv0  glusterfs  defaults,_netdev  0 0
   ```
2. **Swarm node label and Agent label**:
   Label the Swarm node so the placement constraint matches:
   ```bash
   docker node update --label-add glusterfs=Group1 <node-name>
   ```
   **Important:** Worker nodes in Swarm cannot inspect Swarm node labels through the Docker API. You **must** also set the environment variable `GLUSTERFS_GROUP=Group1` on the `gameserver-agent` service (or pass `NODE_LABELS=glusterfs=Group1`). When the agent registers with the API, it advertises this label so the API knows this agent resides on a GlusterFS-enabled node.

3. **A Docker Agent running on those nodes with the Gluster mount attached**:
   Because `gameserver-agent` runs as a Docker container, it needs access to the host's Gluster mount to create initial folders, copy baseline files, and serve the web file browser.
   In your `gameserver-agent` service definition, add the volume mount:
   ```yaml
   volumes:
     - /var/run/docker.sock:/var/run/docker.sock
     - /gluster:/gluster
   ```
   *(Without `- /gluster:/gluster`, `Directory.CreateDirectory` creates the path inside the agent container's private overlay layer rather than on the host's Gluster filesystem, causing Swarm task creation to fail with `bind source path does not exist`.)*

## Configuring the mount type

Go to **Settings → Mount Types** (`/settings/mount-types`) and create/edit the config with key `glusterfs`. Values live in the config's `Options` dictionary.

| Option | Default | Description |
|---|---|---|
| `BasePath` (alias `LocalPath`) | `/gluster/gv0` | Gluster mount point on the host. |
| `DevicePathFormat` | `gameservers/{gameTypeKey}/{serverId}` | Path under `BasePath`. Tokens: `{gameTypeKey}`, `{serverId}`, `{Source}`. |
| `Group` | `Group1` | Value of the node label used in the placement constraint. |
| `NodeLabel` | `glusterfs` | Name of the node label used in the constraint and agent lookup. |
| `DefaultReadOnly`, `DefaultOwnerUid`, `DefaultOwnerGid`, `DefaultPermissions` | – | Standard defaults applied to the volume. |

Example options:

```json
{
  "BasePath": "/gluster/gv0",
  "DevicePathFormat": "gameservers/{gameTypeKey}/{serverId}",
  "Group": "Group1",
  "NodeLabel": "glusterfs",
  "DefaultOwnerUid": "1000",
  "DefaultOwnerGid": "1000",
  "DefaultPermissions": "0755"
}
```

## Using it in a GameType

In the GameType revision volumes editor, add a volume with the container path and select `glusterfs` as the mount type. Servers created from the revision get a `GameServerVolume` snapshot automatically.

## Resolved paths

| Volume kind | Host path |
|---|---|
| Folder | `{BasePath}/{DevicePathFormat}/folders/{container path with '/' replaced by '-'}` |
| File bind | `{BasePath}/{DevicePathFormat}/files/{container file path}` |

Example: Minecraft server `srv1`, container path `/data` →
`/gluster/gv0/gameservers/minecraft/srv1/folders/data`.

## Snapshot (`DriverOptionsJson`)

The resolved values are frozen on the `GameServerVolume`:

```json
{
  "hostPath": "/gluster/gv0/gameservers/minecraft/srv1/folders/data",
  "group": "Group1",
  "nodeLabel": "glusterfs",
  "targetType": "Folder",
  "containerPath": "/data"
}
```

The mount and the placement constraint are built from this snapshot, so later edits to the mount type config do not affect existing servers.

## Placement behavior

- Constraint added: `node.labels.glusterfs == Group1` (using the snapshot's `nodeLabel`/`group`).
- If the revision already has a constraint starting with `node.labels.<nodeLabel>`, no duplicate is added.
- Multiple Gluster groups: use a different `Group` (and optionally `NodeLabel`) in the mount type config, and label nodes accordingly.

## File browser

The server files feature uses the same host path. It reads/writes through the Gluster agent when available, and falls back to the local Gluster path if the API host has the mount.

## Troubleshooting

| Symptom | Check |
|---|---|
| Service stays `pending` with "no suitable node" | Nodes are labeled `glusterfs=<Group>` and match the snapshot's group. |
| Container fails: bind source path does not exist | Gluster is mounted on the scheduled node at `BasePath`; agent logged `ensure-directory` failure. |
| Permission denied in container | Set `DefaultOwnerUid`/`DefaultOwnerGid`/`DefaultPermissions` to match the container user. |
| Directories created on the API host, not on Gluster | No agent found for the label/group; check agent registration and `GLUSTERFS_GROUP`. |
| Changed config but existing server unchanged | Expected; snapshots are immutable. Recreate the volume snapshot for the server. |
