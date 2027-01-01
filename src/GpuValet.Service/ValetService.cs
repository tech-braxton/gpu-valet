using System;
using System.ServiceProcess;
using System.Threading;
using GpuValet.Contracts;
using GpuValet.Core;
using GpuValet.Core.Pipe;
using GpuValet.Core.Windows;

namespace GpuValet.Service;

/// <summary>Connects the engine to Windows: start, stop, sleep, and the pipe.</summary>
internal sealed class ValetService : ServiceBase
{
    private const int WatchMs = 5000, IdleMs = 30000;
    private readonly ManualResetEvent _stop = new(false);
    private ILog? _log;
    private EngineLock? _lock;
    private Valet? _valet;
    private PipeServer? _pipe;
    private WakeTracker? _wakes;

    public ValetService()
    {
        ServiceName = Names.ServiceName;
        (CanStop, CanShutdown, CanPauseAndContinue, CanHandlePowerEvent, AutoLog) = (true, true, false, true, false);
    }

    protected override void OnStart(string[] args)
    {
        var folder = new DataFolder(DataFolder.Default).Secure();
        _log = RealWorld.LogIn(folder);
        try
        {
            _log.Write($"Service {RealWorld.Version} started");
            _lock = new EngineLock(_log, folder.CanUse(EngineLock.FileName) ? folder.Path : null);
            _wakes = RealWorld.Wakes(folder, _log);
            var report = new WindowsReport(folder.Path, _log);
            _valet = new Valet(RealWorld.Create(folder, _log), _lock, RealWorld.Version, v => DiagnosticsReport.Build(v, report),
                work => new Thread(() => work()) { IsBackground = true, Name = "Operation" }.Start(), _wakes);
            // Recovery first: bringing the GPU back must not depend on the pipe.
            _valet.Start();
            _pipe = new PipeServer(Names.PipeName, _valet.Handle, _log);
            _valet.StatusChanged += _pipe.Publish;
            _pipe.Start();
        }
        catch (Exception e)
        {
            _log.Write($"The service cannot run: {e.GetType().Name}: {e.Message}");
            if (_valet == null) throw;
            // Another program has our pipe. Finish what a crash may have left, then stop.
            new Thread(() =>
            {
                _valet.Stop(TimeSpan.FromMinutes(15));
                ExitCode = 1064;      // ERROR_EXCEPTION_IN_SERVICE: Windows tries again later
                Stop();
            }) { IsBackground = true }.Start();
            return;
        }
        new Thread(Watch) { IsBackground = true, Name = "Watch" }.Start();
    }

    /// <summary>Looks more often while somebody is watching, or while something can change. Otherwise the PC may rest.</summary>
    private void Watch()
    {
        for (var waited = WatchMs; !_stop.WaitOne(WatchMs); waited += WatchMs)
        {
            if (waited < IdleMs && !_pipe!.HasSubscribers && !_valet!.NeedsWatching) continue;
            waited = 0;
            try { _wakes!.Tick(); }
            catch (Exception e) { _log!.Write($"Counting wakes: {e.GetType().Name}: {e.Message}"); }
            try { _valet!.Poll(withBattery: _pipe!.HasSubscribers); }
            catch (Exception e) { _log!.Write($"Watching: {e.GetType().Name}: {e.Message}"); }
        }
    }

    /// <summary>Also after a shutdown with Fast Startup, which does not start the service anew.</summary>
    protected override bool OnPowerEvent(PowerBroadcastStatus status)
    {
        if (status is PowerBroadcastStatus.Suspend) _valet?.Suspending();
        if (status is PowerBroadcastStatus.ResumeAutomatic or PowerBroadcastStatus.ResumeSuspend or PowerBroadcastStatus.ResumeCritical)
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { _valet?.Resumed(); }
                catch (Exception e) { _log?.Write($"After waking up: {e.GetType().Name}: {e.Message}"); }
            });
        return true;
    }

    /// <summary>A running operation ends in bringing the GPU back. That can take a while, and Windows has to know.</summary>
    protected override void OnStop()
    {
        _stop.Set();
        _pipe?.Dispose();
        for (var i = 0; i < 90 && _valet?.Stop(TimeSpan.FromSeconds(10)) == false; i++) RequestAdditionalTime(20000);
        StopCounting();
        _lock?.Dispose();
        _log?.Write("Service stopped");
    }

    /// <summary>Windows waits only a few seconds. Whatever is cut short is on disk, and the next start takes care of it.</summary>
    protected override void OnShutdown()
    {
        _log?.Write("Windows shuts down");
        _stop.Set();
        _pipe?.Dispose();
        _valet?.Stop(TimeSpan.FromSeconds(3));
        StopCounting();
    }

    /// <summary>Stops the trace if tracking is on, keeping the switch for the next start.</summary>
    private void StopCounting()
    {
        try { _wakes?.Stop(); }
        catch (Exception e) { _log?.Write($"Counting wakes: {e.GetType().Name}: {e.Message}"); }
    }
}
