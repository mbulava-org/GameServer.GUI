using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GameServer.Windows.Agent.Native;

public static class WindowsProcessHelper
{
    private const uint SEM_FAILCRITICALERRORS = 0x0001;
    private const uint SEM_NOGPFAULTERRORBOX = 0x0002;
    private const uint CTRL_C_EVENT = 0;
    private const uint CTRL_BREAK_EVENT = 1;

    private static readonly object ConsoleLock = new();

    private delegate bool ConsoleCtrlDelegate(uint ctrlType);

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint uMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GenerateConsoleCtrlEvent(uint dwCtrlEvent, uint dwProcessGroupId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(ConsoleCtrlDelegate? handlerRoutine, bool add);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr hProcess, out PROCESS_IO_COUNTERS lpIoCounters);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int pdwSize,
        bool bOrder,
        int ulAf,
        int tableClass,
        uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint SetPerTcpConnectionEStats(
        ref MIB_TCPROW row,
        int estatsType,
        ref TCP_ESTATS_DATA_RW_v0 rw,
        uint rwVersion,
        uint rwSize,
        uint offset);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetPerTcpConnectionEStats(
        ref MIB_TCPROW row,
        int estatsType,
        IntPtr rw,
        uint rwVersion,
        uint rwSize,
        IntPtr ros,
        uint rosVersion,
        uint rosSize,
        ref TCP_ESTATS_DATA_ROD_v0 rod,
        uint rodVersion,
        uint rodSize);

    private const int AF_INET = 2;
    private const int TCP_TABLE_OWNER_PID_ALL = 5;
    private const int TcpConnectionEstatsData = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW
    {
        public uint dwState;
        public uint dwLocalAddr;
        public uint dwLocalPort;
        public uint dwRemoteAddr;
        public uint dwRemotePort;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID
    {
        public uint dwState;
        public uint dwLocalAddr;
        public uint dwLocalPort;
        public uint dwRemoteAddr;
        public uint dwRemotePort;
        public uint dwOwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TCP_ESTATS_DATA_RW_v0
    {
        public byte EnableCollection;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TCP_ESTATS_DATA_ROD_v0
    {
        public ulong DataBytesOut;
        public ulong DataSegsOut;
        public ulong DataBytesIn;
        public ulong DataSegsIn;
        public ulong SegsOut;
        public ulong SegsIn;
        public uint SoftErrors;
        public uint SoftErrorReason;
        public uint SndUna;
        public uint SndNxt;
        public uint SndMax;
        public ulong ThruBytesAcked;
        public uint RcvNxt;
        public ulong ThruBytesReceived;
    }

    /// <summary>
    /// Reads cumulative I/O transfer byte counters for a single process handle.
    /// </summary>
    public static bool TryGetProcessIoCounters(IntPtr processHandle, out long readBytes, out long writeBytes, out long otherBytes)
    {
        readBytes = 0;
        writeBytes = 0;
        otherBytes = 0;

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || processHandle == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            if (GetProcessIoCounters(processHandle, out var counters))
            {
                readBytes = (long)Math.Min(counters.ReadTransferCount, (ulong)long.MaxValue);
                writeBytes = (long)Math.Min(counters.WriteTransferCount, (ulong)long.MaxValue);
                otherBytes = (long)Math.Min(counters.OtherTransferCount, (ulong)long.MaxValue);
                return true;
            }
        }
        catch
        {
            // Best effort
        }

        return false;
    }

    /// <summary>
    /// Sums TCP RX/TX bytes strictly for connections owned by the specified process IDs
    /// (never host-wide NIC totals). Returns (0, 0) on non-Windows or if unavailable.
    /// </summary>
    public static (long RxBytes, long TxBytes) GetProcessTreeNetworkIoBytes(IReadOnlyCollection<int> processIds)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || processIds.Count == 0)
        {
            return (0, 0);
        }

        var pidSet = new HashSet<uint>(processIds.Where(p => p > 0).Select(p => (uint)p));
        if (pidSet.Count == 0)
        {
            return (0, 0);
        }

        try
        {
            var bufferSize = 0;
            _ = GetExtendedTcpTable(IntPtr.Zero, ref bufferSize, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
            if (bufferSize <= 0)
            {
                return (0, 0);
            }

            var tablePtr = Marshal.AllocHGlobal(bufferSize);
            try
            {
                if (GetExtendedTcpTable(tablePtr, ref bufferSize, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0) != 0)
                {
                    return (0, 0);
                }

                var rowCount = Marshal.ReadInt32(tablePtr);
                var rowPtr = IntPtr.Add(tablePtr, sizeof(int));
                var rowSize = Marshal.SizeOf<MIB_TCPROW_OWNER_PID>();
                var rwSize = (uint)Marshal.SizeOf<TCP_ESTATS_DATA_RW_v0>();
                var rodSize = (uint)Marshal.SizeOf<TCP_ESTATS_DATA_ROD_v0>();

                ulong totalRx = 0;
                ulong totalTx = 0;

                for (var i = 0; i < rowCount; i++)
                {
                    var ownerRow = Marshal.PtrToStructure<MIB_TCPROW_OWNER_PID>(rowPtr);
                    rowPtr = IntPtr.Add(rowPtr, rowSize);

                    if (!pidSet.Contains(ownerRow.dwOwningPid))
                    {
                        continue;
                    }

                    var tcpRow = new MIB_TCPROW
                    {
                        dwState = ownerRow.dwState,
                        dwLocalAddr = ownerRow.dwLocalAddr,
                        dwLocalPort = ownerRow.dwLocalPort,
                        dwRemoteAddr = ownerRow.dwRemoteAddr,
                        dwRemotePort = ownerRow.dwRemotePort
                    };

                    var rw = new TCP_ESTATS_DATA_RW_v0 { EnableCollection = 1 };
                    _ = SetPerTcpConnectionEStats(ref tcpRow, TcpConnectionEstatsData, ref rw, 0, rwSize, 0);

                    var rod = new TCP_ESTATS_DATA_ROD_v0();
                    if (GetPerTcpConnectionEStats(ref tcpRow, TcpConnectionEstatsData, IntPtr.Zero, 0, 0, IntPtr.Zero, 0, 0, ref rod, 0, rodSize) == 0)
                    {
                        totalRx += rod.DataBytesIn;
                        totalTx += rod.DataBytesOut;
                    }
                }

                return (
                    (long)Math.Min(totalRx, (ulong)long.MaxValue),
                    (long)Math.Min(totalTx, (ulong)long.MaxValue));
            }
            finally
            {
                Marshal.FreeHGlobal(tablePtr);
            }
        }
        catch
        {
            return (0, 0);
        }
    }

    /// <summary>
    /// Suppresses Windows Error Reporting crash dialogs so a crashed game server process
    /// terminates immediately instead of hanging waiting for user interaction.
    /// </summary>
    public static void SuppressCrashDialogs()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX);
            }
            catch
            {
                // Best effort
            }
        }
    }

    /// <summary>
    /// Sends a console Ctrl+C event to a target process group to request a graceful shutdown
    /// without terminating the calling Windows Agent process.
    /// </summary>
    public static bool SendCtrlC(int processId)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || processId <= 0)
        {
            return false;
        }

        lock (ConsoleLock)
        {
            try
            {
                // Detach from any existing console first so AttachConsole targets only the child's console.
                FreeConsole();

                if (!AttachConsole((uint)processId))
                {
                    return false;
                }

                // Disable Ctrl+C handling for THIS process before broadcasting CTRL_C_EVENT to the
                // attached console; otherwise the Windows Agent itself receives Ctrl+C and shuts down.
                SetConsoleCtrlHandler(null, true);
                try
                {
                    var sent = GenerateConsoleCtrlEvent(CTRL_C_EVENT, 0);
                    // Allow the asynchronous Win32 control event to finish dispatching while ignored.
                    Thread.Sleep(200);
                    return sent;
                }
                finally
                {
                    FreeConsole();
                    SetConsoleCtrlHandler(null, false);
                }
            }
            catch
            {
                // Fall back
            }
        }

        return false;
    }

    /// <summary>
    /// Forcibly terminates a process and all of its child processes using taskkill or process tree kill.
    /// </summary>
    public static async Task KillProcessTreeAsync(int processId, CancellationToken cancellationToken = default)
    {
        if (processId <= 0)
        {
            return;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        catch (ArgumentException)
        {
            // Process already exited
            return;
        }
        catch (InvalidOperationException)
        {
            // Process already exited
            return;
        }
        catch
        {
            // Fall back to taskkill on Windows
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                using var taskkill = Process.Start(new ProcessStartInfo
                {
                    FileName = "taskkill.exe",
                    Arguments = $"/F /T /PID {processId}",
                    CreateNoWindow = true,
                    UseShellExecute = false
                });

                if (taskkill != null)
                {
                    await taskkill.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch
            {
                // Best effort
            }
        }
    }
}
