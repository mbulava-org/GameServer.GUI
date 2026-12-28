using GameServer.API.Interfaces;
using GameServer.API.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Events;
using System.Reflection;
using Scalar.AspNetCore;
using RepositoriesV2 = GameServer.API.Repositories.V2;
using DataV2 = GameServer.API.Data.V2;
using ServicesV2 = GameServer.API.Services.V2;
using ServicesV2Detection = GameServer.API.Services.V2.Detection;

namespace GameServer.API
{
    public class Program
    {
        public static async Task Main(string[] args)
        {
            // Bootstrap logger - minimal configuration for startup only
            // Don't write to console here to avoid duplicates
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .Enrich.FromLogContext()
                .CreateBootstrapLogger();

            try
            {
                var assembly = Assembly.GetExecutingAssembly();
                var assemblyVersion = assembly.GetName().Version?.ToString() ?? "unknown";
                var informationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? assemblyVersion;
                Log.Information("Starting GameServer.API Version {AssemblyVersion} (Informational: {InformationalVersion})", assemblyVersion, informationalVersion);

                var builder = WebApplication.CreateBuilder(args);

                // Clear default logging providers to prevent duplicates
                builder.Logging.ClearProviders();

                //Serilog configuration - Reads from appsettings.json
                builder.Services.AddSerilog((services, loggerConfig) =>
                    loggerConfig
                        .ReadFrom.Configuration(builder.Configuration)
                        .ReadFrom.Services(services)
                        .Enrich.FromLogContext()
                        .Enrich.WithProperty("ApplicationName", "GameServer.API")
                        .Enrich.WithProperty("ApplicationVersion", assemblyVersion)
                        .Enrich.WithProperty("ApplicationInformationalVersion", informationalVersion));
                        // Console sink is configured in appsettings.json - don't add it here!

                // Bind configuration classes directly from appsettings.json or environment variables.
                var portAllocationConfig = builder.Configuration.GetSection("PortAllocation").Get<Configurations.PortAllocation>() ?? new Configurations.PortAllocation();
                var rawReservedPorts = builder.Configuration["PortAllocation:ReservedPortRanges"] ?? builder.Configuration["PortAllocation__ReservedPortRanges"];
                if (!string.IsNullOrWhiteSpace(rawReservedPorts))
                {
                    var rawTokens = rawReservedPorts.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    portAllocationConfig.ReservedPortRanges = (portAllocationConfig.ReservedPortRanges ?? Array.Empty<string>())
                        .Concat(rawTokens)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                }
                builder.Services.AddSingleton(portAllocationConfig);
                builder.Services.AddSingleton(builder.Configuration.GetSection("NetworkOptions").Get<Configurations.NetworkOptions>() ?? new Configurations.NetworkOptions());
                builder.Services.AddSingleton(builder.Configuration.GetSection("NodeAgentOptions").Get<Configurations.NodeAgentOptions>() ?? new Configurations.NodeAgentOptions());
                builder.Services.AddSingleton(builder.Configuration.GetSection(Configurations.UdpAgentDiscoveryOptions.SectionName).Get<Configurations.UdpAgentDiscoveryOptions>() ?? new Configurations.UdpAgentDiscoveryOptions());
                builder.Services.Configure<Configurations.V2DatabaseOptions>(builder.Configuration.GetSection(Configurations.V2DatabaseOptions.SectionName));

                // Gate that flips to "ready" once background database initialization (migrations + seeding)
                // has completed. Requests made while a migration is mid-flight (e.g. a column rename) can
                // otherwise fail with transient "Unknown column" errors, so API requests are held back with
                // a 503 until this is signaled.
                builder.Services.AddSingleton<Services.IDatabaseReadinessGate, Services.DatabaseReadinessGate>();

                // Agent Registry (new registration-based system) - MUST BE BEFORE ServiceOperations and NodeAgentDiscovery
                // Agents connect to the Primary Service and push their state
                // This will eventually replace NodeAgentDiscoveryService
                builder.Services.AddSingleton<IAgentRegistry, AgentRegistryService>();
                builder.Services.AddSingleton<IAgentDistributedConfigurationService, AgentDistributedConfigurationService>();
                builder.Services.AddSingleton<IUdpAgentRegistry, UdpAgentRegistryService>();
                builder.Services.AddHostedService<UdpAgentAnnouncementListenerService>();

                // Service Operations - Always use agent-based implementation
                builder.Services.AddSingleton<IServiceOperations, ServiceOperationsViaAgent>();

                // Node Agent Discovery (for real-time container stats)
                // Registered as both singleton and hosted service for background discovery
                // HttpClient instances are created per node agent for optimal connection pooling
                // Timeout is configured per-client via NodeAgentOptions in the service
                builder.Services.AddHttpClient(); // Default factory for creating per-node clients
                builder.Services.AddSingleton<NodeAgentDiscoveryService>(sp =>
                {
                    var logger = sp.GetRequiredService<ILogger<NodeAgentDiscoveryService>>();
                    var httpClientFactory = sp.GetRequiredService<IHttpClientFactory>();
                    var agentOptions = sp.GetRequiredService<Configurations.NodeAgentOptions>();
                    var agentRegistry = sp.GetRequiredService<IAgentRegistry>();
                    var udpAgentRegistry = sp.GetRequiredService<IUdpAgentRegistry>();

                    return new NodeAgentDiscoveryService(
                        logger,
                        httpClientFactory,
                        sp, // Pass IServiceProvider to avoid circular dependency
                        agentOptions,
                        agentRegistry,
                        udpAgentRegistry);
                });
                builder.Services.AddSingleton<INodeAgentDiscovery>(sp => sp.GetRequiredService<NodeAgentDiscoveryService>());
                builder.Services.AddHostedService(sp => sp.GetRequiredService<NodeAgentDiscoveryService>());

                // Add SignalR Client for Node Agent connections (log streaming, stats streaming)
                builder.Services.AddSingleton<NodeAgentClient>();
                builder.Services.AddHostedService<Services.AgentShutdownNotificationService>();

                // PortAllocator
                builder.Services.AddSingleton<PortAllocator>();

                // Add V2 database context for the persistence implementation.
                // Provider selection is isolated from the legacy DbContext so both paths can coexist.
                // The provider-specific subclasses (Sqlite/MySql) own their EF Core migration sets, so the
                // matching concrete context must be registered for MigrateAsync() to discover its migrations.
                // GameServerV2DbContext is aliased to whichever concrete context is active so repositories
                // (which depend on the base type) resolve the correct instance.
                {
                    var v2Options = builder.Configuration
                        .GetSection(Configurations.V2DatabaseOptions.SectionName)
                        .Get<Configurations.V2DatabaseOptions>() ?? new Configurations.V2DatabaseOptions();
                    var provider = (v2Options.Provider ?? "sqlite").Trim().ToLowerInvariant();
                    var defaultConnectionName = provider switch
                    {
                        "postgres" or "postgresql" => "GameServerV2PostgresDb",
                        "mysql" => "GameServerV2MySqlDb",
                        _ => "GameServerV2Db"
                    };
                    var connectionName = string.IsNullOrWhiteSpace(v2Options.ConnectionStringName)
                        ? defaultConnectionName
                        : v2Options.ConnectionStringName;

                    var v2ConnectionString = builder.Configuration.GetConnectionString(connectionName)
                        ?? builder.Configuration.GetConnectionString(defaultConnectionName)
                        ?? builder.Configuration.GetConnectionString("GameServerV2Db")
                        ?? "Data Source=./data/gameserver-v2.db";

                    void ConfigureV2Options(DbContextOptionsBuilder options)
                    {
                        DataV2.GameServerV2DbContextFactory.ConfigureProvider(
                            options,
                            provider,
                            v2ConnectionString);

                        if (builder.Environment.IsDevelopment())
                        {
                            options.EnableSensitiveDataLogging();
                        }

                        options.EnableServiceProviderCaching(false);
                    }

                    switch (provider)
                    {
                        case "mysql":
                            builder.Services.AddDbContext<DataV2.MySqlGameServerV2DbContext>((_, options) => ConfigureV2Options(options));
                            builder.Services.AddScoped<DataV2.GameServerV2DbContext>(sp => sp.GetRequiredService<DataV2.MySqlGameServerV2DbContext>());
                            break;

                        case "postgres":
                        case "postgresql":
                            // PostgreSQL schema is deployed via the dedicated pgPac database project, so the
                            // base context (without an EF migration set) is used directly.
                            builder.Services.AddDbContext<DataV2.GameServerV2DbContext>((_, options) => ConfigureV2Options(options));
                            break;

                        default:
                            builder.Services.AddDbContext<DataV2.SqliteGameServerV2DbContext>((_, options) => ConfigureV2Options(options));
                            builder.Services.AddScoped<DataV2.GameServerV2DbContext>(sp => sp.GetRequiredService<DataV2.SqliteGameServerV2DbContext>());
                            break;
                    }
                }

                // Add V2 repositories
                // Register IMemoryCache for GameType caching
                builder.Services.AddMemoryCache();

                builder.Services.Configure<Configurations.JwtOptions>(builder.Configuration.GetSection(Configurations.JwtOptions.SectionName));
                var jwtOptions = builder.Configuration.GetSection(Configurations.JwtOptions.SectionName).Get<Configurations.JwtOptions>() ?? new Configurations.JwtOptions();

                if (string.IsNullOrWhiteSpace(jwtOptions.SecretKey) || System.Text.Encoding.UTF8.GetByteCount(jwtOptions.SecretKey) < 32)
                {
                    throw new InvalidOperationException("Jwt:SecretKey must be configured and be at least 256 bits (32 bytes) long.");
                }

                builder.Services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme;
                    options.DefaultChallengeScheme = Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme;
                })
                .AddJwtBearer(options =>
                {
                    options.TokenValidationParameters = new Microsoft.IdentityModel.Tokens.TokenValidationParameters
                    {
                        ValidateIssuerSigningKey = true,
                        IssuerSigningKey = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(jwtOptions.SecretKey)),
                        ValidateIssuer = true,
                        ValidIssuer = jwtOptions.Issuer,
                        ValidateAudience = true,
                        ValidAudience = jwtOptions.Audience,
                        ValidateLifetime = true,
                        ClockSkew = TimeSpan.FromMinutes(1)
                    };

                    // Support token in query string for SignalR hub connections
                    options.Events = new Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerEvents
                    {
                        OnMessageReceived = context =>
                        {
                            var accessToken = context.Request.Query["access_token"];
                            var path = context.HttpContext.Request.Path;
                            if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs"))
                            {
                                context.Token = accessToken;
                            }
                            return Task.CompletedTask;
                        }
                    };
                });

                builder.Services.AddScoped<RepositoriesV2.IUserRepository, RepositoriesV2.UserRepository>();
                builder.Services.AddScoped<RepositoriesV2.IGroupRepository, RepositoriesV2.GroupRepository>();
                builder.Services.AddSingleton<ServicesV2.IPasswordHasher, ServicesV2.PasswordHasher>();
                builder.Services.AddSingleton<ServicesV2.ITokenService, ServicesV2.TokenService>();
                builder.Services.AddScoped<ServicesV2.IServerAuthorizationService, ServicesV2.ServerAuthorizationService>();

                builder.Services.AddScoped<RepositoriesV2.IGameTypeRepository, RepositoriesV2.GameTypeRepository>();
                builder.Services.AddScoped<RepositoriesV2.IGameServerRepository, RepositoriesV2.GameServerRepository>();
                builder.Services.AddScoped<RepositoriesV2.IGameServerResourceUtilizationRepository, RepositoriesV2.GameServerResourceUtilizationRepository>();
                builder.Services.AddScoped<RepositoriesV2.IMountTypeConfigRepository, RepositoriesV2.MountTypeConfigRepository>();
                builder.Services.AddScoped<ServicesV2.GameServerQueryService>();
                builder.Services.AddScoped<ServicesV2.GameServerValidationService>();
                builder.Services.AddScoped<ServicesV2.GameServerSpecBuilder>();
                builder.Services.AddScoped<ServicesV2.GameServerDeploymentService>();
                builder.Services.AddScoped<ServicesV2.IGameServerDeploymentService>(sp => sp.GetRequiredService<ServicesV2.GameServerDeploymentService>());
                builder.Services.AddScoped<ServicesV2.GameServerCommandService>();
                builder.Services.AddScoped<ServicesV2.GameTypeQueryService>();
                builder.Services.AddScoped<ServicesV2.GameTypeCommandService>();
                builder.Services.AddScoped<ServicesV2.IVolumeSetupResolver, ServicesV2.VolumeSetupResolver>();
                builder.Services.AddScoped<ServicesV2.MountTypeHandlers.IMountTypeHandler, ServicesV2.MountTypeHandlers.VolumeMountTypeHandler>();
                builder.Services.AddScoped<ServicesV2.MountTypeHandlers.IMountTypeHandler, ServicesV2.MountTypeHandlers.NfsMountTypeHandler>();
                builder.Services.AddScoped<ServicesV2.MountTypeHandlers.IMountTypeHandler, ServicesV2.MountTypeHandlers.GlusterFsMountTypeHandler>();
                builder.Services.AddScoped<ServicesV2.MountTypeHandlers.IMountTypeHandlerFactory, ServicesV2.MountTypeHandlers.MountTypeHandlerFactory>();
                builder.Services.AddScoped<ServicesV2.IGameServerFilesService, ServicesV2.GameServerFilesService>();
                builder.Services.AddScoped<Interfaces.IWindowsAgentOperations, ServicesV2.WindowsAgentOperations>();
                builder.Services.AddSingleton<Interfaces.ITraefikWindowsNlbService>(sp =>
                {
                    var netOpts = sp.GetRequiredService<Configurations.NetworkOptions>();
                    if (string.Equals(netOpts.WindowsNlbMode, "traefik", StringComparison.OrdinalIgnoreCase))
                    {
                        return new ServicesV2.TraefikWindowsNlbService(
                            netOpts,
                            sp.GetRequiredService<ILogger<ServicesV2.TraefikWindowsNlbService>>(),
                            sp.GetService<Interfaces.IServiceOperations>());
                    }

                    return new ServicesV2.SwarmWindowsProxyNlbService(
                        netOpts,
                        sp.GetRequiredService<ILogger<ServicesV2.SwarmWindowsProxyNlbService>>(),
                        sp.GetService<Interfaces.IServiceOperations>());
                });
                builder.Services.AddSingleton<Interfaces.ISwarmPortAvailabilityService, ServicesV2.SwarmPortAvailabilityService>();
                builder.Services.AddScoped<Interfaces.IAgentMonitoringService, ServicesV2.AgentMonitoringService>();
                builder.Services.AddScoped<ServicesV2.IGameServerBackupService, ServicesV2.GameServerBackupService>();
                builder.Services.AddHostedService<ServicesV2.BackupCleanupBackgroundService>();
                builder.Services.AddSingleton<ServicesV2.IDockerRegistryService, ServicesV2.DockerRegistryService>();
                builder.Services.AddScoped<ServicesV2.IContainerImageUpdateService, ServicesV2.ContainerImageUpdateService>();
                builder.Services.AddScoped<ServicesV2Detection.GameTypeSetupDetectionService>(sp =>
                    new ServicesV2Detection.GameTypeSetupDetectionService(
                        sp.GetRequiredService<RepositoriesV2.IGameTypeRepository>(),
                        sp.GetRequiredService<IAgentRegistry>(),
                        sp.GetRequiredService<IHttpClientFactory>(),
                        sp.GetRequiredService<ILogger<ServicesV2Detection.GameTypeSetupDetectionService>>()));

                // V2-compatible resource monitor/aggregator for SignalR streaming hubs
                builder.Services.AddScoped<Interfaces.IServerResourceMonitor, ServicesV2.ServerResourceMonitor>();
                builder.Services.AddSingleton<Interfaces.IServerResourceAggregator, ServicesV2.ServerResourceAggregator>();
                var enableResourceCollector = builder.Configuration.GetValue("BackgroundProcessing:EnableResourceCollector", true);
                if (enableResourceCollector)
                {
                    builder.Services.AddSingleton<ServicesV2.IGameServerResourceCollector, ServicesV2.GameServerResourceCollectorService>();
                    builder.Services.AddHostedService(sp => (ServicesV2.GameServerResourceCollectorService)sp.GetRequiredService<ServicesV2.IGameServerResourceCollector>());
                }

                builder.Services.AddSingleton<Interfaces.IServerLogAggregator, ServicesV2.ServerLogAggregator>();
                builder.Services.AddSingleton<Interfaces.IContainerAttachAggregator, ServicesV2.ContainerAttachAggregator>();
                builder.Services.AddSingleton<Interfaces.IGameServerReadinessWatcherService, ServicesV2.GameServerReadinessWatcherService>();

                // Database Initialization - Runs in background after webhost starts
                // This allows the webhost and SignalR hubs to be available immediately
                // Skip if running under NSwag or if --no-db-init flag is present
                var entryAssembly = System.Reflection.Assembly.GetEntryAssembly()?.Location ?? "";
                var commandLine = Environment.CommandLine;
                var isNSwagExecution = entryAssembly.Contains("NSwag", StringComparison.OrdinalIgnoreCase) ||
                                       commandLine.Contains("NSwag", StringComparison.OrdinalIgnoreCase);
                var skipDbInit = args.Contains("--no-db-init") || 
                                 Environment.GetEnvironmentVariable("SKIP_DB_INIT") == "true" ||
                                 isNSwagExecution;

                if (!skipDbInit)
                {
                    builder.Services.AddHostedService<Services.DatabaseInitializationService>();
                }
                else
                {
                    Log.Debug("Database initialization will be skipped (NSwag={NSwag}, Entry={Entry})", isNSwagExecution, entryAssembly);
                }

                builder.Services.AddControllers();
                
                // Add SignalR for real-time features (console, logs, monitoring)
                builder.Services.AddSignalR();
                
                // Add CORS for Blazor frontend (required for SignalR WebSockets)
                builder.Services.AddCors(options =>
                {
                    options.AddDefaultPolicy(policy =>
                    {
                        policy.SetIsOriginAllowed(origin => true) // Allow any origin in development
                              .AllowAnyHeader()
                              .AllowAnyMethod()
                              .AllowCredentials(); // Required for SignalR!
                    });
                });
                
                // Use built-in OpenAPI for .NET 10 (required for NSwag client generation)
                builder.Services.AddOpenApi(options =>
                {
                    options.AddDocumentTransformer((document, context, cancellationToken) =>
                    {
                        document.Info.Title = "GameServer.API";
                        document.Info.Version = "v1";
                        document.Info.Description = "GameServer.API ASP.NET Core Web API";
                        return Task.CompletedTask;
                    });
                });

                // Add NSwag document generator services (required for client code generation)
                // Note: We only add the generator services, not the middleware
                builder.Services.AddOpenApiDocument(opts =>
                {
                    opts.Title = "GameServer.API";
                    opts.Version = "v1";
                    opts.Description = "GameServer.API ASP.NET Core Web API";
                });

                // Terminal Session Manager (singleton for long-lived terminal sessions)
                builder.Services.AddSingleton<Services.TerminalSessionManager>();

                WebApplication app;
                try
                {
                    app = builder.Build();
                }
                catch (Exception ex)
                {
                    Log.Fatal(ex, "Failed to build WebApplication. Dependency Injection error:");

                    // Log all inner exceptions for AggregateException
                    if (ex is AggregateException aggEx)
                    {
                        Log.Fatal("AggregateException with {Count} inner exceptions:", aggEx.InnerExceptions.Count);
                        foreach (var innerEx in aggEx.InnerExceptions)
                        {
                            Log.Fatal(innerEx, "  → Inner Exception: {Message}", innerEx.Message);
                        }
                    }

                    Log.CloseAndFlush();
                    Environment.ExitCode = 1;
                    throw;
                }

                var mainLogger = app.Services.GetRequiredService<ILogger<Program>>();
                mainLogger.LogInformation("GameServer.API runtime version {AssemblyVersion} (Informational: {InformationalVersion})", assemblyVersion, informationalVersion);
                mainLogger.LogInformation("Background resource collector enabled: {Enabled}", enableResourceCollector);
                mainLogger.LogInformation($"🚀 WebHost built successfully. Configuring middleware...");

                // Add global exception handler returning standard RFC 7807 ProblemDetails with root-cause detail
                app.UseExceptionHandler(errorApp =>
                {
                    errorApp.Run(async context =>
                    {
                        var exceptionFeature = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerPathFeature>();
                        var ex = exceptionFeature?.Error;
                        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                        context.Response.ContentType = "application/problem+json";

                        var detail = ex switch
                        {
                            Microsoft.EntityFrameworkCore.DbUpdateException dbEx => dbEx.InnerException?.Message ?? dbEx.Message,
                            _ => ex?.Message ?? "An unexpected error occurred."
                        };

                        var problem = new Microsoft.AspNetCore.Mvc.ProblemDetails
                        {
                            Status = StatusCodes.Status500InternalServerError,
                            Title = "An error occurred while processing your request.",
                            Detail = detail
                        };

                        await context.Response.WriteAsJsonAsync(problem);
                    });
                });

                // Add Serilog request logging with clean handling for client-aborted requests
                app.UseSerilogRequestLogging(options =>
                {
                    options.GetLevel = (httpContext, elapsed, ex) =>
                    {
                        if (ex is OperationCanceledException || httpContext.Response.StatusCode == 499)
                        {
                            return LogEventLevel.Debug;
                        }

                        if (ex != null || httpContext.Response.StatusCode >= 500)
                        {
                            return LogEventLevel.Error;
                        }

                        return LogEventLevel.Information;
                    };
                });

                // Handle client-aborted requests cleanly without unhandled 500 errors
                app.Use(async (context, next) =>
                {
                    try
                    {
                        await next();
                    }
                    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
                    {
                        context.Response.StatusCode = 499; // Client Closed Request
                    }
                });

                // Map OpenAPI endpoint and Scalar UI
                app.MapOpenApi();
                app.MapScalarApiReference(options =>
                {
                    options.WithTitle("GameServer.API");
                    options.WithTheme(ScalarTheme.BluePlanet);
                    options.WithDefaultHttpClient(ScalarTarget.CSharp, ScalarClient.HttpClient);
                });

                // Only use HTTPS redirection in development with proper HTTPS setup
                // In Docker/Production, this is typically handled by a reverse proxy
                if (app.Environment.IsDevelopment() && app.Configuration.GetValue<bool>("UseHttpsRedirection", false))
                {
                    app.UseHttpsRedirection();
                }

                // Enable CORS (must be before routing)
                app.UseCors();

                app.UseAuthentication();
                app.UseAuthorization();

                // Reject API requests with 503 while database initialization is still running in the
                // background, so clients don't get transient "Unknown column" errors mid-migration.
                app.Use(async (context, next) =>
                {
                    var readinessGate = context.RequestServices.GetRequiredService<Services.IDatabaseReadinessGate>();
                    if (!readinessGate.IsReady && context.Request.Path.StartsWithSegments("/api"))
                    {
                        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                        context.Response.Headers.RetryAfter = "2";
                        await context.Response.WriteAsJsonAsync(new
                        {
                            error = "Database initialization is still in progress. Please retry shortly."
                        });
                        return;
                    }

                    await next();
                });

                // Map SignalR hubs
                app.MapHub<Hubs.ContainerAttachHub>("/hubs/attach");      // Shared multi-subscriber container attach
                app.MapHub<Hubs.ContainerConsoleHub>("/hubs/terminal");  // Interactive exec shell (per-user)
                app.MapHub<Hubs.ServerLogsHub>("/hubs/serverlogs");
                app.MapHub<Hubs.ResourceMonitoringHub>("/hubs/resources");
                app.MapHub<Hubs.AgentRegistrationHub>("/hubs/agentregistration"); // Agent registration

                app.MapControllers();

                mainLogger.LogInformation("🎯 WebHost has started listening. Database initialization is still running in the background; the application will shut down if initialization fails.");

                app.Run();
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "Application terminated unexpectedly");

                // Log all inner exceptions for AggregateException
                if (ex is AggregateException aggEx)
                {
                    foreach (var innerEx in aggEx.InnerExceptions)
                    {
                        Log.Fatal(innerEx, "  Inner Exception: {Message}", innerEx.Message);
                    }
                }

                // Ensure we exit with error code
                Environment.ExitCode = 1;
                throw;
            }
            finally
            {
                Log.CloseAndFlush();
            }
        }
    }
}
