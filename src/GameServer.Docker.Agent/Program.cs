using Docker.DotNet;
using GameServer.API.Client.Extensions;
using GameServer.Docker.Agent.Interfaces;
using GameServer.Docker.Agent.Services;
using GameServer.Docker.Agent.Configurations;
using Serilog;
using System.Reflection;

var assembly = Assembly.GetExecutingAssembly();
var assemblyVersion = assembly.GetName().Version?.ToString() ?? "unknown";
var informationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? assemblyVersion;

var builder = WebApplication.CreateBuilder(args);

var runtimeConfigurationSource = new AgentRuntimeConfigurationSource();
((IConfigurationBuilder)builder.Configuration).Add(runtimeConfigurationSource);

// Configure Serilog with environment-based log level
var logLevelEnv = Environment.GetEnvironmentVariable("LOG_LEVEL") ?? "Information";
var logLevel = Enum.TryParse<Serilog.Events.LogEventLevel>(logLevelEnv, true, out var parsedLevel) 
    ? parsedLevel 
    : Serilog.Events.LogEventLevel.Information;

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Is(logLevel)  // Configurable via LOG_LEVEL env var (default: Information)
    .MinimumLevel.Override("Microsoft.AspNetCore", Serilog.Events.LogEventLevel.Warning) // Suppress ASP.NET Core Info logs
    .MinimumLevel.Override("Microsoft.AspNetCore.SignalR", Serilog.Events.LogEventLevel.Error) // Suppress SignalR connection logs
    .MinimumLevel.Override("Microsoft.AspNetCore.Http.Connections", Serilog.Events.LogEventLevel.Error) // Suppress WebSocket logs
    .Enrich.FromLogContext()
    .Enrich.WithProperty("ApplicationName", "GameServer.Docker.Agent")
    .Enrich.WithProperty("ApplicationVersion", assemblyVersion)
    .Enrich.WithProperty("ApplicationInformationalVersion", informationalVersion)
    .Enrich.WithProperty("NodeName", Environment.GetEnvironmentVariable("NODE_NAME") ?? "unknown")
    .WriteTo.Console()
    .CreateLogger();

Log.Information("Starting GameServer.Docker.Agent Version {AssemblyVersion} (Informational: {InformationalVersion})", assemblyVersion, informationalVersion);

builder.Host.UseSerilog();

// Docker client with read-only access to local socket
builder.Services.AddSingleton<IDockerClient>(sp =>
{
    var dockerUri = Environment.GetEnvironmentVariable("DOCKER_HOST") ?? "unix:///var/run/docker.sock";
    var logger = sp.GetRequiredService<ILogger<Program>>();
    
    logger.LogInformation("Connecting to Docker daemon at {DockerUri}", dockerUri);
    
    try
    {
        var client = new DockerClientBuilder()
            .WithEndpoint(new Uri(dockerUri))
            .Build();
        
        // Test connection on startup
        try
        {
            var version = client.System.GetVersionAsync().GetAwaiter().GetResult();
            logger.LogInformation("Successfully connected to Docker daemon. Version: {Version}, API Version: {ApiVersion}", 
                version.Version, version.APIVersion);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to connect to Docker daemon at {DockerUri}. " +
                "Ensure the Docker socket is mounted and accessible. " +
                "The container may need to run as root or have docker group permissions.", dockerUri);
            throw;
        }
        
        return client;
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to create Docker client for {DockerUri}", dockerUri);
        throw;
    }
});

// Configure Agent Registration options
IConfigurationSection agentRegistrationSection = builder.Configuration.GetSection("AgentRegistration");
builder.Services.Configure<AgentRegistrationOptions>(agentRegistrationSection);
builder.Services.AddSingleton(runtimeConfigurationSource.Provider);

AgentRegistrationOptions startupRegOptions = agentRegistrationSection.Get<AgentRegistrationOptions>() ?? new AgentRegistrationOptions();
if (!string.IsNullOrWhiteSpace(startupRegOptions.PrimaryServiceUrl))
{
    string primaryUrl = startupRegOptions.PrimaryServiceUrl.TrimEnd('/');
    builder.Services.AddGameServerApiClients(primaryUrl);
    builder.Services.AddAgentRegistrationClient(
        $"{primaryUrl}/hubs/agentregistration",
        startupRegOptions.ReconnectDelaySeconds?.ToArray());
}

// Register services
builder.Services.AddSingleton<IContainerService, ContainerService>();
builder.Services.AddSingleton<IHostSystemMetricsService, HostSystemMetricsService>();
builder.Services.AddSingleton<AgentDistributedConfigurationApplier>();

// Register Agent Registration background service (new architecture)
// This service connects to the Primary Service and pushes agent state
builder.Services.AddHostedService<AgentRegistrationService>();

// Add SignalR for real-time communication with Primary Service
builder.Services.AddSignalR();

// Add controllers
builder.Services.AddControllers();

var app = builder.Build();

// Configure middleware
app.UseSerilogRequestLogging(options =>
{
    options.GetLevel = (httpContext, _, ex) =>
    {
        if (ex != null || httpContext.Response.StatusCode >= 500)
        {
            return Serilog.Events.LogEventLevel.Error;
        }

        if (httpContext.Response.StatusCode >= 400)
        {
            return Serilog.Events.LogEventLevel.Warning;
        }

        // Suppress 200 responses on /health and /system/metrics endpoints to reduce log noise
        if (httpContext.Request.Path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase) ||
            httpContext.Request.Path.StartsWithSegments("/system/metrics", StringComparison.OrdinalIgnoreCase))
        {
            return Serilog.Events.LogEventLevel.Verbose;
        }

        return Serilog.Events.LogEventLevel.Information;
    };
});

// Enable WebSockets for container console attach
app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(30)
});

// Map SignalR hub for Primary Service to connect to
app.MapHub<GameServer.Docker.Agent.Hubs.NodeAgentHub>("/hubs/nodeagent");

app.MapControllers();

Log.Information("Node Agent starting on {NodeName}...", Environment.GetEnvironmentVariable("NODE_NAME") ?? "unknown");
app.Logger.LogInformation("GameServer.Docker.Agent runtime version {AssemblyVersion} (Informational: {InformationalVersion})", assemblyVersion, informationalVersion);

app.Run();
