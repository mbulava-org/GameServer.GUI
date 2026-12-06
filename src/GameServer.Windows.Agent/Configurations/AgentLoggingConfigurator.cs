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
            return options.LogDirectory.Trim();
        }

        var programData = commonAppDataOverride
            ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);

        if (!string.IsNullOrWhiteSpace(programData))
        {
            return Path.Combine(programData, "GameServer.Windows.Agent", "logs");
        }

        return Path.Combine(AppContext.BaseDirectory, "logs");
    }

    public static LoggerConfiguration BuildLoggerConfiguration(
        FileLoggingOptions options,
        string assemblyVersion,
        out string? resolvedLogFilePath)
    {
        ArgumentNullException.ThrowIfNull(options);

        var config = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.AspNetCore.SignalR", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("ApplicationName", "GameServer.Windows.Agent")
            .Enrich.WithProperty("ApplicationVersion", assemblyVersion)
            .Enrich.WithProperty("NodeName", Environment.MachineName)
            .WriteTo.Console();

        resolvedLogFilePath = null;
        if (!options.Enabled)
        {
            return config;
        }

        var logDir = ResolveLogDirectory(options);
        Directory.CreateDirectory(logDir);

        var fileName = string.IsNullOrWhiteSpace(options.FileName)
            ? "windows-agent-.log"
            : options.FileName.Trim();
        resolvedLogFilePath = Path.Combine(logDir, fileName);

        var fileSizeLimit = options.FileSizeLimitBytes > 0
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
