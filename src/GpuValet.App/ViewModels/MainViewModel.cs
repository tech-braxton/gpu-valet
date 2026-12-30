using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using GpuValet.App.Copy;
using GpuValet.App.Protocol;
using GpuValet.App.SystemIntegration;
using GpuValet.Contracts;

namespace GpuValet.App.ViewModels;

public enum AppPage
{
    Overview,
    Trial,
    GpuUsers,
    Help,
}

public enum WindowCloseDecision
{
    CloseImmediately,
    HideToTray,
    WarnTrialRunsInService,
}

public enum ExitPromptKind
{
    None,
    ConfirmWhileParked,
    ConfirmWhileReplaced,
    ConfirmWhileTrialRunning,
    ConfirmWhileBusy,
}

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly IServiceClient _client;
    private readonly IScreenAwakeController _screenAwake;
    private readonly Action<Action> _dispatch;
    private readonly Func<DateTime> _utcNow;
    private readonly PowerAverageTracker _powerTracker = new();

    private AppPage _activePage = AppPage.Overview;
    private ServiceConnectionState _connectionState = ServiceConnectionState.Connecting;
    private Status? _status;
    private DateTime _statusReceivedAt;
    private Readiness? _lastReadiness;
    private int _readinessAsked, _readinessWaiting;
    private DateTime _readinessAnsweredAt;
    private CopyMessage? _alertBanner;
    private bool _isSendingCommand;
    private bool _hasReceivedInitialStatus;
    private bool _hasConnectedBefore;
    private DateTime? _disconnectedAtUtc;
    private ServiceState? _previousState;
    private bool? _previousTrialPassed;
    private string? _lastSeenOutcomeKey;
    private bool _disposed;

    public MainViewModel(
        IServiceClient client,
        IScreenAwakeController screenAwake,
        IProcessCloser processCloser,
        IExternalLauncher launcher,
        Action<Action>? dispatch = null,
        string appVersion = "0.1.0",
        Func<DateTime>? utcNow = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _screenAwake = screenAwake ?? throw new ArgumentNullException(nameof(screenAwake));
        _dispatch = dispatch ?? (action => action());
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        AppVersion = string.IsNullOrWhiteSpace(appVersion) ? "0.1.0" : appVersion;

        Blockers = new ObservableCollection<ReadinessItemViewModel>();
        Trial = new TrialWizardViewModel(
            _client,
            openGpuUsers: () => _ = OpenGpuUsersAsync(),
            openCompatibilityReport: () => ActivePage = AppPage.Help,
            closeWizard: () => ActivePage = AppPage.Overview);
        GpuUsers = new GpuUsersViewModel(_client, processCloser ?? throw new ArgumentNullException(nameof(processCloser)));
        Help = new HelpViewModel(_client, launcher ?? throw new ArgumentNullException(nameof(launcher)), appVersion);

        PrimaryActionCommand = new AsyncRelayCommand(ExecutePrimaryActionAsync, () => CanRunPrimaryAction);
        ParkCommand = new AsyncRelayCommand(ParkAsync, () => CanPark);
        BringBackCommand = new AsyncRelayCommand(BringBackAsync, () => CanBringBack);
        PauseForUpdateCommand = new AsyncRelayCommand(PauseForUpdateAsync, () => CanPauseForUpdate);
        CheckReadinessCommand = new AsyncRelayCommand(CheckReadinessAsync, () => CanCheckReadiness);
        OpenTrialCommand = new AsyncRelayCommand(OpenTrialAsync, () => CanOpenTrial);
        OpenGpuUsersCommand = new AsyncRelayCommand(OpenGpuUsersAsync, () => ShowGpuUsersAndReadinessActions && !IsMeasuringTrial);
        OpenHelpCommand = new RelayCommand(() => ActivePage = AppPage.Help);
        ShowOverviewCommand = new RelayCommand(() => ActivePage = AppPage.Overview);
        DismissAlertCommand = new RelayCommand(() => AlertBanner = null);

        _client.ConnectionStateChanged += OnClientConnectionStateChanged;
        _client.StatusReceived += OnClientStatusReceived;
    }

    public TrialWizardViewModel Trial { get; }
    public GpuUsersViewModel GpuUsers { get; }
    public HelpViewModel Help { get; }
    public ObservableCollection<ReadinessItemViewModel> Blockers { get; }
    public string AppVersion { get; }

    public AsyncRelayCommand PrimaryActionCommand { get; }
    public AsyncRelayCommand ParkCommand { get; }
    public AsyncRelayCommand BringBackCommand { get; }
    public AsyncRelayCommand PauseForUpdateCommand { get; }
    public AsyncRelayCommand CheckReadinessCommand { get; }
    public AsyncRelayCommand OpenTrialCommand { get; }
    public AsyncRelayCommand OpenGpuUsersCommand { get; }
    public RelayCommand OpenHelpCommand { get; }
    public RelayCommand ShowOverviewCommand { get; }
    public RelayCommand DismissAlertCommand { get; }

    public event Action? StateRefreshed;

    public AppPage ActivePage
    {
        get => _activePage;
        set
        {
            if (SetProperty(ref _activePage, value))
            {
                OnPropertyChanged(nameof(IsOverviewPage));
                OnPropertyChanged(nameof(IsTrialPage));
                OnPropertyChanged(nameof(IsGpuUsersPage));
                OnPropertyChanged(nameof(IsHelpPage));
            }
        }
    }

    public bool IsOverviewPage => ActivePage == AppPage.Overview;
    public bool IsTrialPage => ActivePage == AppPage.Trial;
    public bool IsGpuUsersPage => ActivePage == AppPage.GpuUsers;
    public bool IsHelpPage => ActivePage == AppPage.Help;

    public ServiceConnectionState ConnectionState => _connectionState;
    public bool IsConnected => _connectionState == ServiceConnectionState.Connected && _status != null;
    public Status? CurrentStatus => _status;

    public bool IsTrialActive => IsConnected && _status!.State == ServiceState.Trial;
    public bool IsMeasuringTrial => IsTrialActive && (_status!.Step == OperationStep.MeasuringNormal || _status.Step == OperationStep.MeasuringParked);
    public bool AreAnimationsAllowed => !IsMeasuringTrial;

    public CopyMessage StatusCopy => IsConnected
        ? AppCopy.ForState(_status!.State, _status.Parked, _status.TrialPassed, _status.PausedForUpdate, _status.UpdateFinished, _status.OriginalDriverMissing)
        : AppCopy.ForDisconnected(_connectionState == ServiceConnectionState.Connecting);

    public string StatusSentence => StatusCopy.Title;
    public string StatusDetail => StatusCopy.Detail;
    public string StatusNextStep => StatusCopy.NextStep;
    public StatusBadgeKind StatusBadge => StatusCopy.Badge;
    public string StatusBadgeLabel => AppCopy.BadgeLabel(StatusBadge, _status?.State ?? ServiceState.Normal, _status?.Parked ?? ParkedDetail.None, IsConnected);

    public string GpuDisplayName => IsConnected && !string.IsNullOrWhiteSpace(_status!.GpuName)
        ? _status.GpuName!
        : "NVIDIA GPU";

    public string OperationStepText => IsConnected && _status!.Operation != OperationKind.None
        ? AppCopy.ForOperationStep(_status.Operation, _status.Step)
        : string.Empty;

    public string OperationTimeLeftText => IsConnected ? AppCopy.FormatSecondsLeft(SecondsLeftNow()) : string.Empty;

    /// <summary>The service sends an estimate with each step only, and a step can take minutes.</summary>
    private int? SecondsLeftNow()
    {
        if (_status?.SecondsLeft == null) return null;
        var left = _status.SecondsLeft.Value - (_utcNow() - _statusReceivedAt).TotalSeconds;
        // In tens, as nothing more exact is known. It never says that nothing is left while something still runs.
        return left > 20 ? (int)Math.Ceiling(left / 10) * 10 : (int)Math.Max(5, left);
    }

    /// <summary>Called now and then while something runs.</summary>
    public void RefreshTimeLeft()
    {
        OnPropertyChanged(nameof(OperationTimeLeftText));
        if (IsTrialActive) Trial.TimeLeftText = OperationTimeLeftText;
    }

    public bool HasActiveOperation => IsConnected && _status!.Operation != OperationKind.None;

    public string BatteryNowText
    {
        get
        {
            if (!IsConnected) return "--";
            if (IsMeasuringTrial) return "Paused";      // the last value is from before the trial
            if (_status!.OnCharger == true) return "On charger";
            if (_powerTracker.CurrentWatts != null)
            {
                return string.Format(CultureInfo.InvariantCulture, "{0:0.0} W", _powerTracker.CurrentWatts.Value);
            }
            return "Unavailable";
        }
    }

    public string BatteryAverageText
    {
        get
        {
            if (!IsConnected) return "--";
            if (IsMeasuringTrial) return "Paused";
            if (_status!.OnCharger == true) return "Unplug to measure";
            if (_powerTracker.AverageWatts != null)
            {
                return string.Format(CultureInfo.InvariantCulture, "{0:0.0} W", _powerTracker.AverageWatts.Value);
            }
            return "Gathering...";
        }
    }

    public string BatteryChargeText
    {
        get
        {
            if (!IsConnected || _status!.BatteryPercent == null) return string.Empty;
            return _status.OnCharger switch
            {
                true => $"{_status.BatteryPercent.Value}% (plugged in)",
                false => $"{_status.BatteryPercent.Value}% (on battery)",
                null => $"{_status.BatteryPercent.Value}%",
            };
        }
    }

    public bool ShowUpdateFinishedBanner => IsConnected && _status!.State == ServiceState.Normal && _status.UpdateFinished && _status.TrialPassed;
    public bool ShowPausedForUpdateBanner => IsConnected && _status!.State == ServiceState.Normal && _status.PausedForUpdate && !_status.UpdateFinished;
    public bool ShowReplacedSecondaryActions => IsConnected && _status!.State == ServiceState.Replaced;

    /// <summary>Hidden while parked because neither checking readiness nor closing GPU apps has any use there.</summary>
    public bool ShowGpuUsersAndReadinessActions => IsConnected && _status!.State != ServiceState.Parked;

    /// <summary>Only shown in Normal state so stale blockers never linger while parked or switching.</summary>
    public bool HasBlockers => IsConnected && _status!.State == ServiceState.Normal && Blockers.Count > 0;

    public CopyMessage? AlertBanner
    {
        get => _alertBanner;
        private set
        {
            if (SetProperty(ref _alertBanner, value))
            {
                OnPropertyChanged(nameof(HasAlertBanner));
            }
        }
    }

    public bool HasAlertBanner => AlertBanner != null && !string.IsNullOrEmpty(AlertBanner.Title);

    public bool CanPark => IsConnected && !_isSendingCommand && _status!.TrialPassed &&
                           (_status.State == ServiceState.Normal || _status.State == ServiceState.Replaced);

    public bool CanBringBack => IsConnected && !_isSendingCommand &&
                                (_status!.State == ServiceState.Parked || _status.State == ServiceState.Replaced || _status.State == ServiceState.NeedsAttention);

    public bool CanPauseForUpdate => IsConnected && !_isSendingCommand &&
                                     (_status!.State == ServiceState.Normal || _status.State == ServiceState.Parked || _status.State == ServiceState.Replaced) &&
                                     !(_status.State == ServiceState.Normal && _status.PausedForUpdate);

    public bool CanOpenTrial => IsConnected && !_isSendingCommand &&
                                (_status!.State == ServiceState.Normal || _status.State == ServiceState.Trial);

    public bool CanCheckReadiness => ShowGpuUsersAndReadinessActions && !_isSendingCommand &&
                                     _status!.State != ServiceState.Trial &&
                                     _status.State != ServiceState.Parking &&
                                     _status.State != ServiceState.BringingBack;

    public string PrimaryActionLabel
    {
        get
        {
            if (!IsConnected) return "Reconnecting...";
            return _status!.State switch
            {
                ServiceState.Normal when !_status.TrialPassed => "Start 8-minute trial",
                ServiceState.Normal => "Park GPU",
                ServiceState.Parked => "Bring back GPU",
                ServiceState.Replaced => "Park GPU again",
                ServiceState.NeedsAttention => "Bring back GPU",
                ServiceState.Trial => "View trial progress",
                ServiceState.Parking => "Parking GPU...",
                ServiceState.BringingBack => "Bringing GPU back...",
                ServiceState.RestartNeeded => "Restart Windows required",
                _ => "Park GPU",
            };
        }
    }

    public bool CanRunPrimaryAction
    {
        get
        {
            if (!IsConnected || _isSendingCommand) return false;
            return _status!.State switch
            {
                ServiceState.Normal => true,
                ServiceState.Parked => true,
                ServiceState.Replaced => _status.TrialPassed,
                ServiceState.NeedsAttention => true,
                ServiceState.Trial => true,
                _ => false,
            };
        }
    }

    public string TrayTooltip
    {
        get
        {
            var text = IsConnected
                ? $"GPU Valet - {StatusBadgeLabel}"
                : "GPU Valet - Disconnected";
            return text.Length <= 63 ? text : text.Substring(0, 63);
        }
    }

    public void Start()
    {
        _client.Start();
    }

    public WindowCloseDecision EvaluateWindowClose(bool forcedByExitSignal, bool hasTrayIcon)
    {
        if (forcedByExitSignal)
        {
            return WindowCloseDecision.CloseImmediately;
        }

        if (IsTrialActive)
        {
            return hasTrayIcon ? WindowCloseDecision.HideToTray : WindowCloseDecision.WarnTrialRunsInService;
        }

        return hasTrayIcon ? WindowCloseDecision.HideToTray : WindowCloseDecision.CloseImmediately;
    }

    public ExitPromptKind EvaluateUserExitPrompt(bool forcedByExitSignal)
    {
        if (forcedByExitSignal || !IsConnected) return ExitPromptKind.None;

        return _status!.State switch
        {
            ServiceState.Parked => ExitPromptKind.ConfirmWhileParked,
            ServiceState.Replaced => ExitPromptKind.ConfirmWhileReplaced,
            ServiceState.Trial => ExitPromptKind.ConfirmWhileTrialRunning,
            ServiceState.Parking or ServiceState.BringingBack => ExitPromptKind.ConfirmWhileBusy,
            _ => ExitPromptKind.None,
        };
    }

    public string GetExitPromptMessage(ExitPromptKind kind) => kind switch
    {
        ExitPromptKind.ConfirmWhileParked =>
            "Exiting GPU Valet does not change your GPU. Your NVIDIA GPU will stay parked until you open GPU Valet again and bring it back.\n\nExit GPU Valet anyway?",
        ExitPromptKind.ConfirmWhileReplaced =>
            "Exiting GPU Valet does not change your GPU. Something replaced the parked driver, so your GPU may be using power until you open GPU Valet again to park it or bring it back.\n\nExit GPU Valet anyway?",
        ExitPromptKind.ConfirmWhileTrialRunning =>
            "The 8-minute trial runs in the background service, so exiting this window will not stop it. The service will still bring your GPU back when it finishes.\n\nKeep the window open (or hidden in the tray) to keep the screen awake while measuring. Exit anyway?",
        ExitPromptKind.ConfirmWhileBusy =>
            "A GPU switch is currently running in the background service. Exiting the window will not stop it.\n\nExit GPU Valet anyway?",
        _ => string.Empty,
    };

    public async Task ExecutePrimaryActionAsync()
    {
        if (!IsConnected) return;
        switch (_status!.State)
        {
            case ServiceState.Normal when !_status.TrialPassed:
                await OpenTrialAsync();
                break;
            case ServiceState.Normal:
            case ServiceState.Replaced:
                await ParkAsync();
                break;
            case ServiceState.Parked:
            case ServiceState.NeedsAttention:
                await BringBackAsync();
                break;
            case ServiceState.Trial:
                ActivePage = AppPage.Trial;
                break;
        }
    }

    public async Task ParkAsync()
    {
        if (!CanPark || _status == null || !_status.TrialPassed) return;
        await StartOperationAsync("Parking", () => _client.ParkAsync());
    }

    private async Task StartOperationAsync(string name, Func<Task<Refusal>> send)
    {
        _isSendingCommand = true;
        AlertBanner = null;
        RaiseAllStateChanged();
        try
        {
            await AskAsync(name, async () => await HandleOperationRefusalAsync(await send()));
        }
        finally
        {
            _isSendingCommand = false;
            RaiseAllStateChanged();
        }
    }

    /// <summary>Whatever goes wrong between the app and the service is shown, and nothing fails silently.</summary>
    private async Task AskAsync(string name, Func<Task> ask)
    {
        try
        {
            await ask();
        }
        catch (TimeoutException)
        {
            // The connection and the status are still good.
            AlertBanner = AppCopy.ForCommandTimeout(name);
        }
        catch (ProtocolException e)
        {
            AlertBanner = AppCopy.ForRefusal(e.Refusal);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            ApplyDisconnected(ServiceConnectionState.Disconnected);
        }
    }

    /// <summary>Something that was started in the tray did not work, and nobody may be looking at the window.</summary>
    public event Action? TrayActionFailed;
    private bool _trayWaits;
    private DateTime? _trayFinishedBefore;

    public Task ParkFromTrayAsync() => FromTrayAsync(CanPark, ParkAsync);
    public Task BringBackFromTrayAsync() => FromTrayAsync(CanBringBack, BringBackAsync);

    private async Task FromTrayAsync(bool allowed, Func<Task> action)
    {
        if (!allowed)
        {
            TrayActionFailed?.Invoke();
            return;
        }
        (_trayWaits, _trayFinishedBefore) = (true, _status?.LastFinished);
        await action();
        LookAfterTrayAction();
    }

    /// <summary>After the answer, and after each status: a command that was accepted can still fail later.</summary>
    private void LookAfterTrayAction()
    {
        if (!_trayWaits || _isSendingCommand) return;
        var ended = _status == null || _status.Operation == OperationKind.None && _status.LastFinished != _trayFinishedBefore;
        if (!ended && !HasAlertBanner) return;
        _trayWaits = false;
        if (HasAlertBanner || _status == null || _status.State is ServiceState.RestartNeeded or ServiceState.NeedsAttention) TrayActionFailed?.Invoke();
    }

    public async Task BringBackAsync()
    {
        if (!CanBringBack) return;
        await StartOperationAsync("Bringing back the GPU", () => _client.BringBackAsync());
    }

    public async Task PauseForUpdateAsync()
    {
        if (!CanPauseForUpdate) return;
        await StartOperationAsync("Pausing for NVIDIA update", () => _client.PauseForUpdateAsync());
    }

    public async Task CheckReadinessAsync()
    {
        if (!CanCheckReadiness) return;
        await AskAsync("Checking readiness", async () =>
        {
            var (isNewest, refusal, readiness) = await AskReadinessAsync();
            if (!isNewest) return;
            if (refusal != Refusal.None)
            {
                AlertBanner = AppCopy.ForRefusal(refusal);
            }
            else if (readiness != null)
            {
                ApplyReadiness(readiness);
            }
        });
    }

    /// <summary>An answer can take seconds, and the GPU can be parked and back by then. So only the one to the newest question counts.</summary>
    private async Task<(bool IsNewest, Refusal Refusal, Readiness? Value)> AskReadinessAsync()
    {
        var asked = ++_readinessAsked;
        _readinessWaiting++;
        try
        {
            var (refusal, readiness) = await _client.GetReadinessAsync();
            return (asked == _readinessAsked, refusal, readiness);
        }
        finally
        {
            _readinessWaiting--;
            _readinessAnsweredAt = _utcNow();
        }
    }

    /// <summary>What the service last said is in the way can be over: the battery is charged, an app has ended. Seconds between two looks.</summary>
    public const int LookAgainSeconds = 10;

    /// <summary>
    /// Asks again without a word, if something is shown that blocks. Called now and then while the window can be seen, and when the user
    /// comes back to it: then also if nothing was in the way. A sleeping GPU is not woken by this.
    /// </summary>
    public async Task LookAgainAsync(bool userCameBack = false)
    {
        if (!CanCheckReadiness || _status!.State != ServiceState.Normal || _readinessWaiting > 0 || ActivePage is not (AppPage.Overview or AppPage.Trial)) return;
        if (!userCameBack && Blockers.All(b => b.Item.Severity == Severity.Notice)) return;
        // A little less, as timers are not exact.
        if ((_utcNow() - _readinessAnsweredAt).TotalSeconds is >= 0 and < LookAgainSeconds - 1) return;
        try
        {
            var (isNewest, refusal, readiness) = await AskReadinessAsync();
            if (isNewest && refusal == Refusal.None && readiness != null && !_disposed) ApplyReadiness(readiness);
        }
        catch (Exception e) when (e is TimeoutException or ProtocolException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Nobody asked for this. What is shown stays, and the connection reports its own end.
        }
    }

    public async Task OpenTrialAsync()
    {
        if (!CanOpenTrial) return;
        Trial.BeginFromScratch();
        ActivePage = AppPage.Trial;
        if (_status!.State == ServiceState.Normal)
        {
            await Trial.RefreshReadinessAsync();
        }
    }

    public async Task OpenGpuUsersAsync()
    {
        if (!ShowGpuUsersAndReadinessActions || IsMeasuringTrial) return;
        ActivePage = AppPage.GpuUsers;
        await GpuUsers.RefreshAsync();
    }

    public void ApplyReadiness(Readiness readiness)
    {
        _lastReadiness = readiness;
        ReadinessItemViewModel.Show(Blockers, _status == null || _status.State == ServiceState.Normal ? readiness.Items : Array.Empty<ReadinessItem>());

        Trial.ApplyReadiness(readiness);
        Help.UpdateCompatibilityPreview(_status, _lastReadiness);
        OnPropertyChanged(nameof(HasBlockers));
    }

    public void ApplyStatusDirect(Status status)
    {
        ApplyStatus(status);
    }

    public void ApplyDisconnectedDirect(ServiceConnectionState state = ServiceConnectionState.Disconnected)
    {
        ApplyDisconnected(state);
    }

    private async Task HandleOperationRefusalAsync(Refusal refusal)
    {
        if (refusal == Refusal.None) return;
        AlertBanner = AppCopy.ForRefusal(refusal);

        if (refusal == Refusal.NotReady && CanCheckReadiness)
        {
            await CheckReadinessAsync();
        }
        else if (refusal == Refusal.GpuInUse && ShowGpuUsersAndReadinessActions)
        {
            await OpenGpuUsersAsync();
        }
    }

    private void OnClientConnectionStateChanged(ServiceConnectionState state)
    {
        _dispatch(() =>
        {
            if (_disposed) return;
            if (state != ServiceConnectionState.Connected)
            {
                ApplyDisconnected(state);
            }
            else
            {
                _connectionState = ServiceConnectionState.Connected;
                Trial.ApplyConnectionState(state);
                GpuUsers.ApplyConnectionState(state);
                Help.ApplyConnectionState(state);
                RaiseAllStateChanged();
            }
        });
    }

    private void OnClientStatusReceived(Status status)
    {
        _dispatch(() =>
        {
            if (_disposed) return;
            ApplyStatus(status);
        });
    }

    private void ApplyDisconnected(ServiceConnectionState state)
    {
        _connectionState = state;
        _status = null;
        _hasReceivedInitialStatus = false;
        if (_hasConnectedBefore && !_disconnectedAtUtc.HasValue)
        {
            _disconnectedAtUtc = _utcNow().ToUniversalTime();
        }
        _previousState = null;
        _previousTrialPassed = null;
        _powerTracker.Reset();
        Blockers.Clear();
        _screenAwake.SetKeepScreenOn(false);

        Trial.ApplyConnectionState(state);
        GpuUsers.ApplyConnectionState(state);
        Help.ApplyConnectionState(state);
        RaiseAllStateChanged();
        LookAfterTrayAction();
    }

    private void ApplyStatus(Status status)
    {
        var isFirstStatus = !_hasReceivedInitialStatus;
        var disconnectedAtUtc = _disconnectedAtUtc;
        var prevState = _previousState;
        var prevTrialPassed = _previousTrialPassed;

        _connectionState = ServiceConnectionState.Connected;
        _status = status;
        _statusReceivedAt = _utcNow();
        _hasReceivedInitialStatus = true;
        _hasConnectedBefore = true;
        _disconnectedAtUtc = null;
        _previousState = status.State;
        _previousTrialPassed = status.TrialPassed;

        _powerTracker.Update(status);
        _screenAwake.SetKeepScreenOn(status.State == ServiceState.Trial);

        // Clear stale blockers whenever not in Normal state, and leave GpuUsers tab if GPU became parked.
        if (status.State != ServiceState.Normal)
        {
            Blockers.Clear();
            if (status.State == ServiceState.Parked && ActivePage == AppPage.GpuUsers)
            {
                ActivePage = AppPage.Overview;
            }
        }

        // Show each non-Succeeded LastOutcome once. On initial startup, hide older failures.
        // On reconnect after the service restarted while the app was open, show an operation that finished
        // at or after the moment the connection was lost once.
        var outcomeKey = BuildOutcomeKey(status);
        if (isFirstStatus)
        {
            var finishedAfterDisconnect = disconnectedAtUtc.HasValue &&
                status.LastFinished.HasValue &&
                status.LastFinished.Value.ToUniversalTime() >= disconnectedAtUtc.Value;

            if (finishedAfterDisconnect &&
                outcomeKey != null &&
                !string.Equals(outcomeKey, _lastSeenOutcomeKey, StringComparison.Ordinal))
            {
                _lastSeenOutcomeKey = outcomeKey;
                TryShowOutcomeAlert(status);
            }
            else
            {
                _lastSeenOutcomeKey = outcomeKey;
            }
        }
        else if (outcomeKey != null && !string.Equals(outcomeKey, _lastSeenOutcomeKey, StringComparison.Ordinal))
        {
            _lastSeenOutcomeKey = outcomeKey;
            TryShowOutcomeAlert(status);
        }

        Trial.ApplyConnectionState(ServiceConnectionState.Connected);
        Trial.ApplyStatus(status);
        RefreshTimeLeft();
        GpuUsers.ApplyConnectionState(ServiceConnectionState.Connected);
        Help.ApplyConnectionState(ServiceConnectionState.Connected);
        Help.UpdateCompatibilityPreview(_status, _lastReadiness);

        RaiseAllStateChanged();
        LookAfterTrayAction();

        // Reload readiness on initial Normal status, on every return to Normal, and whenever TrialPassed changes.
        if (status.State == ServiceState.Normal &&
            (isFirstStatus || prevState != ServiceState.Normal || prevTrialPassed != status.TrialPassed))
        {
            _ = CheckReadinessAsync();
        }
    }

    private void TryShowOutcomeAlert(Status status)
    {
        var alreadyShownInStatusCard =
            (status.State == ServiceState.RestartNeeded && (status.LastOutcome == Outcome.RestartNeeded || status.LastRefusal == Refusal.RestartNeeded)) ||
            (status.State == ServiceState.NeedsAttention && status.LastOutcome == Outcome.Failed);

        if (!alreadyShownInStatusCard && status.Operation == OperationKind.None && status.State != ServiceState.Trial)
        {
            var outcomeBanner = AppCopy.ForLastOutcome(status.LastOperation, status.LastOutcome, status.LastRefusal);
            if (outcomeBanner != null)
            {
                AlertBanner = outcomeBanner;
            }
        }
    }

    private static string? BuildOutcomeKey(Status status)
    {
        if (status.LastOutcome == Outcome.None || status.LastOutcome == Outcome.Succeeded) return null;
        var finished = status.LastFinished?.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture) ?? "none";
        return $"{status.LastOperation}|{status.LastOutcome}|{status.LastRefusal}|{finished}";
    }

    private void RaiseAllStateChanged()
    {
        OnPropertyChanged(nameof(ConnectionState));
        OnPropertyChanged(nameof(IsConnected));
        OnPropertyChanged(nameof(CurrentStatus));
        OnPropertyChanged(nameof(IsTrialActive));
        OnPropertyChanged(nameof(IsMeasuringTrial));
        OnPropertyChanged(nameof(AreAnimationsAllowed));
        OnPropertyChanged(nameof(StatusCopy));
        OnPropertyChanged(nameof(StatusSentence));
        OnPropertyChanged(nameof(StatusDetail));
        OnPropertyChanged(nameof(StatusNextStep));
        OnPropertyChanged(nameof(StatusBadge));
        OnPropertyChanged(nameof(StatusBadgeLabel));
        OnPropertyChanged(nameof(GpuDisplayName));
        OnPropertyChanged(nameof(OperationStepText));
        OnPropertyChanged(nameof(OperationTimeLeftText));
        OnPropertyChanged(nameof(HasActiveOperation));
        OnPropertyChanged(nameof(BatteryNowText));
        OnPropertyChanged(nameof(BatteryAverageText));
        OnPropertyChanged(nameof(BatteryChargeText));
        OnPropertyChanged(nameof(ShowUpdateFinishedBanner));
        OnPropertyChanged(nameof(ShowPausedForUpdateBanner));
        OnPropertyChanged(nameof(ShowReplacedSecondaryActions));
        OnPropertyChanged(nameof(ShowGpuUsersAndReadinessActions));
        OnPropertyChanged(nameof(HasBlockers));
        OnPropertyChanged(nameof(CanPark));
        OnPropertyChanged(nameof(CanBringBack));
        OnPropertyChanged(nameof(CanPauseForUpdate));
        OnPropertyChanged(nameof(CanOpenTrial));
        OnPropertyChanged(nameof(CanCheckReadiness));
        OnPropertyChanged(nameof(PrimaryActionLabel));
        OnPropertyChanged(nameof(CanRunPrimaryAction));
        OnPropertyChanged(nameof(TrayTooltip));

        PrimaryActionCommand.RaiseCanExecuteChanged();
        ParkCommand.RaiseCanExecuteChanged();
        BringBackCommand.RaiseCanExecuteChanged();
        PauseForUpdateCommand.RaiseCanExecuteChanged();
        CheckReadinessCommand.RaiseCanExecuteChanged();
        OpenTrialCommand.RaiseCanExecuteChanged();
        OpenGpuUsersCommand.RaiseCanExecuteChanged();

        StateRefreshed?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _client.ConnectionStateChanged -= OnClientConnectionStateChanged;
        _client.StatusReceived -= OnClientStatusReceived;
        _screenAwake.SetKeepScreenOn(false);
    }
}
