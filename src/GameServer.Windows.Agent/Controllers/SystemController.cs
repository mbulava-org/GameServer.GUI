using GameServer.Windows.Agent.Interfaces;
using GameServer.Windows.Agent.Models;
using Microsoft.AspNetCore.Mvc;

namespace GameServer.Windows.Agent.Controllers;

/// <summary>
/// Exposes unified host system utilization metrics for the Windows agent node.
/// </summary>
[ApiController]
[Route("api/[controller]")]
public sealed class SystemController(
    IWindowsResourceMonitor resourceMonitor,
    IGameProcessManager processManager) : ControllerBase
{
    [HttpGet("metrics")]
    [ProducesResponseType(200, Type = typeof(WindowsSystemMetricsResponse))]
    public ActionResult<WindowsSystemMetricsResponse> GetMetrics()
    {
        var host = resourceMonitor.GetHostSnapshot();
        var servers = processManager.GetAllServers().ToList();
        var runningCount = servers.Count(s => s.Status == ServerProcessStatus.Running);

        return Ok(MapToMetricsResponse(host, runningCount, servers.Count));
    }

    internal static WindowsSystemMetricsResponse MapToMetricsResponse(
        HostResourceSnapshot host,
        int runningManagedServers,
        int totalManagedServers)
    {
        return new WindowsSystemMetricsResponse
        {
            CollectedAtUtc = host.Timestamp,
            HostName = host.HostName,
            OsDescription = string.IsNullOrWhiteSpace(host.OsDescription) ? host.OsVersion : host.OsDescription,
            Architecture = host.Architecture,
            AgentVersion = host.AgentVersion,
            ProcessorCount = host.ProcessorCount,
            CpuUsagePercent = host.HostCpuPercent,
            TotalMemoryBytes = host.TotalMemoryBytes,
            UsedMemoryBytes = host.UsedMemoryBytes,
            AvailableMemoryBytes = host.FreeMemoryBytes,
            MemoryUsagePercent = host.MemoryUsagePercent,
            UptimeSeconds = host.UptimeSeconds,
            RunningManagedServers = runningManagedServers,
            TotalManagedServers = totalManagedServers,
            Drives = host.Drives.Select(d => new WindowsDriveMetricsResponse
            {
                Name = d.Name,
                VolumeLabel = d.VolumeLabel,
                FileSystem = d.FileSystem,
                TotalBytes = d.TotalBytes,
                UsedBytes = d.UsedBytes,
                AvailableFreeBytes = d.AvailableFreeBytes,
                UsedPercent = d.UsedPercent
            }).ToList()
        };
    }
}

public sealed class WindowsSystemMetricsResponse
{
    public DateTime CollectedAtUtc { get; set; } = DateTime.UtcNow;
    public string HostName { get; set; } = string.Empty;
    public string OsDescription { get; set; } = string.Empty;
    public string? KernelVersion { get; set; }
    public string Architecture { get; set; } = string.Empty;
    public string AgentVersion { get; set; } = string.Empty;
    public string? DockerVersion { get; set; }

    public int ProcessorCount { get; set; }
    public double CpuUsagePercent { get; set; }
    public double? LoadAverage1m { get; set; }
    public double? LoadAverage5m { get; set; }
    public double? LoadAverage15m { get; set; }

    public long TotalMemoryBytes { get; set; }
    public long UsedMemoryBytes { get; set; }
    public long AvailableMemoryBytes { get; set; }
    public double MemoryUsagePercent { get; set; }

    public long? UptimeSeconds { get; set; }

    public int? RunningManagedServers { get; set; }
    public int? TotalManagedServers { get; set; }

    public List<WindowsDriveMetricsResponse> Drives { get; set; } = [];
}

public sealed class WindowsDriveMetricsResponse
{
    public string Name { get; set; } = string.Empty;
    public string VolumeLabel { get; set; } = string.Empty;
    public string FileSystem { get; set; } = string.Empty;
    public long TotalBytes { get; set; }
    public long UsedBytes { get; set; }
    public long AvailableFreeBytes { get; set; }
    public double UsedPercent { get; set; }
}
