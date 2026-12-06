using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Docker.DotNet;
using GameServer.Docker.Agent.Interfaces;
using GameServer.Docker.Agent.Models;

namespace GameServer.Docker.Agent.Services;

/// <summary>
/// Collects host-level system utilization metrics for the Docker node by combining
/// Linux procfs metrics (/host/proc or /proc), filesystem DriveInfo, and Docker daemon system info.
/// </summary>
public sealed class HostSystemMetricsService : IHostSystemMetricsService
{
    private static readonly HashSet<string> IgnoredFileSystems = new(StringComparer.OrdinalIgnoreCase)
    {
        "tmpfs",
        "devtmpfs",
        "proc",
        "sysfs",
        "cgroup",
        "cgroup2",
        "overlay",
        "squashfs",
        "mqueue",
        "devpts",
        "securityfs",
        "pstore",
        "debugfs",
        "tracefs",
        "hugetlbfs",
        "fusectl",
        "configfs",
        "nsfs",
        "ramfs",
        "autofs"
    };

    private readonly IDockerClient _dockerClient;
    private readonly ILogger<HostSystemMetricsService> _logger;
    private readonly string _procRoot;
    private readonly string _agentVersion;
    private readonly object _cpuLock = new();
    private CpuJiffies? _lastCpuSample;

    public HostSystemMetricsService(
        IDockerClient dockerClient,
        ILogger<HostSystemMetricsService> logger,
        string? procRootOverride = null)
    {
        _dockerClient = dockerClient;
        _logger = logger;
        _procRoot = ResolveProcRoot(procRootOverride);
        _agentVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.1";
    }

    public async Task<HostSystemMetrics> GetMetricsAsync(CancellationToken cancellationToken = default)
    {
        var metrics = new HostSystemMetrics
        {
            CollectedAtUtc = DateTime.UtcNow,
            HostName = Environment.GetEnvironmentVariable("NODE_NAME") ?? Environment.MachineName,
            OsDescription = RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.OSArchitecture.ToString(),
            AgentVersion = _agentVersion,
            ProcessorCount = Environment.ProcessorCount
        };

        // 1. Docker daemon system info (host OS, kernel, CPUs, memory total, container/image counts)
        try
        {
            var sysInfo = await _dockerClient.System.GetSystemInfoAsync(cancellationToken).ConfigureAwait(false);
            if (sysInfo is not null)
            {
                if (!string.IsNullOrWhiteSpace(sysInfo.Name))
                {
                    metrics.HostName = Environment.GetEnvironmentVariable("NODE_NAME") ?? sysInfo.Name;
                }

                if (!string.IsNullOrWhiteSpace(sysInfo.OperatingSystem))
                {
                    metrics.OsDescription = sysInfo.OperatingSystem;
                }

                if (!string.IsNullOrWhiteSpace(sysInfo.KernelVersion))
                {
                    metrics.KernelVersion = sysInfo.KernelVersion;
                }

                if (!string.IsNullOrWhiteSpace(sysInfo.Architecture))
                {
                    metrics.Architecture = sysInfo.Architecture;
                }

                if (!string.IsNullOrWhiteSpace(sysInfo.ServerVersion))
                {
                    metrics.DockerVersion = sysInfo.ServerVersion;
                }

                if (sysInfo.NCPU > 0)
                {
                    metrics.ProcessorCount = (int)sysInfo.NCPU;
                }

                if (sysInfo.MemTotal > 0)
                {
                    metrics.TotalMemoryBytes = sysInfo.MemTotal;
                }

                metrics.TotalContainers = (int)sysInfo.Containers;
                metrics.RunningContainers = (int)sysInfo.ContainersRunning;
                metrics.PausedContainers = (int)sysInfo.ContainersPaused;
                metrics.StoppedContainers = (int)sysInfo.ContainersStopped;
                metrics.ImagesCount = (int)sysInfo.Images;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not query Docker daemon system info while collecting host metrics.");
        }

        // 2. Host CPU usage from /proc/stat
        metrics.CpuUsagePercent = await SampleHostCpuPercentAsync(cancellationToken).ConfigureAwait(false);

        // 3. Host Memory usage from /proc/meminfo (with graceful GC fallback when not on Linux)
        PopulateMemoryMetrics(metrics);

        // 4. Host load average from /proc/loadavg
        PopulateLoadAverages(metrics);

        // 5. Host uptime from /proc/uptime (fallback to Environment.TickCount64)
        PopulateUptime(metrics);

        // 6. Storage drives
        metrics.Drives = CollectDrives();

        return metrics;
    }

    private async Task<double> SampleHostCpuPercentAsync(CancellationToken cancellationToken)
    {
        var statPath = Path.Combine(_procRoot, "stat");
        if (!File.Exists(statPath))
        {
            return 0;
        }

        try
        {
            var firstText = await File.ReadAllTextAsync(statPath, cancellationToken).ConfigureAwait(false);
            if (!TryParseProcStatCpu(firstText, out var sample))
            {
                return 0;
            }

            CpuJiffies? previous;
            lock (_cpuLock)
            {
                previous = _lastCpuSample;
                _lastCpuSample = sample;
            }

            if (previous is null)
            {
                // On the very first call, take a brief 100ms delta so the first UI render has real host CPU%.
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                var secondText = await File.ReadAllTextAsync(statPath, cancellationToken).ConfigureAwait(false);
                if (!TryParseProcStatCpu(secondText, out var secondSample))
                {
                    return 0;
                }

                lock (_cpuLock)
                {
                    _lastCpuSample = secondSample;
                }

                return CalculateCpuPercent(sample, secondSample);
            }

            return CalculateCpuPercent(previous.Value, sample);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to read host CPU usage from {Path}", statPath);
            return 0;
        }
    }

    private void PopulateMemoryMetrics(HostSystemMetrics metrics)
    {
        var memInfoPath = Path.Combine(_procRoot, "meminfo");
        if (File.Exists(memInfoPath))
        {
            try
            {
                var content = File.ReadAllText(memInfoPath);
                if (TryParseProcMemInfo(content, out var totalBytes, out var availableBytes))
                {
                    metrics.TotalMemoryBytes = totalBytes;
                    metrics.AvailableMemoryBytes = Math.Clamp(availableBytes, 0, totalBytes);
                    metrics.UsedMemoryBytes = Math.Max(0, totalBytes - metrics.AvailableMemoryBytes);
                    metrics.MemoryUsagePercent = totalBytes > 0
                        ? Math.Round((double)metrics.UsedMemoryBytes / totalBytes * 100.0, 1)
                        : 0;
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to read host memory metrics from {Path}", memInfoPath);
            }
        }

        // Fallback when /proc/meminfo is unavailable (e.g. non-Linux host during local dev/tests)
        var gcInfo = GC.GetGCMemoryInfo();
        var total = metrics.TotalMemoryBytes > 0 ? metrics.TotalMemoryBytes : gcInfo.TotalAvailableMemoryBytes;
        var used = Math.Clamp(gcInfo.MemoryLoadBytes, 0, total);
        metrics.TotalMemoryBytes = total;
        metrics.UsedMemoryBytes = used;
        metrics.AvailableMemoryBytes = Math.Max(0, total - used);
        metrics.MemoryUsagePercent = total > 0
            ? Math.Round((double)used / total * 100.0, 1)
            : 0;
    }

    private void PopulateLoadAverages(HostSystemMetrics metrics)
    {
        var loadAvgPath = Path.Combine(_procRoot, "loadavg");
        if (!File.Exists(loadAvgPath))
        {
            return;
        }

        try
        {
            var content = File.ReadAllText(loadAvgPath);
            if (TryParseProcLoadAvg(content, out var l1, out var l5, out var l15))
            {
                metrics.LoadAverage1m = l1;
                metrics.LoadAverage5m = l5;
                metrics.LoadAverage15m = l15;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to read load averages from {Path}", loadAvgPath);
        }
    }

    private void PopulateUptime(HostSystemMetrics metrics)
    {
        var uptimePath = Path.Combine(_procRoot, "uptime");
        if (File.Exists(uptimePath))
        {
            try
            {
                var content = File.ReadAllText(uptimePath);
                if (TryParseProcUptime(content, out var uptimeSeconds))
                {
                    metrics.UptimeSeconds = uptimeSeconds;
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to read host uptime from {Path}", uptimePath);
            }
        }

        metrics.UptimeSeconds = Environment.TickCount64 / 1000;
    }

    private List<HostDriveMetrics> CollectDrives()
    {
        var drives = new List<HostDriveMetrics>();
        var seenSignatures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (!drive.IsReady || drive.TotalSize <= 0)
                    {
                        continue;
                    }

                    if (drive.DriveType is not (DriveType.Fixed or DriveType.Network))
                    {
                        continue;
                    }

                    // Keep root "/" even if overlayfs inside Docker, skip noisy system pseudo mounts.
                    var isRoot = string.Equals(drive.Name, "/", StringComparison.Ordinal);
                    if (!isRoot && ShouldSkipMountPath(drive.Name, drive.DriveFormat))
                    {
                        continue;
                    }

                    // Deduplicate bind mounts that point to the exact same underlying filesystem size/free/format.
                    var signature = $"{drive.DriveFormat}|{drive.TotalSize}|{drive.TotalFreeSpace}";
                    if (!seenSignatures.Add(signature))
                    {
                        continue;
                    }

                    var total = drive.TotalSize;
                    var available = Math.Clamp(drive.AvailableFreeSpace, 0, total);
                    var used = Math.Max(0, total - available);

                    drives.Add(new HostDriveMetrics
                    {
                        Name = drive.Name,
                        VolumeLabel = drive.VolumeLabel ?? string.Empty,
                        FileSystem = drive.DriveFormat ?? string.Empty,
                        TotalBytes = total,
                        UsedBytes = used,
                        AvailableFreeBytes = available,
                        UsedPercent = total > 0 ? Math.Round((double)used / total * 100.0, 1) : 0
                    });
                }
                catch
                {
                    // Skip unreadable mount entries
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to enumerate host drives.");
        }

        return drives;
    }

    private static bool ShouldSkipMountPath(string mountPath, string? fileSystem)
    {
        if (!string.IsNullOrWhiteSpace(fileSystem) && IgnoredFileSystems.Contains(fileSystem))
        {
            return true;
        }

        if (mountPath.StartsWith("/proc", StringComparison.Ordinal) ||
            mountPath.StartsWith("/sys", StringComparison.Ordinal) ||
            mountPath.StartsWith("/dev", StringComparison.Ordinal) ||
            mountPath.StartsWith("/run", StringComparison.Ordinal) ||
            mountPath.StartsWith("/etc/", StringComparison.Ordinal) ||
            mountPath.StartsWith("/var/run/", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    private static string ResolveProcRoot(string? procRootOverride)
    {
        if (!string.IsNullOrWhiteSpace(procRootOverride))
        {
            return procRootOverride;
        }

        const string hostProc = "/host/proc";
        if (Directory.Exists(hostProc))
        {
            return hostProc;
        }

        return "/proc";
    }

    internal readonly record struct CpuJiffies(ulong Total, ulong Idle);

    internal static bool TryParseProcStatCpu(string procStatContent, out CpuJiffies jiffies)
    {
        jiffies = default;
        if (string.IsNullOrWhiteSpace(procStatContent))
        {
            return false;
        }

        using var reader = new StringReader(procStatContent);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (!line.StartsWith("cpu ", StringComparison.Ordinal))
            {
                continue;
            }

            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5)
            {
                return false;
            }

            ulong total = 0;
            ulong idle = 0;

            for (var i = 1; i < parts.Length; i++)
            {
                if (!ulong.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var val))
                {
                    return false;
                }

                total += val;
                // Field 4 = idle, Field 5 = iowait (if present)
                if (i == 4 || i == 5)
                {
                    idle += val;
                }
            }

            jiffies = new CpuJiffies(total, idle);
            return total > 0;
        }

        return false;
    }

    internal static double CalculateCpuPercent(CpuJiffies previous, CpuJiffies current)
    {
        if (current.Total <= previous.Total)
        {
            return 0;
        }

        var totalDelta = current.Total - previous.Total;
        var idleDelta = current.Idle >= previous.Idle ? current.Idle - previous.Idle : 0;
        var busyDelta = totalDelta >= idleDelta ? totalDelta - idleDelta : 0;

        var percent = (double)busyDelta / totalDelta * 100.0;
        return Math.Round(Math.Clamp(percent, 0.0, 100.0), 1);
    }

    internal static bool TryParseProcMemInfo(string content, out long totalBytes, out long availableBytes)
    {
        totalBytes = 0;
        availableBytes = 0;

        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        long? memTotalKb = null;
        long? memAvailableKb = null;
        long? memFreeKb = null;
        long? buffersKb = null;
        long? cachedKb = null;

        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var colonIdx = line.IndexOf(':');
            if (colonIdx <= 0)
            {
                continue;
            }

            var key = line[..colonIdx].Trim();
            var valuePart = line[(colonIdx + 1)..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!long.TryParse(valuePart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb))
            {
                continue;
            }

            switch (key)
            {
                case "MemTotal":
                    memTotalKb = kb;
                    break;
                case "MemAvailable":
                    memAvailableKb = kb;
                    break;
                case "MemFree":
                    memFreeKb = kb;
                    break;
                case "Buffers":
                    buffersKb = kb;
                    break;
                case "Cached":
                    cachedKb = kb;
                    break;
            }
        }

        if (!memTotalKb.HasValue || memTotalKb.Value <= 0)
        {
            return false;
        }

        totalBytes = memTotalKb.Value * 1024L;
        var availKb = memAvailableKb ?? ((memFreeKb ?? 0) + (buffersKb ?? 0) + (cachedKb ?? 0));
        availableBytes = Math.Max(0, availKb * 1024L);
        return true;
    }

    internal static bool TryParseProcLoadAvg(string content, out double l1, out double l5, out double l15)
    {
        l1 = l5 = l15 = 0;
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        var parts = content.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
        {
            return false;
        }

        return double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out l1)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out l5)
            && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out l15);
    }

    internal static bool TryParseProcUptime(string content, out long uptimeSeconds)
    {
        uptimeSeconds = 0;
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        var firstToken = content.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (double.TryParse(firstToken, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0)
        {
            uptimeSeconds = (long)seconds;
            return true;
        }

        return false;
    }
}
