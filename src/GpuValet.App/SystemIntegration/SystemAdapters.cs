using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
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

public sealed class CloseAttemptResult
{
    public CloseAttemptResult(IReadOnlyList<int> closedPids, IReadOnlyList<int> stillRunningPids)
    {
        ClosedPids = closedPids;
        StillRunningPids = stillRunningPids;
    }

    public IReadOnlyList<int> ClosedPids { get; }
    public IReadOnlyList<int> StillRunningPids { get; }
}

public interface IProcessCloser
{
    Task<CloseAttemptResult> RequestGracefulCloseAsync(IReadOnlyList<int> processIds, CancellationToken cancel = default);
    Task<CloseAttemptResult> ForceCloseAsync(IReadOnlyList<int> processIds, CancellationToken cancel = default);
}

/// <summary>
/// Closes user-selected applications running as the current user. Never closes system processes or GPU Valet itself.
/// </summary>
internal sealed class Win32ProcessCloser : IProcessCloser
{
    private readonly TimeSpan _gracePeriod;

    public Win32ProcessCloser(TimeSpan? gracePeriod = null)
    {
        _gracePeriod = gracePeriod ?? TimeSpan.FromSeconds(3);
    }

    public async Task<CloseAttemptResult> RequestGracefulCloseAsync(IReadOnlyList<int> processIds, CancellationToken cancel = default)
    {
        var selfPid = Process.GetCurrentProcess().Id;
        var targets = processIds.Where(pid => pid > 0 && pid != selfPid).Distinct().ToList();
        var closed = new List<int>();
        var remaining = new List<int>();

        foreach (var pid in targets)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited)
                {
                    closed.Add(pid);
                    continue;
                }

                if (proc.CloseMainWindow())
                {
                    remaining.Add(pid);
                }
                else
                {
                    remaining.Add(pid);
                }
            }
            catch (ArgumentException)
            {
                closed.Add(pid);
            }
            catch (InvalidOperationException)
            {
                closed.Add(pid);
            }
            catch
            {
                remaining.Add(pid);
            }
        }

        if (remaining.Count > 0)
        {
            var deadline = DateTime.UtcNow + _gracePeriod;
            while (remaining.Count > 0 && DateTime.UtcNow < deadline && !cancel.IsCancellationRequested)
            {
                await Task.Delay(200, cancel).ConfigureAwait(false);
                for (var i = remaining.Count - 1; i >= 0; i--)
                {
                    if (!IsProcessAlive(remaining[i]))
                    {
                        closed.Add(remaining[i]);
                        remaining.RemoveAt(i);
                    }
                }
            }
        }

        return new CloseAttemptResult(closed, remaining);
    }

    public Task<CloseAttemptResult> ForceCloseAsync(IReadOnlyList<int> processIds, CancellationToken cancel = default)
    {
        var selfPid = Process.GetCurrentProcess().Id;
        var targets = processIds.Where(pid => pid > 0 && pid != selfPid).Distinct().ToList();
        var closed = new List<int>();
        var remaining = new List<int>();

        foreach (var pid in targets)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited)
                {
                    closed.Add(pid);
                    continue;
                }

                proc.Kill();
                if (proc.WaitForExit(2000))
                {
                    closed.Add(pid);
                }
                else
                {
                    remaining.Add(pid);
                }
            }
            catch (ArgumentException)
            {
                closed.Add(pid);
            }
            catch (InvalidOperationException)
            {
                closed.Add(pid);
            }
            catch
            {
                remaining.Add(pid);
            }
        }

        return Task.FromResult(new CloseAttemptResult(closed, remaining));
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }
}

public interface IExternalLauncher
{
    void OpenUrl(string url);
    void OpenStartupSettings();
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
}
