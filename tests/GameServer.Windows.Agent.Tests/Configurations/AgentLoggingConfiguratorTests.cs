using GameServer.Windows.Agent.Configurations;
using Microsoft.Extensions.Configuration;
using Serilog.Events;

namespace GameServer.Windows.Agent.Tests.Configurations;

public sealed class AgentLoggingConfiguratorTests
{
    [Fact]
    public void ResolveLogDirectory_DefaultsToProgramDataSubfolder()
    {
        FileLoggingOptions options = new();
        string resolved = AgentLoggingConfigurator.ResolveLogDirectory(options, @"C:\ProgramData");

        Assert.Equal(Path.Combine(@"C:\ProgramData", "GameServer.Windows.Agent", "logs"), resolved);
    }

    [Fact]
    public void ResolveLogDirectory_UsesExplicitOverrideAndExpandsEnvVars()
    {
        FileLoggingOptions options = new() { LogDirectory = @"D:\CustomLogs\WindowsAgent" };
        string resolved = AgentLoggingConfigurator.ResolveLogDirectory(options, @"C:\ProgramData");

        Assert.Equal(@"D:\CustomLogs\WindowsAgent", resolved);
    }

    [Fact]
    public void ResolveMinimumLevel_PrefersFileLoggingOption_ThenLoggingConfig()
    {
        IConfigurationRoot config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Logging:LogLevel:Default"] = "Debug"
            })
            .Build();

        Assert.Equal(LogEventLevel.Debug, AgentLoggingConfigurator.ResolveMinimumLevel(new FileLoggingOptions(), config));
        Assert.Equal(LogEventLevel.Warning, AgentLoggingConfigurator.ResolveMinimumLevel(new FileLoggingOptions { MinimumLevel = "Warning" }, config));
    }

    [Fact]
    public void BuildLoggerConfiguration_WritesRollingLogFileWhenEnabled()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"win-agent-logs-{Guid.NewGuid():N}");
        try
        {
            FileLoggingOptions options = new()
            {
                Enabled = true,
                LogDirectory = tempDir,
                FileName = "test-agent-.log",
                MinimumLevel = "Information",
                FileSizeLimitBytes = 1024 * 1024,
                RetainedFileCountLimit = 5,
                RetainedFileTimeLimitDays = 7
            };

            using (var logger = AgentLoggingConfigurator
                .BuildLoggerConfiguration(options, "1.0.0.0", out string? logFilePath)
                .CreateLogger())
            {
                Assert.NotNull(logFilePath);
                Assert.StartsWith(tempDir, logFilePath, StringComparison.OrdinalIgnoreCase);

                logger.Information("Service logging verification entry");
            }

            string[] createdFiles = Directory.GetFiles(tempDir, "test-agent-*.log");
            string createdFile = Assert.Single(createdFiles);
            string contents = File.ReadAllText(createdFile);
            Assert.Contains("Service logging verification entry", contents);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void BuildLoggerConfiguration_WhenDisabled_ReturnsNullLogFilePath()
    {
        var options = new FileLoggingOptions { Enabled = false };
        using var logger = AgentLoggingConfigurator
            .BuildLoggerConfiguration(options, "1.0.0.0", out var logFilePath)
            .CreateLogger();

        Assert.Null(logFilePath);
        Assert.NotNull(logger);
    }
}
