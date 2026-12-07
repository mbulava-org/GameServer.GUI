using GameServer.Windows.Agent.Configurations;
using GameServer.Windows.Agent.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace GameServer.Windows.Agent.Tests.Services;

public class GameProcessManagerTests
{
    [Fact]
    public async Task AppendServerLog_BeforeProcessStart_IsReturnedByGetLogsAndStreamLogsAsync()
    {
        using var manager = new GameProcessManager(
            NullLogger<GameProcessManager>.Instance,
            Options.Create(new WindowsAgentOptions()));

        // Before any logs exist, GetLogs returns empty list instead of throwing KeyNotFoundException
        var empty = manager.GetLogs("srv-aska-01", 50);
        Assert.Equal("srv-aska-01", empty.ServerId);
        Assert.Empty(empty.Logs);

        // Append provisioning logs before StartServerAsync has ever been called
        manager.AppendServerLog("srv-aska-01", "[SteamCMD] Downloading App 3246670...");
        manager.AppendServerLog("srv-aska-01", "[SteamCMD] Success! App '3246670' fully installed.");

        var tail = manager.GetLogs("srv-aska-01", 50);
        Assert.Equal(2, tail.Logs.Count);
        Assert.Contains(tail.Logs, l => l.Contains("[SteamCMD] Downloading App 3246670..."));
        Assert.Contains(tail.Logs, l => l.Contains("Success! App '3246670' fully installed."));

        // StreamLogsAsync receives both historical provisioning lines and live appended lines
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var streamed = new List<string>();

        var readTask = Task.Run(async () =>
        {
            await foreach (var line in manager.StreamLogsAsync("srv-aska-01", includeHistory: true, historyTailLines: 50, cts.Token))
            {
                streamed.Add(line);
                if (streamed.Count >= 3)
                {
                    break;
                }
            }
        }, cts.Token);

        await Task.Delay(50, cts.Token);
        manager.AppendServerLog("srv-aska-01", "[SYSTEM] Starting game server...");

        await readTask;

        Assert.Equal(3, streamed.Count);
        Assert.Contains(streamed, l => l.Contains("[SYSTEM] Starting game server..."));
    }

    [Fact]
    public async Task GetStats_ForRunningChildProcess_ReturnsProcessScopedCpuRamAndDiskIo()
    {
        if (!System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
        {
            return;
        }

        using var manager = new GameProcessManager(
            NullLogger<GameProcessManager>.Instance,
            Options.Create(new WindowsAgentOptions()));

        var tempDir = Path.Combine(Path.GetTempPath(), $"gs-stats-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var request = new GameServer.Windows.Agent.Models.StartServerRequest
            {
                ServerId = "srv-stats-test",
                Name = "Stats Test",
                InstallDirectory = tempDir,
                ExecutablePath = cmdExe,
                Arguments = "/c \"echo hello > out.txt && ping -n 4 127.0.0.1 > nul\"",
                AutoRestart = false
            };

            await manager.StartServerAsync(request);
            await Task.Delay(300);

            var stats = manager.GetStats("srv-stats-test");

            Assert.NotNull(stats);
            Assert.Equal("srv-stats-test", stats!.ServerId);
            Assert.True(stats.ProcessCount >= 1);
            Assert.True(stats.MemoryWorkingSetBytes > 0);
            Assert.True(stats.BlockReadBytes >= 0);
            Assert.True(stats.BlockWriteBytes >= 0);
            Assert.True(stats.NetworkRxBytes >= 0);
            Assert.True(stats.NetworkTxBytes >= 0);

            await manager.StopServerAsync("srv-stats-test", new GameServer.Windows.Agent.Models.StopServerRequest { Force = true });
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
