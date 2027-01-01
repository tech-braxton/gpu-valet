using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using GpuValet.App.Copy;
using GpuValet.App.Protocol;
using GpuValet.Contracts;

namespace GpuValet.App.ViewModels;

/// <summary>What was recorded for one of the two states.</summary>
public sealed class WakeStateSummary
{
    public WakeStateSummary(GpuMode mode, WakeReport report)
    {
        var t = report.Of(mode);
        Name = AppCopy.ModeName(mode);
        var watched = t.SecondsWatched >= 60;
        var wakes = t.Count == 1 ? "1 wake" : $"{t.Count} wakes";
        if (!watched && t.Count == 0)
        {
            Headline = "Not watched yet";
            Rate = string.Empty;
            Awake = string.Empty;
        }
        else if (!watched)
        {
            Headline = $"{wakes} in under 1 min";
            Rate = string.Empty;
            Awake = string.Empty;
        }
        else
        {
            Headline = $"{wakes} in {Duration(t.SecondsWatched)}";
            Rate = t.PerHour is double perHour
                ? string.Format(CultureInfo.InvariantCulture, "{0:0.0} per hour", perHour)
                : string.Empty;
            var pct = Math.Max(0, Math.Min(100, 100 * t.SecondsAwake / t.SecondsWatched));
            Awake = string.Format(CultureInfo.InvariantCulture, "GPU on {0:0}% of the time", pct);
        }
    }

    public string Name { get; }
    public string Headline { get; }
    public string Rate { get; }
    public string Awake { get; }
    public string Spoken => string.Join(". ", new[] { $"{Name}: {Headline}", Rate, Awake }.Where(s => s.Length > 0));

    internal static string Duration(double seconds)
    {
        var minutes = (long)(seconds / 60);
        return minutes < 60 ? $"{minutes} min" : $"{minutes / 60} h {minutes % 60} min";
    }
}

public sealed class WakeLine
{
    public WakeLine(string left, string text, string right) => (Left, Text, Right) = (left, text, right);
    public string Left { get; }
    public string Text { get; }
    public string Right { get; }
}

/// <summary>Controls wake tracking and shows what was recorded for Normal and Parked. Reading this wakes nothing.</summary>
public sealed class WakesViewModel : ObservableObject
{
    private const int ShownReasons = 12, ShownWakes = 50;
    public const string OffEmptyNote = "When on, GPU Valet records what wakes your NVIDIA GPU and how long it stays on, and uses a little processor time while it is on.";
    public const string CompareNote = "Wakes depend on what you do. To compare, do the same things in both states for about as long.";

    private readonly IServiceClient _client;
    private readonly Func<string, bool> _confirm;
    private bool _isConnected, _isAsking;
    private WakeReport? _report;
    private CopyMessage? _errorBanner;

    public WakesViewModel(IServiceClient client, Func<string, bool> confirm)
    {
        (_client, _confirm) = (client, confirm);
        ToggleTrackingCommand = new AsyncRelayCommand(ToggleTrackingAsync, () => _isConnected && _report != null && !_isAsking);
        ClearCommand = new AsyncRelayCommand(ClearAsync, () => _isConnected && HasResults && !_isAsking);
    }

    public AsyncRelayCommand ToggleTrackingCommand { get; }
    public AsyncRelayCommand ClearCommand { get; }
    public ObservableCollection<WakeLine> Reasons { get; } = new();
    public ObservableCollection<WakeLine> Wakes { get; } = new();

    public bool HasReport => _report != null;
    public bool IsTracking => _report?.Tracking == true;
    public bool HasResults => _report != null && (
        _report.Normal.SecondsWatched >= 60 || _report.Normal.Count > 0 ||
        _report.Parked.SecondsWatched >= 60 || _report.Parked.Count > 0 ||
        _report.Reasons.Count > 0 || _report.Log.Count > 0);
    public bool ShowResults => HasReport && (IsTracking || HasResults);
    public bool ShowOffEmptyNote => HasReport && !IsTracking && !HasResults;

    public string TrackingStatus
    {
        get
        {
            if (_report == null) return string.Empty;
            if (!_report.Tracking) return "Off. Nothing is recorded.";
            if (_report.TrackingSince is DateTime since)
            {
                var local = since.ToLocalTime();
                return $"On since {local.ToString("dddd", CultureInfo.CurrentCulture)} {local.ToString("t", CultureInfo.CurrentCulture)}";
            }
            return "On";
        }
    }

    public WakeStateSummary? Normal => _report == null ? null : new WakeStateSummary(GpuMode.Normal, _report);
    public WakeStateSummary? Parked => _report == null ? null : new WakeStateSummary(GpuMode.Parked, _report);
    public string WatchingNote => _report is { Tracking: true, Watching: false }
        ? "Nothing is being counted right now, because Windows does not say when the GPU turns on. This can take a minute after Windows starts."
        : string.Empty;
    public bool HasWakes => Wakes.Count > 0;
    public bool HasReasons => Reasons.Count > 0;

    public CopyMessage? ErrorBanner
    {
        get => _errorBanner;
        private set { if (SetProperty(ref _errorBanner, value)) OnPropertyChanged(nameof(HasErrorBanner)); }
    }
    public bool HasErrorBanner => ErrorBanner != null;

    public void ApplyConnectionState(ServiceConnectionState state)
    {
        _isConnected = state == ServiceConnectionState.Connected;
        if (!_isConnected) ErrorBanner = AppCopy.ForDisconnected(state == ServiceConnectionState.Connecting);
        else if (ErrorBanner?.Badge == StatusBadgeKind.Disconnected) ErrorBanner = null;
        RaiseCommandStates();
    }

    /// <summary>When the page opens, and every 10 seconds while tracking is on and the page is shown.</summary>
    public Task RefreshAsync() => AskAsync("Reading the wake count", LoadReportAsync);

    private async Task ToggleTrackingAsync()
    {
        if (_report == null) return;
        var turnOn = !_report.Tracking;
        await AskAsync(turnOn ? "Turning wake tracking on" : "Turning wake tracking off", async () =>
        {
            var refusal = turnOn ? await _client.TrackWakesAsync() : await _client.StopTrackingWakesAsync();
            if (refusal != Refusal.None) ErrorBanner = AppCopy.ForRefusal(refusal);
            else await LoadReportAsync();
        });
    }

    private async Task ClearAsync()
    {
        if (!_confirm(AppCopy.ClearWakesQuestion)) return;
        await AskAsync("Clearing the wake count", async () =>
        {
            var refusal = await _client.ResetWakesAsync();
            if (refusal != Refusal.None) ErrorBanner = AppCopy.ForRefusal(refusal);
            else await LoadReportAsync();
        });
    }

    private async Task LoadReportAsync()
    {
        var (refusal, report) = await _client.GetWakesAsync();
        if (refusal != Refusal.None) ErrorBanner = AppCopy.ForRefusal(refusal);
        else if (report != null) { ErrorBanner = null; Apply(report); }
    }

    private async Task AskAsync(string what, Func<Task> ask)
    {
        if (!_isConnected || _isAsking) return;
        _isAsking = true;
        RaiseCommandStates();
        try { await ask(); }
        catch (TimeoutException) { ErrorBanner = AppCopy.ForCommandTimeout(what); }
        catch (ProtocolException e) { ErrorBanner = AppCopy.ForRefusal(e.Refusal); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { ErrorBanner = AppCopy.ForDisconnected(connecting: false); }
        finally
        {
            _isAsking = false;
            OnPropertyChanged(nameof(IsTracking));
            RaiseCommandStates();
        }
    }

    private void RaiseCommandStates()
    {
        ToggleTrackingCommand.RaiseCanExecuteChanged();
        ClearCommand.RaiseCanExecuteChanged();
    }

    public void Apply(WakeReport report)
    {
        _report = report;
        Show(Reasons, report.Reasons.Take(ShownReasons).Select(r => new WakeLine(AppCopy.ModeName(r.Mode), AppCopy.ForWakeCause(r.Cause, r.Name), $"{r.Count}x")));
        Show(Wakes, report.Log.Take(ShownWakes).Select(e => new WakeLine(AppCopy.ModeName(e.Mode), AppCopy.ForWakeCause(e.Cause, e.Name), When(e))));
        foreach (var name in new[]
        {
            nameof(HasReport), nameof(IsTracking), nameof(HasResults), nameof(ShowResults), nameof(ShowOffEmptyNote),
            nameof(TrackingStatus), nameof(Normal), nameof(Parked), nameof(WatchingNote), nameof(HasWakes), nameof(HasReasons),
        })
            OnPropertyChanged(name);
        RaiseCommandStates();
    }

    private static string When(WakeEntry e)
    {
        var time = e.Time.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        return e.Seconds == null ? time : $"{time}, {Math.Max(1, Math.Round(e.Seconds.Value)):0} s";
    }

    /// <summary>Leaves the list alone if it says the same already, so that a screen reader is not disturbed.</summary>
    private static void Show(ObservableCollection<WakeLine> list, IEnumerable<WakeLine> lines)
    {
        var now = lines.ToList();
        if (list.Select(l => (l.Left, l.Text, l.Right)).SequenceEqual(now.Select(l => (l.Left, l.Text, l.Right)))) return;
        list.Clear();
        foreach (var line in now) list.Add(line);
    }

    /// <summary>Everything that is known, for a spreadsheet.</summary>
    public string AsText()
    {
        if (_report == null) return string.Empty;
        var text = new StringBuilder();
        foreach (var s in new[] { Normal!, Parked! }) text.AppendLine(s.Spoken);
        text.AppendLine(TrackingStatus).AppendLine().AppendLine("Time\tState\tSeconds\tCause\tFirst\tDetails");
        foreach (var e in _report.Log)
            text.AppendLine(string.Join("\t", e.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), AppCopy.ModeName(e.Mode),
                e.Seconds?.ToString("0.0", CultureInfo.InvariantCulture) ?? "", AppCopy.ForWakeCause(e.Cause, e.Name), AppCopy.ForCardPart(e.First), e.Details ?? ""));
        return text.ToString();
    }
}
