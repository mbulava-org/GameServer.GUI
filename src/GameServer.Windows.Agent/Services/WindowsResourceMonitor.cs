using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using GameServer.Windows.Agent.Interfaces;

namespace GameServer.Windows.Agent.Services;

public sealed class WindowsResourceMonitor : IWindowsResourceMonitor
{
    private readonly ILogger<WindowsResourceMonitor> _logger;
    private readonly string _agentVersion;
    private readonly object _cpuLock = new();

    private bool _hasSystemTimeSample;
    private ulong _lastIdleTicks;
    private ulong _lastKernelTicks;
    private ulong _lastUserTicks;

    private DateTime _lastProcessCpuSample = DateTime.UtcNow;
    private TimeSpan _lastProcessCpuTotal = TimeSpan.Zero;

    public WindowsResourceMonitor(ILogger<WindowsResourceMonitor> logger)
    {
        _logger = logger;
        _agentVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.1";
    }

    public HostResourceSnapshot GetHostSnapshot()
    {
        var snapshot = new HostResourceSnapshot
        {
            HostName = Environment.MachineName,
            OsVersion = Environment.OSVersion.ToString(),
            OsDescription = RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.OSArchitecture.ToString(),
            AgentVersion = _agentVersion,
            ProcessorCount = Environment.ProcessorCount,
            UptimeSeconds = Environment.TickCount64 / 1000,
            Timestamp = DateTime.UtcNow
        };

        // Query memory
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var memStatus = new MEMORYSTATUSEX();
            if (GlobalMemoryStatusEx(memStatus))
            {
                snapshot.TotalMemoryBytes = (long)memStatus.ullTotalPhys;
                snapshot.FreeMemoryBytes = (long)memStatus.ullAvailPhys;
            }
        }
        else
        {
            // Fallback for non-Windows (GC heap info)
            var memInfo = GC.GetGCMemoryInfo();
            snapshot.TotalMemoryBytes = memInfo.TotalAvailableMemoryBytes;
            snapshot.FreeMemoryBytes = Math.Max(0, memInfo.TotalAvailableMemoryBytes - memInfo.MemoryLoadBytes);
        }

        // Query drives
        try
        {
            foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
            {
                snapshot.Drives.Add(new DriveResourceSnapshot
                {
                    Name = drive.Name,
                    VolumeLabel = drive.VolumeLabel,
                    FileSystem = drive.DriveFormat,
                    TotalBytes = drive.TotalSize,
                    AvailableFreeBytes = drive.AvailableFreeSpace
                });
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read drive information");
        }

        // Host-wide CPU usage
        snapshot.HostCpuPercent = SampleHostCpuPercent();

        return snapshot;
    }

    private double SampleHostCpuPercent()
    {
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return SampleWindowsSystemCpuPercent();
            }

            // Non-Windows fallback (used only when running unit tests on Linux/macOS CI)
            lock (_cpuLock)
            {
                var now = DateTime.UtcNow;
                var currentProcessTotal = Process.GetCurrentProcess().TotalProcessorTime;
                var timeDelta = (now - _lastProcessCpuSample).TotalMilliseconds;
                var cpuDelta = (currentProcessTotal - _lastProcessCpuTotal).TotalMilliseconds;

                _lastProcessCpuSample = now;
                _lastProcessCpuTotal = currentProcessTotal;

                if (timeDelta > 0)
                {
                    return Math.Round(Math.Clamp((cpuDelta / (timeDelta * Environment.ProcessorCount)) * 100.0, 0.0, 100.0), 1);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to sample host CPU utilization.");
        }

        return 0;
    }

    private double SampleWindowsSystemCpuPercent()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
        {
            return 0;
        }

        var idleTicks = FileTimeToUInt64(idle);
        var kernelTicks = FileTimeToUInt64(kernel);
        var userTicks = FileTimeToUInt64(user);

        ulong prevIdle;
        ulong prevKernel;
        ulong prevUser;
        bool hadPrevious;

        lock (_cpuLock)
        {
            hadPrevious = _hasSystemTimeSample;
            prevIdle = _lastIdleTicks;
            prevKernel = _lastKernelTicks;
            prevUser = _lastUserTicks;

            _lastIdleTicks = idleTicks;
            _lastKernelTicks = kernelTicks;
            _lastUserTicks = userTicks;
            _hasSystemTimeSample = true;
        }

        if (!hadPrevious)
        {
            // Take a short 100ms delta on first call so the first snapshot reflects real host CPU load.
            Thread.Sleep(100);
            if (!GetSystemTimes(out var idle2, out var kernel2, out var user2))
            {
                return 0;
            }

            var idleTicks2 = FileTimeToUInt64(idle2);
            var kernelTicks2 = FileTimeToUInt64(kernel2);
            var userTicks2 = FileTimeToUInt64(user2);

            lock (_cpuLock)
            {
                _lastIdleTicks = idleTicks2;
                _lastKernelTicks = kernelTicks2;
                _lastUserTicks = userTicks2;
            }

            return CalculateSystemCpuPercent(idleTicks, kernelTicks, userTicks, idleTicks2, kernelTicks2, userTicks2);
        }

        return CalculateSystemCpuPercent(prevIdle, prevKernel, prevUser, idleTicks, kernelTicks, userTicks);
    }

    internal static double CalculateSystemCpuPercent(
        ulong prevIdle,
        ulong prevKernel,
        ulong prevUser,
        ulong currIdle,
        ulong currKernel,
        ulong currUser)
    {
        var idleDelta = currIdle >= prevIdle ? currIdle - prevIdle : 0;
        var kernelDelta = currKernel >= prevKernel ? currKernel - prevKernel : 0;
        var userDelta = currUser >= prevUser ? currUser - prevUser : 0;

        // On Windows, kernel time includes idle time.
        var totalDelta = kernelDelta + userDelta;
        if (totalDelta == 0)
        {
            return 0;
        }

        var busyDelta = totalDelta >= idleDelta ? totalDelta - idleDelta : 0;
        var percent = (double)busyDelta / totalDelta * 100.0;
        return Math.Round(Math.Clamp(percent, 0.0, 100.0), 1);
    }

    private static ulong FileTimeToUInt64(FILETIME ft)
    {
        return ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private class MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;

        public MEMORYSTATUSEX()
        {
            dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(
        out FILETIME lpIdleTime,
        out FILETIME lpKernelTime,
        out FILETIME lpUserTime);
}
