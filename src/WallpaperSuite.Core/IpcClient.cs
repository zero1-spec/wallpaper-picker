using System.Runtime.InteropServices;

namespace WallpaperSuite.Core;

/// <summary>
/// Client side of the WM_COPYDATA IPC: finds the daemon's hidden message-only
/// window by its fixed class name and sends a UTF-16 payload. No server, no port.
/// </summary>
public static class IpcClient
{
    private const uint SendTimeoutMs = 2000;

    /// <summary>Sends a command to the daemon. Returns false when no daemon is running or the send timed out.</summary>
    public static bool Send(string command, string? argument = null)
    {
        var daemonWindow = FindDaemonWindow();
        if (daemonWindow == IntPtr.Zero)
        {
            return false;
        }

        var payload = IpcCommand.Encode(command, argument);
        var payloadPtr = Marshal.StringToHGlobalUni(payload); // null-terminated
        var copyDataPtr = Marshal.AllocHGlobal(Marshal.SizeOf<NativeMethods.COPYDATASTRUCT>());
        try
        {
            var copyData = new NativeMethods.COPYDATASTRUCT
            {
                dwData = new UIntPtr(IpcCommand.Magic),
                cbData = checked((payload.Length + 1) * sizeof(char)), // include the null terminator
                lpData = payloadPtr,
            };
            Marshal.StructureToPtr(copyData, copyDataPtr, fDeleteOld: false);

            var sent = NativeMethods.SendMessageTimeout(
                daemonWindow,
                NativeMethods.WM_COPYDATA,
                IntPtr.Zero,
                copyDataPtr,
                NativeMethods.SMTO_ABORTIFHUNG,
                SendTimeoutMs,
                out _);
            if (sent == IntPtr.Zero)
            {
                int err = Marshal.GetLastWin32Error();
                SimpleLogger.Warn($"IPC SendMessageTimeout failed for command '{command}' (Win32 error {err})");
                return false;
            }

            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(copyDataPtr);
            Marshal.FreeHGlobal(payloadPtr);
        }
    }

    public static bool IsDaemonRunning() => FindDaemonWindow() != IntPtr.Zero;

    private static IntPtr FindDaemonWindow()
        => NativeMethods.FindWindowEx(NativeMethods.HWND_MESSAGE, IntPtr.Zero, IpcCommand.WindowClassName, null);
}
