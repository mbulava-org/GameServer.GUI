using System.Runtime.InteropServices;

namespace GameServer.Windows.Agent.Native;

/// <summary>
/// Wraps a Win32 Job Object to ensure that all child and grandchild processes spawned by
/// a game server executable (e.g. batch file wrappers or shipping binaries) are cleanly
/// terminated when the parent process exits or when the job handle is disposed.
/// </summary>
public sealed class JobObject : IDisposable
{
    private IntPtr _handle;
    private bool _disposed;

    public JobObject(string? name = null)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        _handle = CreateJobObject(IntPtr.Zero, name);
        if (_handle == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"Could not create Job Object (Win32 Error: {error})");
        }

        // Configure the job object so that closing it automatically kills all associated processes.
        var info = new JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        };

        var extendedInfo = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = info
        };

        var length = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
        var extendedInfoPtr = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.StructureToPtr(extendedInfo, extendedInfoPtr, false);

            if (!SetInformationJobObject(_handle, JobObjectExtendedLimitInformation, extendedInfoPtr, (uint)length))
            {
                var error = Marshal.GetLastWin32Error();
                throw new InvalidOperationException($"Could not set Job Object limit flags (Win32 Error: {error})");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(extendedInfoPtr);
        }
    }

    /// <summary>
    /// Assigns a running process to this Job Object.
    /// </summary>
    public bool AssignProcess(IntPtr processHandle)
    {
        if (_disposed || _handle == IntPtr.Zero || !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return false;
        }

        return AssignProcessToJobObject(_handle, processHandle);
    }

    /// <summary>
    /// Queries aggregate CPU and I/O accounting strictly for the processes assigned to this Job Object
    /// (the game server process and any child processes it spawned — never host-wide totals).
    /// </summary>
    public JobAccountingSnapshot? QueryAccountingInfo()
    {
        if (_disposed || _handle == IntPtr.Zero || !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return null;
        }

        var size = Marshal.SizeOf<JOBOBJECT_BASIC_AND_IO_ACCOUNTING_INFORMATION>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryInformationJobObject(_handle, JobObjectBasicAndIoAccountingInformation, buffer, (uint)size, out _))
            {
                return null;
            }

            var info = Marshal.PtrToStructure<JOBOBJECT_BASIC_AND_IO_ACCOUNTING_INFORMATION>(buffer);
            var totalCpuTicks = unchecked(info.BasicInfo.TotalUserTime + info.BasicInfo.TotalKernelTime);
            return new JobAccountingSnapshot(
                TotalProcessorTime: TimeSpan.FromTicks(Math.Max(0, totalCpuTicks)),
                ActiveProcesses: (int)info.BasicInfo.ActiveProcesses,
                ReadTransferBytes: (long)Math.Min(info.IoInfo.ReadTransferCount, (ulong)long.MaxValue),
                WriteTransferBytes: (long)Math.Min(info.IoInfo.WriteTransferCount, (ulong)long.MaxValue),
                OtherTransferBytes: (long)Math.Min(info.IoInfo.OtherTransferCount, (ulong)long.MaxValue));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// Returns the active process IDs currently belonging to this Job Object.
    /// </summary>
    public IReadOnlyList<int> GetProcessIds()
    {
        if (_disposed || _handle == IntPtr.Zero || !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return [];
        }

        const int maxPids = 256;
        var headerSize = Marshal.SizeOf<JOBOBJECT_BASIC_PROCESS_ID_LIST_HEADER>();
        var bufferSize = headerSize + (maxPids * IntPtr.Size);
        var buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            if (!QueryInformationJobObject(_handle, JobObjectBasicProcessIdList, buffer, (uint)bufferSize, out _))
            {
                return [];
            }

            var header = Marshal.PtrToStructure<JOBOBJECT_BASIC_PROCESS_ID_LIST_HEADER>(buffer);
            var count = (int)Math.Min(header.NumberOfProcessIdsInList, (uint)maxPids);
            var pids = new List<int>(count);
            for (var i = 0; i < count; i++)
            {
                var pidPtr = Marshal.ReadIntPtr(buffer, headerSize + (i * IntPtr.Size));
                var pid = pidPtr.ToInt32();
                if (pid > 0)
                {
                    pids.Add(pid);
                }
            }

            return pids;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        if (_handle != IntPtr.Zero && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            CloseHandle(_handle);
            _handle = IntPtr.Zero;
        }

        _disposed = true;
        GC.SuppressFinalize(this);
    }

    ~JobObject()
    {
        Dispose();
    }

    #region Win32 P/Invoke

    private const int JobObjectBasicProcessIdList = 3;
    private const int JobObjectBasicAndIoAccountingInformation = 8;
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        int JobObjectInfoClass,
        IntPtr lpJobObjectInfo,
        uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(
        IntPtr hJob,
        int JobObjectInfoClass,
        IntPtr lpJobObjectInfo,
        uint cbJobObjectInfoLength,
        out uint lpReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_ACCOUNTING_INFORMATION
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_AND_IO_ACCOUNTING_INFORMATION
    {
        public JOBOBJECT_BASIC_ACCOUNTING_INFORMATION BasicInfo;
        public IO_COUNTERS IoInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_PROCESS_ID_LIST_HEADER
    {
        public uint NumberOfAssignedProcesses;
        public uint NumberOfProcessIdsInList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryLimit;
        public UIntPtr PeakJobMemoryLimit;
    }

    #endregion
}

public sealed record JobAccountingSnapshot(
    TimeSpan TotalProcessorTime,
    int ActiveProcesses,
    long ReadTransferBytes,
    long WriteTransferBytes,
    long OtherTransferBytes);
