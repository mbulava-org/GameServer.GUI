using System.Reflection;
using GameServer.API.Client.Extensions;
using GameServer.Windows.Agent.Configurations;
using GameServer.Windows.Agent.Hubs;
using GameServer.Windows.Agent.Interfaces;
using GameServer.Windows.Agent.Services;
using Scalar.AspNetCore;
using Serilog;

var assembly = Assembly.GetExecutingAssembly();
var assemblyVersion = assembly.GetName().Version?.ToString() ?? "unknown";
var informationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? assemblyVersion;

var builder = WebApplication.CreateBuilder(args);

// Support running as a Windows Service when installed
builder.Host.UseWindowsService();

// Configure Serilog (Console + rolling size/age-limited file in ProgramData\GameServer.Windows.Agent\logs)
FileLoggingOptions fileLoggingOptions = builder.Configuration
    .GetSection($"{WindowsAgentOptions.SectionName}:FileLogging")
    .Get<FileLoggingOptions>() ?? new FileLoggingOptions();

Log.Logger = AgentLoggingConfigurator
    .BuildLoggerConfiguration(fileLoggingOptions, assemblyVersion, out string? resolvedLogFilePath, builder.Configuration)
    .CreateLogger();

builder.Host.UseSerilog();

Log.Information("Starting GameServer.Windows.Agent Version {AssemblyVersion} on {MachineName}",
    assemblyVersion, Environment.MachineName);
if (!string.IsNullOrWhiteSpace(resolvedLogFilePath))
{
    Log.Information("File logging enabled at {LogFilePath} (MaxSize={MaxSizeBytes} bytes, MaxAge={MaxAgeDays} days, MaxFiles={MaxFiles})",
        resolvedLogFilePath,
        fileLoggingOptions.FileSizeLimitBytes,
        fileLoggingOptions.RetainedFileTimeLimitDays,
        fileLoggingOptions.RetainedFileCountLimit);
}

// Configuration options
IConfigurationSection windowsAgentSection = builder.Configuration.GetSection(WindowsAgentOptions.SectionName);
builder.Services.Configure<WindowsAgentOptions>(windowsAgentSection);
WindowsAgentOptions startupAgentOptions = windowsAgentSection.Get<WindowsAgentOptions>() ?? new WindowsAgentOptions();

if (!string.IsNullOrWhiteSpace(startupAgentOptions.AgentRegistration.PrimaryServiceUrl))
{
    string primaryUrl = startupAgentOptions.AgentRegistration.PrimaryServiceUrl.TrimEnd('/');
    builder.Services.AddGameServerApiClients(primaryUrl);
    builder.Services.AddAgentRegistrationClient(
        $"{primaryUrl}/hubs/agentregistration",
        startupAgentOptions.AgentRegistration.ReconnectDelaySeconds);
}

// Core services
builder.Services.AddHttpClient();
builder.Services.AddSingleton<ISteamCmdService, SteamCmdService>();
builder.Services.AddSingleton<IBepInExInstallerService, BepInExInstallerService>();
builder.Services.AddSingleton<IGameProcessManager, GameProcessManager>();
builder.Services.AddSingleton<IWindowsPortService, WindowsPortService>();
builder.Services.AddSingleton<IWindowsResourceMonitor, WindowsResourceMonitor>();
builder.Services.AddSingleton<IFileManagerService, FileManagerService>();

// Agent registration client (also exposes ISwarmPortChecker over the SignalR hub)
builder.Services.AddSingleton<AgentRegistrationService>();
builder.Services.AddSingleton<ISwarmPortChecker>(sp => sp.GetRequiredService<AgentRegistrationService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentRegistrationService>());

// SignalR for real-time streaming
builder.Services.AddSignalR();

// Controllers
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
    });

// OpenAPI & Scalar
builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer((document, context, cancellationToken) =>
    {
        document.Info.Title = "GameServer.Windows.Agent API";
        document.Info.Version = "v1";
        document.Info.Description = "Windows Host Agent API for SteamCMD and Game Process Management";
        return Task.CompletedTask;
    });
});

var app = builder.Build();

app.UseSerilogRequestLogging();

app.MapOpenApi();
app.MapScalarApiReference(options =>
{
    options.WithTitle("GameServer.Windows.Agent API");
    options.WithTheme(ScalarTheme.BluePlanet);
});

// Map SignalR Hub
app.MapHub<WindowsAgentHub>("/hubs/windowsagent");
// Alias to /hubs/nodeagent for compatibility with common node agent client
app.MapHub<WindowsAgentHub>("/hubs/nodeagent");

app.MapControllers();

Log.Information("GameServer.Windows.Agent initialized and ready.");

try
{
    app.Run();
}
finally
{
    Log.CloseAndFlush();
}
