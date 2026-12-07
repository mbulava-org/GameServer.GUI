using GameServer.API.Client;
using GameServer.API.Client.Extensions;
using GameServer.Web.Components;
using GameServer.Web.Services;
using Microsoft.Extensions.FileProviders;
using Radzen;
using Serilog;
using System.Reflection;

namespace GameServer.Web
{
    public class Program
    {
        public static void Main(string[] args)
        {
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Debug()
                .Enrich.FromLogContext()
                .WriteTo.Console()
                .CreateBootstrapLogger();
            try
            {
                var assembly = Assembly.GetExecutingAssembly();
                var assemblyVersion = assembly.GetName().Version?.ToString() ?? "unknown";
                var informationalVersion = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? assemblyVersion;
                Log.Information("Starting GameServer.Web Version {AssemblyVersion} (Informational: {InformationalVersion})", assemblyVersion, informationalVersion);


                var builder = WebApplication.CreateBuilder(args);

                // Clear default logging providers to prevent duplicates
                builder.Logging.ClearProviders();

                //Serilog configuration - Console sink from code only (no appsettings.json config)
                builder.Services.AddSerilog((services, loggerConfig) =>
                    loggerConfig
                        .ReadFrom.Configuration(builder.Configuration)
                        .ReadFrom.Services(services)
                        .Enrich.FromLogContext()
                        .Enrich.WithProperty("ApplicationName", "GameServer.Web")
                        .Enrich.WithProperty("ApplicationVersion", assemblyVersion)
                        .Enrich.WithProperty("ApplicationInformationalVersion", informationalVersion)
                        .WriteTo.Console(
                            outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] [{SourceContext}] {Message:lj}{NewLine}{Exception}"));


                // Bind API client configuration directly from appsettings.json.
                builder.Services.Configure<Configurations.GameServerDockerApi>(builder.Configuration.GetSection("GameServerDockerApi"));
                builder.Services.AddSingleton(sp => sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<Configurations.GameServerDockerApi>>().Value);

                // Add services to the container.
                builder.Services.AddRazorComponents()
                    .AddInteractiveServerComponents(options =>
                    {
                        // Only surface detailed server-side exception text to the browser in Development.
                        // In production (Docker/reverse proxy) keep this off so internal details aren't leaked.
                        options.DetailedErrors = builder.Environment.IsDevelopment();
                    })
                    .AddHubOptions(options =>
                    {
                        // Raise Blazor Server SignalR receive limit from the 32 KB default to 10 MB so
                        // large folder drag-and-drop metadata payloads and JS stream transfers never crash the circuit.
                        options.MaximumReceiveMessageSize = 10 * 1024 * 1024;
                    });
                builder.Services.AddRadzenComponents();

                // When running behind a published Docker port and/or a reverse proxy, the Blazor Server
                // circuit negotiates the '/_blazor' WebSocket against the scheme/host the browser sees.
                // Honor X-Forwarded-* headers so the circuit connects using the correct external scheme/host.
                builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(options =>
                {
                    options.ForwardedHeaders =
                        Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor |
                        Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto |
                        Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedHost;

                    // The proxies/networks are not known ahead of time in container deployments,
                    // so clear the defaults to accept forwarded headers from the docker/proxy network.
                    options.KnownIPNetworks.Clear();
                    options.KnownProxies.Clear();
                });



                // Register WebSocket service as singleton
                //builder.Services.AddSingleton<GameServerWebSocketService>();
                builder.Services.AddAuthentication(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme)
                    .AddCookie(options =>
                    {
                        options.LoginPath = "/login";
                        options.AccessDeniedPath = "/login";
                    });
                builder.Services.AddAuthorizationCore();
                builder.Services.AddCascadingAuthenticationState();
                builder.Services.AddScoped<Services.Auth.JwtAuthenticationStateProvider>();
                builder.Services.AddScoped<Microsoft.AspNetCore.Components.Authorization.AuthenticationStateProvider>(sp => sp.GetRequiredService<Services.Auth.JwtAuthenticationStateProvider>());
                builder.Services.AddHttpClient();
                builder.Services.AddHttpClient("GameServerApi");

                builder.Services.AddScoped<Services.Auth.IAuthApiService, Services.Auth.AuthApiService>();
                builder.Services.Configure<ThumbnailCacheOptions>(options =>
                {
                    options.CacheDirectory = Path.Combine(Path.GetTempPath(), "GameServer.Web", "thumbnail-cache");
                    options.RequestPath = "/thumbnail-cache";
                    Directory.CreateDirectory(options.CacheDirectory);
                });
                builder.Services.AddHttpClient("PublicIpDiscovery");
                builder.Services.AddSingleton<IPublicIpService, PublicIpService>();
                builder.Services.AddScoped<IThumbnailCacheService, ThumbnailCacheService>();
                builder.Services.AddScoped<IUserTimeZoneService, UserTimeZoneService>();
                builder.Services.AddScoped<Services.V2.IGameServerV2ApiService, Services.V2.GameServerV2ApiService>();
                builder.Services.AddScoped<Services.V2.IGameTypeV2ApiService, Services.V2.GameTypeV2ApiService>();
                builder.Services.AddScoped<Services.V2.IMountTypeConfigApiService, Services.V2.MountTypeConfigApiService>();
                builder.Services.AddScoped<Services.V2.IGameServerFilesApiService, Services.V2.GameServerFilesApiService>();
                builder.Services.AddScoped<Services.V2.IBackupsApiService, Services.V2.BackupsApiService>();
                builder.Services.AddScoped<Services.V2.IAgentsApiService, Services.V2.AgentsApiService>();
                builder.Services.AddScoped<IOperationDialogService, OperationDialogService>();

                // GameType UI extension framework: bind whitelist options and register the resolver.
                builder.Services.Configure<Configurations.GameTypeExtensionsOptions>(
                    builder.Configuration.GetSection(Configurations.GameTypeExtensionsOptions.SectionName));
                builder.Services.AddSingleton<Services.V2.IGameTypeExtensionResolver, Services.V2.GameTypeExtensionResolver>();

                // Palworld REST API extension client (registered typed HTTP client).
                builder.Services.AddHttpClient(Services.Extensions.PalworldApiClient.HttpClientName);
                builder.Services.AddSingleton<Services.Extensions.INodeAgentExtensionProxy, Services.Extensions.NotImplementedNodeAgentExtensionProxy>();
                builder.Services.AddSingleton<Services.Extensions.IPalworldApiClient, Services.Extensions.PalworldApiClient>();
                builder.Services.AddSingleton<Services.Extensions.IRconClient, Services.Extensions.RconClient>();

                var apiBaseUrl = builder.Configuration["GameServerDockerApi:BaseUri"] ?? "http://localhost:5164/";
                if (!apiBaseUrl.EndsWith('/'))
                {
                    apiBaseUrl += "/";
                }
                var consoleUri = new Uri(new Uri(apiBaseUrl), "hubs/attach").ToString();
                var resourcesUri = new Uri(new Uri(apiBaseUrl), "hubs/resources").ToString();
                var terminalUri = new Uri(new Uri(apiBaseUrl), "hubs/terminal").ToString();
                builder.Services.AddContainerConsoleClient(consoleUri);
                builder.Services.AddResourceMonitoringClient(resourcesUri);
                builder.Services.AddContainerTerminalClient(terminalUri);
                //{
                //    builder.Services.AddContainerConsoleClient(consoleUri);
                //}

                //if (!string.IsNullOrWhiteSpace(resourcesUri))
                //{
                //    builder.Services.AddResourceMonitoringClient(resourcesUri);
                //}



                var app = builder.Build();
                app.Logger.LogInformation("GameServer.Web runtime version {AssemblyVersion} (Informational: {InformationalVersion})", assemblyVersion, informationalVersion);

                // Apply forwarded headers first so downstream middleware and the Blazor circuit see the
                // external scheme/host (published Docker port today, reverse proxy later).
                app.UseForwardedHeaders();

                // Configure the HTTP request pipeline.
                if (!app.Environment.IsDevelopment())
                {
                    app.UseExceptionHandler("/Error");
                    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
                    app.UseHsts();
                }

                app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

                // HTTPS redirection is only safe when an HTTPS port is actually configured.
                // In Docker (and behind the reverse proxy) TLS is terminated upstream and no HTTPS port
                // is bound, so redirecting here fails ("Failed to determine the https port for redirect")
                // and can disrupt the Blazor '/_blazor' circuit negotiation. Only enable it when a port exists.
                var httpsPort = builder.Configuration["HTTPS_PORT"]
                    ?? builder.Configuration["ASPNETCORE_HTTPS_PORT"]
                    ?? builder.Configuration["ASPNETCORE_HTTPS_PORTS"];
                if (!string.IsNullOrWhiteSpace(httpsPort))
                {
                    app.UseHttpsRedirection();
                }

                // Critical: Serve static files from wwwroot AND from Razor Class Libraries (_content)
                // In .NET 10, this automatically uses the staticwebassets.runtime.json manifest
                app.UseStaticFiles();

                var thumbnailCacheOptions = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ThumbnailCacheOptions>>().Value;
                app.UseStaticFiles(new StaticFileOptions
                {
                    FileProvider = new PhysicalFileProvider(thumbnailCacheOptions.CacheDirectory),
                    RequestPath = thumbnailCacheOptions.RequestPath
                });

                // Enable WebSockets so the Blazor Server circuit ('/_blazor') can use the WebSocket
                // transport instead of falling back/failing when hosted in Docker or behind a proxy.
                app.UseWebSockets();

                app.UseAntiforgery();

                // Map static assets (for .NET 10+ optimizations)
                app.MapStaticAssets();
                
                app.MapMethods("/", ["HEAD"], () => Results.Ok()).AllowAnonymous();
                app.MapRazorComponents<App>()
                    .AddInteractiveServerRenderMode();

                app.Run();
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "Application terminated unexpectedly");
            }
            finally
            {
                Log.CloseAndFlush();
            }
        }
    }
}
