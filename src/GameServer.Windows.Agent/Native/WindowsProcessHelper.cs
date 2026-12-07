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
