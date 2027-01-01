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

/// <summary>One of the two states that are compared.</summary>
public sealed class WakeStateSummary
{
    public WakeStateSummary(GpuMode mode, WakeReport report)
    {
        var t = report.Of(mode);
        Name = AppCopy.ModeName(mode);
        var watched = t.SecondsWatched >= 60;
        Count = t.Count == 1 ? "1 wake" : $"{t.Count} wakes";
        Detail = !watched ? "Not watched yet"
            : string.Format(CultureInfo.InvariantCulture, t.SecondsWatched < WakeComparison.MinSeconds ? "Watched for {1}. On for {2:0.0}% of the time." : "{0} over {1}. On for {2:0.0}% of the time.",
                WakeComparison.Rate(WakeComparison.PerHour(t)), Duration(t.SecondsWatched), 100 * t.SecondsAwake / t.SecondsWatched);
    }
    public string Name { get; }
    public string Count { get; }
    public string Detail { get; }
    public string Spoken => $"{Name}: {Count}. {Detail}";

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

/// <summary>How often the GPU woke up, normally and parked, and by what. Reading this wakes nothing.</summary>
public sealed class WakesViewModel : ObservableObject
{
    private const int ShownReasons = 12, ShownWakes = 50;
    private readonly IServiceClient _client;
    private readonly Func<string, bool> _confirm;
    private bool _isConnected, _isAsking;
    private WakeReport? _report;
    private CopyMessage? _errorBanner;

    public WakesViewModel(IServiceClient client, Func<string, bool> confirm)
    {
        (_client, _confirm) = (client, confirm);
        ResetCommand = new AsyncRelayCommand(ResetAsync, () => _isConnected && _report != null);
    }

    public AsyncRelayCommand ResetCommand { get; }
    public ObservableCollection<WakeLine> Reasons { get; } = new();
    public ObservableCollection<WakeLine> Wakes { get; } = new();

    public bool HasReport => _report != null;
    public WakeStateSummary? Normal => _report == null ? null : new WakeStateSummary(GpuMode.Normal, _report);
    public WakeStateSummary? Parked => _report == null ? null : new WakeStateSummary(GpuMode.Parked, _report);
    public WakeComparison? Comparison => WakeComparison.From(_report);
    public bool HasComparison => Comparison != null;
    public string Hint => _report == null || HasComparison ? string.Empty
        : "To compare, use your laptop as usual for at least 30 minutes in each state: once normally, and once parked.";
    public string Since => _report == null ? string.Empty : $"Counting since {_report.Since.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}.";
    public string WatchingNote => _report is { Watching: false } ? "Nothing is being counted right now, because Windows does not say when the GPU turns on. This can take a minute after Windows starts." : string.Empty;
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
        ResetCommand.RaiseCanExecuteChanged();
    }

    /// <summary>When the page opens, and every 10 seconds while it can be seen.</summary>
    public Task RefreshAsync() => AskAsync("Reading the wake count", async () =>
    {
        var (refusal, report) = await _client.GetWakesAsync();
        if (refusal != Refusal.None) ErrorBanner = AppCopy.ForRefusal(refusal);
        else if (report != null) { ErrorBanner = null; Apply(report); }
    });

    private async Task ResetAsync()
    {
        if (!_confirm(AppCopy.ResetWakesQuestion)) return;
        await AskAsync("Starting the count anew", async () =>
        {
            var refusal = await _client.ResetWakesAsync();
            if (refusal != Refusal.None) ErrorBanner = AppCopy.ForRefusal(refusal);
        });
        await RefreshAsync();
    }

    private async Task AskAsync(string what, Func<Task> ask)
    {
        if (!_isConnected || _isAsking) return;
        _isAsking = true;
        try { await ask(); }
        catch (TimeoutException) { ErrorBanner = AppCopy.ForCommandTimeout(what); }
        catch (ProtocolException e) { ErrorBanner = AppCopy.ForRefusal(e.Refusal); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { ErrorBanner = AppCopy.ForDisconnected(connecting: false); }
        finally { _isAsking = false; }
    }

    public void Apply(WakeReport report)
    {
        _report = report;
        Show(Reasons, report.Reasons.Take(ShownReasons).Select(r => new WakeLine(AppCopy.ModeName(r.Mode), AppCopy.ForWakeCause(r.Cause, r.Name), $"{r.Count}x")));
        Show(Wakes, report.Log.Take(ShownWakes).Select(e => new WakeLine(AppCopy.ModeName(e.Mode), AppCopy.ForWakeCause(e.Cause, e.Name), When(e))));
        foreach (var name in new[] { nameof(HasReport), nameof(Normal), nameof(Parked), nameof(Comparison), nameof(HasComparison), nameof(Hint), nameof(Since), nameof(WatchingNote), nameof(HasWakes), nameof(HasReasons) })
            OnPropertyChanged(name);
        ResetCommand.RaiseCanExecuteChanged();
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
        text.AppendLine(Since).AppendLine().AppendLine("Time\tState\tSeconds\tCause\tFirst\tDetails");
        foreach (var e in _report.Log)
            text.AppendLine(string.Join("\t", e.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), AppCopy.ModeName(e.Mode),
                e.Seconds?.ToString("0.0", CultureInfo.InvariantCulture) ?? "", AppCopy.ForWakeCause(e.Cause, e.Name), AppCopy.ForCardPart(e.First), e.Details ?? ""));
        return text.ToString();
    }
}
