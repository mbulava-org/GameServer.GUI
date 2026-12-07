namespace GameServer.API.Configurations
{
    /// <summary>
    /// Network configuration options for Docker services.
    /// </summary>
    public class NetworkOptions
    {
        /// <summary>
        /// The default overlay network name for gameserver services.
        /// </summary>
        public const string DefaultNetworkName = "gameserver-network";

        /// <summary>
        /// The network name used for agent-to-primary service communication.
        /// Services typically don't need to join this network as they expose their needed ports.
        /// May be used in the future for service-to-service communication.
        /// </summary>
        public string? NetworkName { get; set; }

        /// <summary>
        /// The IP address of the primary DNS service the Service/Container should use for name resolution beyond other docker service endpoints.
        /// </summary>
        public string? DNS1 { get; set; }

        /// <summary>
        /// The network name where the load balancer (e.g., Traefik) is running.
        /// Services with web hosts will be attached to this network for reverse proxy discovery.
        /// Default: "traefik-public"
        /// </summary>
        public string? LoadBalancerNetwork { get; set; } = "traefik_proxy";

        /// <summary>
        /// The load balancer provider to use for generating discovery labels.
        /// Supported values: "traefik", "none"
        /// Default: "traefik"
        /// </summary>
        public string LoadBalancerProvider { get; set; } = "traefik";

        public string WebHostsAllowedEntryPoint { get; set; } = "websecure";

        public string CertificateResolverName { get; set; } = "myresolver";

        /// <summary>
        /// The router priority for WebHost PathRegexp routes so they take precedence over Host-only routes.
        /// Default: 10000
        /// </summary>
        public int WebHostsRouterPriority { get; set; } = 10000;

        /// <summary>
        /// Whether to generate response body URL rewriting middleware labels for WebHosts.
        /// Default: true
        /// </summary>
        public bool EnableResponseBodyRewrite { get; set; } = true;

        /// <summary>
        /// The Traefik plugin name for response body rewriting (e.g., "plugin-rewritebody" or "rewritebody").
        /// Default: "plugin-rewritebody"
        /// </summary>
        public string ResponseBodyRewritePluginName { get; set; } = "plugin-rewritebody";

        /// <summary>
        /// Whether to enable Docker Swarm NLB TCP/UDP port forwarding for game servers hosted on Windows Agents.
        /// Default: true
        /// </summary>
        public bool EnableWindowsNlbForwarding { get; set; } = true;

        /// <summary>
        /// Strategy used to forward Docker Swarm ingress TCP/UDP ports to Windows Agents:
        /// <list type="bullet">
        ///   <item><description><c>"swarm-proxy"</c> (default): deploys a lightweight per-server <c>nginx:alpine</c> TCP/UDP stream proxy Swarm service (<c>winproxy-{serverId}</c>) so Traefik and other servers are never touched or restarted.</description></item>
        ///   <item><description><c>"traefik"</c>: legacy mode that writes Traefik dynamic YAML files and reconciles entrypoints on the shared Traefik Swarm service.</description></item>
        /// </list>
        /// </summary>
        public string WindowsNlbMode { get; set; } = "swarm-proxy";

        /// <summary>
        /// Container image used for per-server Windows Agent TCP/UDP proxy services when <see cref="WindowsNlbMode"/> is <c>"swarm-proxy"</c>.
        /// Must include nginx with the stream module (default: <c>"nginx:alpine"</c>).
        /// </summary>
        public string WindowsProxyImage { get; set; } = "nginx:alpine";

        /// <summary>
        /// Service name prefix for per-server Windows Agent proxy Swarm services. Default: <c>"winproxy-"</c>.
        /// </summary>
        public string WindowsProxyServicePrefix { get; set; } = "winproxy-";

        /// <summary>
        /// Directory watched by Traefik's file provider where per-server dynamic YAML files
        /// (e.g. <c>windows-server-{serverId}.yml</c>) are written for Windows Agent TCP/UDP forwarding.
        /// Leave empty to disable writing dynamic files.
        /// </summary>
        public string? TraefikDynamicConfigDirectory { get; set; }

        /// <summary>
        /// Format string for Traefik TCP entrypoint names used by Windows Agent forwarding routers.
        /// Supports the <c>{port}</c> placeholder. Default: <c>"tcp-{port}"</c>.
        /// </summary>
        public string TraefikTcpEntryPointFormat { get; set; } = "tcp-{port}";

        /// <summary>
        /// Format string for Traefik UDP entrypoint names used by Windows Agent forwarding routers.
        /// Supports the <c>{port}</c> placeholder. Default: <c>"udp-{port}"</c>.
        /// </summary>
        public string TraefikUdpEntryPointFormat { get; set; } = "udp-{port}";

        /// <summary>
        /// The Docker Swarm service name of the Traefik instance (e.g. <c>"traefik"</c> or <c>"traefik_traefik"</c>).
        /// When set, adding or removing Windows NLB entrypoints updates the Traefik Swarm service's
        /// CLI <c>--entrypoints.*</c> arguments and published ports and triggers a rolling restart.
        /// </summary>
        public string? TraefikServiceName { get; set; }

        /// <summary>
        /// Whether to automatically manage Traefik Swarm service CLI <c>--entrypoints.*</c> args,
        /// published ingress ports, and rolling restarts when Windows NLB routes change.
        /// Default: true
        /// </summary>
        public bool AutoManageTraefikEntryPoints { get; set; } = true;
    }
}
