using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

namespace GpuValet.App.SystemIntegration;

public interface IScreenAwakeController : IDisposable
{
    bool IsKeepingScreenOn { get; }
    void SetKeepScreenOn(bool keepOn);
}

internal sealed class Win32ScreenAwakeController : IScreenAwakeController
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;

    private bool _active;

    public bool IsKeepingScreenOn => _active;

    public void SetKeepScreenOn(bool keepOn)
    {
        if (_active == keepOn) return;
        _active = keepOn;
        SetThreadExecutionState(keepOn ? (EsContinuous | EsDisplayRequired | EsSystemRequired) : EsContinuous);
    }

    public void Dispose()
    {
        SetKeepScreenOn(false);
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);
}

/// <summary>
/// Captures the identity of a user process when listed so PID reuse cannot cause the wrong program to be closed.
/// </summary>
public sealed class ProcessTarget
{
    public ProcessTarget(
        int processId,
        string displayName,
        string? capturedProcessName,
        DateTime? capturedStartTimeUtc,
        bool canCloseInCurrentSession)
    {
        ProcessId = processId;
        DisplayName = displayName;
        CapturedProcessName = capturedProcessName;
        CapturedStartTimeUtc = capturedStartTimeUtc;
        CanCloseInCurrentSession = canCloseInCurrentSession;
    }

    /// <summary>It has ended since it was listed, and Windows may have given its number to another program.</summary>
    public static ProcessTarget Ended(int processId, string displayName) => new(processId, displayName, null, null, false) { HasEnded = true };

    public bool HasEnded { get; private set; }
    public int ProcessId { get; }
    public string DisplayName { get; }
    public string? CapturedProcessName { get; }
    public DateTime? CapturedStartTimeUtc { get; }
    public bool CanCloseInCurrentSession { get; }
    /// <summary>What the program calls itself, such as "Microsoft Edge" for msedge. Only to show it: nothing is decided by it.</summary>
    public string? FriendlyName { get; set; }
    public string? ProgramPath { get; set; }
}

public sealed class CloseAttemptResult
{
    public CloseAttemptResult(IReadOnlyList<int> closedPids, IReadOnlyList<int> stillRunningPids, IReadOnlyList<int>? withoutWindowPids = null)
    {
        ClosedPids = closedPids;
        StillRunningPids = stillRunningPids;
        WithoutWindowPids = withoutWindowPids ?? Array.Empty<int>();
    }

    public IReadOnlyList<int> ClosedPids { get; }
    /// <summary>Asked to close, and still there.</summary>
    public IReadOnlyList<int> StillRunningPids { get; }
    /// <summary>Not even asked, as there is no window to close: often a helper that its app would start again.</summary>
    public IReadOnlyList<int> WithoutWindowPids { get; }
}

public interface IProcessCloser
{
    TimeSpan GracefulWaitPeriod { get; }
    ProcessTarget InspectProcess(int processId, string reportedName, bool reportedSystem);
    Task<CloseAttemptResult> RequestGracefulCloseAsync(IReadOnlyList<ProcessTarget> targets, CancellationToken cancel = default);
    Task<CloseAttemptResult> ForceCloseAsync(IReadOnlyList<ProcessTarget> targets, CancellationToken cancel = default);
}

/// <summary>
/// Closes user-selected applications running as the current user in the current session.
/// Verifies both process start time and process name on the same handle right before closing or killing,
/// guarding against Windows PID reuse. Never closes system processes, other users/sessions, or GPU Valet itself.
/// </summary>
internal sealed class Win32ProcessCloser : IProcessCloser
{
    private const uint TokenQuery = 0x0008;
    private const int TokenUserInfoClass = 1;

    private readonly TimeSpan _gracePeriod;
    private readonly SecurityIdentifier? _currentUserSid;
    private readonly int _currentSessionId;
    private readonly int _selfPid;

    public Win32ProcessCloser(TimeSpan? gracePeriod = null)
    {
        _gracePeriod = gracePeriod ?? TimeSpan.FromSeconds(20);
        using var self = Process.GetCurrentProcess();
        _selfPid = self.Id;
        _currentSessionId = self.SessionId;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            _currentUserSid = identity.User;
        }
        catch
        {
            _currentUserSid = null;
        }
    }

    public TimeSpan GracefulWaitPeriod => _gracePeriod;

    public ProcessTarget InspectProcess(int processId, string reportedName, bool reportedSystem)
    {
        var target = Inspect(processId, reportedName, reportedSystem);
        if (!target.HasEnded) (target.FriendlyName, target.ProgramPath) = ProgramInfo.Of(processId);
        return target;
    }

    private ProcessTarget Inspect(int processId, string reportedName, bool reportedSystem)
    {
        if (reportedSystem || processId <= 0 || processId == _selfPid)
        {
            return new ProcessTarget(processId, reportedName, null, null, canCloseInCurrentSession: false);
        }

        try
        {
            using var proc = Process.GetProcessById(processId);
            // The name can be read of any program. The list is a moment old, so this may be another one by now.
            if (!string.Equals(NormalizeProcessName(proc.ProcessName), NormalizeProcessName(reportedName), StringComparison.OrdinalIgnoreCase) || proc.HasExited)
            {
                return ProcessTarget.Ended(processId, reportedName);
            }

            if (proc.SessionId != _currentSessionId)
            {
                return new ProcessTarget(processId, reportedName, null, null, canCloseInCurrentSession: false);
            }

            if (!IsOwnedByCurrentUser(proc))
            {
                return new ProcessTarget(processId, reportedName, null, null, canCloseInCurrentSession: false);
            }

            var actualName = NormalizeProcessName(proc.ProcessName);
            var startTimeUtc = proc.StartTime.ToUniversalTime();
            return new ProcessTarget(processId, reportedName, actualName, startTimeUtc, canCloseInCurrentSession: true);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return ProcessTarget.Ended(processId, reportedName);
        }
        catch
        {
            // Cannot inspect (other user or elevated): do not offer to close it.
            return new ProcessTarget(processId, reportedName, null, null, canCloseInCurrentSession: false);
        }
    }

    public async Task<CloseAttemptResult> RequestGracefulCloseAsync(IReadOnlyList<ProcessTarget> targets, CancellationToken cancel = default)
    {
        var eligible = FilterEligible(targets);
        var closed = new List<int>();
        var withoutWindow = new List<int>();
        var waiting = new List<ProcessTarget>();

        foreach (var target in eligible)
        {
            try
            {
                using var proc = Process.GetProcessById(target.ProcessId);
                if (proc.HasExited || !MatchesSameProcessHandle(proc, target))
                {
                    // Already exited or Windows reused the PID for a different program.
                    closed.Add(target.ProcessId);
                    continue;
                }

                // It also refuses if the window shows a dialog. That may be the question about unsaved work, so wait.
                if (!proc.CloseMainWindow() && proc.MainWindowHandle == IntPtr.Zero) withoutWindow.Add(target.ProcessId);
                else waiting.Add(target);
            }
            catch (ArgumentException)
            {
                closed.Add(target.ProcessId);
            }
            catch (InvalidOperationException)
            {
                closed.Add(target.ProcessId);
            }
            catch
            {
                waiting.Add(target);
            }
        }

        if (waiting.Count > 0)
        {
            var deadline = DateTime.UtcNow + _gracePeriod;
            while (waiting.Count > 0 && DateTime.UtcNow < deadline && !cancel.IsCancellationRequested)
            {
                await Task.Delay(250, cancel).ConfigureAwait(false);
                for (var i = waiting.Count - 1; i >= 0; i--)
                {
                    if (!IsSameProcessStillAlive(waiting[i]))
                    {
                        closed.Add(waiting[i].ProcessId);
                        waiting.RemoveAt(i);
                    }
                }
            }
        }

        return new CloseAttemptResult(closed, waiting.Select(w => w.ProcessId).ToList(), withoutWindow);
    }

    public Task<CloseAttemptResult> ForceCloseAsync(IReadOnlyList<ProcessTarget> targets, CancellationToken cancel = default)
    {
        var eligible = FilterEligible(targets);
        var closed = new List<int>();
        var remaining = new List<int>();

        foreach (var target in eligible)
        {
            try
            {
                using var proc = Process.GetProcessById(target.ProcessId);
                if (proc.HasExited || !MatchesSameProcessHandle(proc, target))
                {
                    // Already exited or PID was reused for a different process: treat as closed.
                    closed.Add(target.ProcessId);
                    continue;
                }

                proc.Kill();
                if (proc.WaitForExit(3000))
                {
                    closed.Add(target.ProcessId);
                }
                else
                {
                    remaining.Add(target.ProcessId);
                }
            }
            catch (ArgumentException)
            {
                closed.Add(target.ProcessId);
            }
            catch (InvalidOperationException)
            {
                closed.Add(target.ProcessId);
            }
            catch
            {
                remaining.Add(target.ProcessId);
            }
        }

        return Task.FromResult(new CloseAttemptResult(closed, remaining));
    }

    internal static bool VerifySameIdentity(string actualProcessName, DateTime actualStartTimeUtc, ProcessTarget target)
    {
        if (target.CapturedStartTimeUtc == null || string.IsNullOrEmpty(target.CapturedProcessName))
        {
            return false;
        }

        var normalizedActual = NormalizeProcessName(actualProcessName);
        if (!string.Equals(normalizedActual, target.CapturedProcessName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return Math.Abs((actualStartTimeUtc.ToUniversalTime() - target.CapturedStartTimeUtc.Value.ToUniversalTime()).TotalMilliseconds) < 50;
    }

    private List<ProcessTarget> FilterEligible(IReadOnlyList<ProcessTarget> targets)
    {
        return targets
            .Where(t => t != null && t.CanCloseInCurrentSession && t.ProcessId > 0 && t.ProcessId != _selfPid &&
                        t.CapturedStartTimeUtc != null && !string.IsNullOrEmpty(t.CapturedProcessName))
            .GroupBy(t => t.ProcessId)
            .Select(g => g.First())
            .ToList();
    }

    private bool MatchesSameProcessHandle(Process proc, ProcessTarget target)
    {
        try
        {
            if (proc.SessionId != _currentSessionId) return false;
            if (!IsOwnedByCurrentUser(proc)) return false;
            return VerifySameIdentity(proc.ProcessName, proc.StartTime.ToUniversalTime(), target);
        }
        catch
        {
            return false;
        }
    }

    private bool IsSameProcessStillAlive(ProcessTarget target)
    {
        try
        {
            using var proc = Process.GetProcessById(target.ProcessId);
            if (proc.HasExited) return false;
            return MatchesSameProcessHandle(proc, target);
        }
        catch
        {
            return false;
        }
    }

    private bool IsOwnedByCurrentUser(Process proc)
    {
        if (_currentUserSid == null) return false;
        IntPtr tokenHandle = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(proc.Handle, TokenQuery, out tokenHandle))
            {
                return false;
            }

            GetTokenInformation(tokenHandle, TokenUserInfoClass, IntPtr.Zero, 0, out var needed);
            if (needed <= 0) return false;

            var buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!GetTokenInformation(tokenHandle, TokenUserInfoClass, buffer, needed, out _))
                {
                    return false;
                }

                var tokenUser = (TokenUser)Marshal.PtrToStructure(buffer, typeof(TokenUser))!;
                var processSid = new SecurityIdentifier(tokenUser.User.Sid);
                return processSid.Equals(_currentUserSid);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return false;
        }
        finally
        {
            if (tokenHandle != IntPtr.Zero) CloseHandle(tokenHandle);
        }
    }

    internal static string NormalizeProcessName(string name)
    {
        var trimmed = (name ?? string.Empty).Trim();
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileNameWithoutExtension(trimmed)
            : trimmed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenUser
    {
        public SidAndAttributes User;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle,
        int tokenInformationClass,
        IntPtr tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}

public interface IExternalLauncher
{
    void OpenUrl(string url);
    void OpenStartupSettings();
    void RestartWindows();
}

internal sealed class ShellExternalLauncher : IExternalLauncher
{
    public const string StartupSettingsUri = "ms-settings:startupapps";

    public void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) throw new ArgumentException("URL is empty.", nameof(url));
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Only HTTPS URLs may be opened.", nameof(url));
        }

        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    public void OpenStartupSettings()
    {
        Process.Start(new ProcessStartInfo(StartupSettingsUri) { UseShellExecute = true });
    }

    /// <summary>
    /// A real restart, which Fast Startup does not replace. Without /f, and with no delay, which would mean /f: apps can still ask
    /// about unsaved work.
    /// </summary>
    public void RestartWindows()
    {
        var shutdown = Path.Combine(Environment.SystemDirectory, "shutdown.exe");
        using var started = Process.Start(new ProcessStartInfo(shutdown, "/r /t 0") { UseShellExecute = false, CreateNoWindow = true });
        if (started != null && started.WaitForExit(3000) && started.ExitCode != 0)
        {
            throw new InvalidOperationException($"Windows refused with code {started.ExitCode}.");
        }
    }
}
