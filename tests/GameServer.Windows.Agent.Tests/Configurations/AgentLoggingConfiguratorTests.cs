using GameServer.Windows.Agent.Configurations;

namespace GameServer.Windows.Agent.Tests.Configurations;

public sealed class AgentLoggingConfiguratorTests
{
    [Fact]
    public void ResolveLogDirectory_DefaultsToProgramDataSubfolder()
    {
        var options = new FileLoggingOptions();
        var resolved = AgentLoggingConfigurator.ResolveLogDirectory(options, @"C:\ProgramData");

        Assert.Equal(Path.Combine(@"C:\ProgramData", "GameServer.Windows.Agent", "logs"), resolved);
    }

    [Fact]
    public void ResolveLogDirectory_UsesExplicitOverrideWhenConfigured()
    {
        var options = new FileLoggingOptions { LogDirectory = @"D:\CustomLogs\WindowsAgent" };
        var resolved = AgentLoggingConfigurator.ResolveLogDirectory(options, @"C:\ProgramData");

        Assert.Equal(@"D:\CustomLogs\WindowsAgent", resolved);
    }

    [Fact]
    public void BuildLoggerConfiguration_WritesRollingLogFileWhenEnabled()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"win-agent-logs-{Guid.NewGuid():N}");
        try
        {
            var options = new FileLoggingOptions
            {
                Enabled = true,
                LogDirectory = tempDir,
                FileName = "test-agent-.log",
                FileSizeLimitBytes = 1024 * 1024,
                RetainedFileCountLimit = 5,
                RetainedFileTimeLimitDays = 7
            };

            using var logger = AgentLoggingConfigurator
                .BuildLoggerConfiguration(options, "1.0.0.0", out var logFilePath)
                .CreateLogger();

            Assert.NotNull(logFilePath);
            Assert.StartsWith(tempDir, logFilePath, StringComparison.OrdinalIgnoreCase);

            logger.Information("Service logging verification entry");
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
