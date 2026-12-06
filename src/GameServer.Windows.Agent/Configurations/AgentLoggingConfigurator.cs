using Microsoft.Extensions.Configuration;
using Serilog;
using Serilog.Events;

namespace GameServer.Windows.Agent.Configurations;

public static class AgentLoggingConfigurator
{
    private const string DefaultOutputTemplate =
        "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} {Level:u3}] [{SourceContext}] {Message:lj}{NewLine}{Exception}";

    public static string ResolveLogDirectory(FileLoggingOptions options, string? commonAppDataOverride = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!string.IsNullOrWhiteSpace(options.LogDirectory))
        {
            return Environment.ExpandEnvironmentVariables(options.LogDirectory.Trim());
        }

        string? programData = commonAppDataOverride
            ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

        if (!string.IsNullOrWhiteSpace(programData))
        {
            return Path.Combine(programData, "GameServer.Windows.Agent", "logs");
        }

        return Path.Combine(AppContext.BaseDirectory, "logs");
    }

    public static LogEventLevel ResolveMinimumLevel(FileLoggingOptions options, IConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        string? configured = options.MinimumLevel;
        if (string.IsNullOrWhiteSpace(configured))
        {
            configured = configuration?["Logging:LogLevel:Default"];
        }

        if (!string.IsNullOrWhiteSpace(configured) &&
            Enum.TryParse<LogEventLevel>(configured.Trim(), ignoreCase: true, out LogEventLevel parsed))
        {
            return parsed;
        }

        return LogEventLevel.Information;
    }

    public static LoggerConfiguration BuildLoggerConfiguration(
        FileLoggingOptions options,
        string assemblyVersion,
        out string? resolvedLogFilePath,
        IConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        LogEventLevel minimumLevel = ResolveMinimumLevel(options, configuration);

        LoggerConfiguration config = new LoggerConfiguration()
            .MinimumLevel.Is(minimumLevel)
            .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.AspNetCore.SignalR", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("ApplicationName", "GameServer.Windows.Agent")
            .Enrich.WithProperty("ApplicationVersion", assemblyVersion)
            .Enrich.WithProperty("NodeName", Environment.MachineName);

        if (configuration is not null && configuration.GetSection("Serilog").Exists())
        {
            config.ReadFrom.Configuration(configuration);
        }

        config.WriteTo.Console();

        resolvedLogFilePath = null;
        if (!options.Enabled)
        {
            return config;
        }

        string logDir = ResolveLogDirectory(options);
        Directory.CreateDirectory(logDir);

        string fileName = string.IsNullOrWhiteSpace(options.FileName)
            ? "windows-agent-.log"
            : options.FileName.Trim();
        resolvedLogFilePath = Path.Combine(logDir, fileName);

        long fileSizeLimit = options.FileSizeLimitBytes > 0
            ? options.FileSizeLimitBytes
            : 10L * 1024 * 1024;
        int? retainedCount = options.RetainedFileCountLimit > 0
            ? options.RetainedFileCountLimit
            : null;
        TimeSpan? retainedAge = options.RetainedFileTimeLimitDays > 0
            ? TimeSpan.FromDays(options.RetainedFileTimeLimitDays)
            : null;

        config.WriteTo.File(
            path: resolvedLogFilePath,
            outputTemplate: DefaultOutputTemplate,
            rollingInterval: RollingInterval.Day,
            rollOnFileSizeLimit: true,
            fileSizeLimitBytes: fileSizeLimit,
            retainedFileCountLimit: retainedCount,
            retainedFileTimeLimit: retainedAge,
            shared: true);

        return config;
    }
}
