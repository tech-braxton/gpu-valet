using System;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace GpuValet.Contracts;

/// <summary>How every client opens the pipe. Shared, so that the check of the other end exists only once.</summary>
public static class PipeClient
{
    /// <summary>
    /// Connects to the installed service. Throws UnauthorizedAccessException if another program answers on its pipe, and
    /// TimeoutException or IOException if nobody does.
    /// </summary>
    public static async Task<NamedPipeClientStream> ConnectToServiceAsync(int timeoutMs, CancellationToken cancel = default)
    {
        var pipe = await ConnectUncheckedAsync(Names.PipeName, timeoutMs, cancel).ConfigureAwait(false);
        try
        {
            if (!IsOurService(pipe)) throw new UnauthorizedAccessException("another program answers on the pipe of the service");
            return pipe;
        }
        catch { pipe.Dispose(); throw; }
    }

    /// <summary>Without the check. For the fake service and for tests only.</summary>
    public static async Task<NamedPipeClientStream> ConnectUncheckedAsync(string pipeName, int timeoutMs, CancellationToken cancel = default)
    {
        // Not PipeDirection.InOut: that asks for GENERIC_WRITE, which includes the right to add a server instance. The service
        // does not give that to users. Identification: the server may see who we are, but cannot act as us.
        var pipe = new NamedPipeClientStream(".", pipeName, PipeAccessRights.ReadWrite, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
        try { await pipe.ConnectAsync(timeoutMs, cancel).ConfigureAwait(false); return pipe; }
        catch { pipe.Dispose(); throw; }
    }

    /// <summary>True if the process at the other end is the one that Windows started as the GpuValet service.</summary>
    public static bool IsOurService(NamedPipeClientStream pipe)
    {
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var server)) throw new IOException("the other end of the pipe is unknown", new Win32Exception());
        var service = ServiceProcessId();
        return service != 0 && service == server;
    }

    /// <summary>0 if the service is not installed or does not run.</summary>
    private static uint ServiceProcessId()
    {
        var manager = OpenSCManagerW(null, null, 0x0001);                      // SC_MANAGER_CONNECT
        if (manager == IntPtr.Zero) return 0;
        try
        {
            var service = OpenServiceW(manager, Names.ServiceName, 0x0004);    // SERVICE_QUERY_STATUS
            if (service == IntPtr.Zero) return 0;
            try
            {
                return QueryServiceStatusEx(service, 0, out var s, Marshal.SizeOf(typeof(ServiceStatusProcess)), out _)
                    && s.CurrentState != 1 ? s.ProcessId : 0;                  // SERVICE_STOPPED
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint, ProcessId, ServiceFlags;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr OpenServiceW(IntPtr manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr service, int level, out ServiceStatusProcess status, int size, out int needed);
    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
