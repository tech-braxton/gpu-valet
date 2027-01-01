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
    Wakes,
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

/// <summary>Something that the user should hear about even if nobody looks at the window.</summary>
public sealed class AppNotice
{
    public AppNotice(CopyMessage message, AppPage page) => (Message, Page) = (message, page);
    public CopyMessage Message { get; }
    /// <summary>Where the window tells more about it.</summary>
    public AppPage Page { get; }
}

public sealed class MainViewModel : ObservableObject, IDisposable
{
    public const string DriverPageUrl = "https://www.nvidia.com/en-us/drivers/";

    private readonly IServiceClient _client;
    private readonly IScreenAwakeController _screenAwake;
    private readonly IExternalLauncher _launcher;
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
    private Refusal _alertRefusal;
    private bool _alertCauseSeen;
    private ServiceState? _noticedState;
    private readonly Func<string, bool> _confirm;
    private DateTime _notConnectedSince;
    private bool _saidLate;
    private int _checksRunning;
    private DateTime? _checkedAt;
    private bool _isUpdateHelpOpen, _areDetailsOpen;
    private bool _isSendingCommand;
    private bool _hasReceivedInitialStatus;
    private bool _hasConnectedBefore;
    private DateTime? _disconnectedAtUtc;
    private ServiceState? _previousState;
    private bool? _previousTrialPassed;
    private bool? _previousTracksWakes;
    private string? _lastSeenOutcomeKey;
    private bool _disposed;

    public MainViewModel(
        IServiceClient client,
        IScreenAwakeController screenAwake,
        IProcessCloser processCloser,
        IExternalLauncher launcher,
        Action<Action>? dispatch = null,
        string appVersion = "0.1.0",
        Func<DateTime>? utcNow = null,
        Func<string, bool>? confirm = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _screenAwake = screenAwake ?? throw new ArgumentNullException(nameof(screenAwake));
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _dispatch = dispatch ?? (action => action());
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _notConnectedSince = _utcNow();
        _confirm = confirm ?? (_ => false);
        AppVersion = string.IsNullOrWhiteSpace(appVersion) ? "0.1.0" : appVersion;

        Blockers = new ObservableCollection<ReadinessItemViewModel>();
        OtherItems = new ObservableCollection<ReadinessItemViewModel>();
        Trial = new TrialWizardViewModel(
            _client,
            openGpuUsers: () => _ = OpenGpuUsersAsync(),
            openCompatibilityReport: () =>
            {
                ActivePage = AppPage.Help;
                Help!.AskToShowReport();
            },
            closeWizard: () => ActivePage = AppPage.Overview,
            park: () => _ = ParkFromOtherPageAsync());
        GpuUsers = new GpuUsersViewModel(_client, processCloser ?? throw new ArgumentNullException(nameof(processCloser)),
            goOn: () => _status is { State: ServiceState.Normal, TrialPassed: false } ? OpenTrialSetupAsync() : ParkFromOtherPageAsync());
        GpuUsers.UsersChanged += OnGpuUsersChanged;
        Help = new HelpViewModel(_client, _launcher, appVersion);
        Wakes = new WakesViewModel(_client, _confirm, _utcNow);

        PrimaryActionCommand = new AsyncRelayCommand(ExecutePrimaryActionAsync, () => CanRunPrimaryAction);
        ParkCommand = new AsyncRelayCommand(ParkAsync, () => CanPark);
        BringBackCommand = new AsyncRelayCommand(BringBackAsync, () => CanBringBack);
        PauseForUpdateCommand = new AsyncRelayCommand(PauseForUpdateAsync, () => CanPauseForUpdate);
        CheckReadinessCommand = new AsyncRelayCommand(CheckReadinessAsync, () => CanCheckReadiness);
        OpenTrialCommand = new AsyncRelayCommand(OpenTrialAsync, () => CanOpenTrial);
        OpenGpuUsersCommand = new AsyncRelayCommand(OpenGpuUsersAsync, () => ShowGpuUsersAndReadinessActions && !IsCheckingParkedGpu);
        OpenWakesCommand = new AsyncRelayCommand(OpenWakesAsync, () => IsConnected);
        OpenHelpCommand = new RelayCommand(() => ActivePage = AppPage.Help);
        ShowOverviewCommand = new RelayCommand(() => ActivePage = AppPage.Overview);
        DismissAlertCommand = new RelayCommand(() => ShowAlert(null));
        OpenDriverPageCommand = new RelayCommand(OpenDriverPage);
        RestartWindowsCommand = new RelayCommand(RestartWindows);
        BringBackFromHelpCommand = new AsyncRelayCommand(() =>
        {
            ActivePage = AppPage.Overview;      // it shows how it goes
            return BringBackAsync();
        }, () => CanBringBack);
        ToggleUpdateHelpCommand = new RelayCommand(() =>
        {
            _isUpdateHelpOpen = !IsUpdateHelpOpen;
            OnPropertyChanged(nameof(IsUpdateHelpOpen));
        });
        ToggleDetailsCommand = new RelayCommand(() =>
        {
            _areDetailsOpen = !_areDetailsOpen;
            UpdateDetails();
        });

        _client.ConnectionStateChanged += OnClientConnectionStateChanged;
        _client.StatusReceived += OnClientStatusReceived;
    }

    public TrialWizardViewModel Trial { get; }
    public GpuUsersViewModel GpuUsers { get; }
    public HelpViewModel Help { get; }
    public WakesViewModel Wakes { get; }
    /// <summary>All that the readiness check found.</summary>
    public ObservableCollection<ReadinessItemViewModel> Blockers { get; }
    /// <summary>The same, without what is said beside the main button already.</summary>
    public ObservableCollection<ReadinessItemViewModel> OtherItems { get; }
    public string AppVersion { get; }

    public AsyncRelayCommand PrimaryActionCommand { get; }
    public AsyncRelayCommand ParkCommand { get; }
    public AsyncRelayCommand BringBackCommand { get; }
    public AsyncRelayCommand PauseForUpdateCommand { get; }
    public AsyncRelayCommand CheckReadinessCommand { get; }
    public AsyncRelayCommand OpenTrialCommand { get; }
    public AsyncRelayCommand OpenGpuUsersCommand { get; }
    public AsyncRelayCommand OpenWakesCommand { get; }
    public RelayCommand OpenHelpCommand { get; }
    public RelayCommand ShowOverviewCommand { get; }
    public RelayCommand DismissAlertCommand { get; }
    public RelayCommand OpenDriverPageCommand { get; }
    public RelayCommand RestartWindowsCommand { get; }
    public AsyncRelayCommand BringBackFromHelpCommand { get; }
    public RelayCommand ToggleUpdateHelpCommand { get; }
    public RelayCommand ToggleDetailsCommand { get; }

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
                OnPropertyChanged(nameof(IsWakesPage));
                OnPropertyChanged(nameof(IsHelpPage));
                OnPropertyChanged(nameof(ShowAlertBanner));
            }
        }
    }

    public bool IsOverviewPage => ActivePage == AppPage.Overview;
    public bool IsTrialPage => ActivePage == AppPage.Trial;
    public bool IsGpuUsersPage => ActivePage == AppPage.GpuUsers;
    public bool IsWakesPage => ActivePage == AppPage.Wakes;
    public bool IsHelpPage => ActivePage == AppPage.Help;

    public ServiceConnectionState ConnectionState => _connectionState;
    public bool IsConnected => _connectionState == ServiceConnectionState.Connected && _status != null;
    public Status? CurrentStatus => _status;
    public bool TracksWakes => IsConnected && _status!.TracksWakes;

    public bool IsTrialActive => IsConnected && _status!.State == ServiceState.Trial;
    public bool IsCheckingParkedGpu => IsTrialActive && (_status!.Step == OperationStep.WatchingSleep || _status.Step == OperationStep.CallingGpu);
    public bool AreAnimationsAllowed => !IsCheckingParkedGpu;

    public CopyMessage StatusCopy => IsConnected
        ? AppCopy.ForState(_status!.State, _status.Parked, _status.TrialPassed, _status.PausedForUpdate, _status.UpdateFinished, _status.OriginalDriverMissing)
        : AppCopy.ForDisconnected(_connectionState == ServiceConnectionState.Connecting, IsConnectionLate);

    /// <summary>A restart of the service takes seconds. After this long, waiting is no longer good advice.</summary>
    public const int LateAfterSeconds = 30;
    public bool IsConnectionLate => !IsConnected && (_utcNow() - _notConnectedSince).TotalSeconds >= LateAfterSeconds;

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

    /// <summary>Called now and then while something runs, or while there is no connection.</summary>
    public void RefreshTimeLeft()
    {
        OnPropertyChanged(nameof(OperationTimeLeftText));
        if (IsTrialActive) Trial.ShowTimeLeft(SecondsLeftNow(), OperationTimeLeftText);
        if (IsConnectionLate && !_saidLate)
        {
            _saidLate = true;
            RaiseAllStateChanged();
        }
    }

    public bool HasActiveOperation => IsConnected && _status!.Operation != OperationKind.None;

    public string BatteryNowText
    {
        get
        {
            if (!IsConnected) return "--";
            if (IsCheckingParkedGpu) return "Paused";      // the service reads the battery again after the trial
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
            if (IsCheckingParkedGpu) return "Paused";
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

    /// <summary>Bringing the GPU back may fail until the driver is installed again. After a replacement a working driver may be there already.</summary>
    public bool NeedsNvidiaDriver => IsConnected && _status!.OriginalDriverMissing &&
                                     _status.State is ServiceState.Parked or ServiceState.NeedsAttention or ServiceState.RestartNeeded;
    public bool ShowRestartAsSecondary => NeedsNvidiaDriver && _status!.State == ServiceState.RestartNeeded;
    public bool ShowRecoveryStepsAsSecondary => IsConnected && _status!.State == ServiceState.NeedsAttention && !NeedsNvidiaDriver;
    public bool ShowCheckReadiness => IsConnected && _status!.State == ServiceState.Normal;
    /// <summary>It is a tab too. Beside the main button only if that is what helps.</summary>
    public bool ShowAppsButton => FirstBlocker?.Item.Code == ReadinessCode.AppsUsingGpu;
    public bool ShowDriverPageAsSecondary => IsConnected && _status!.OriginalDriverMissing && _status.State == ServiceState.Replaced;
    public bool ShowBringBackAsSecondary => IsConnected && (_status!.State == ServiceState.Replaced || NeedsNvidiaDriver && _status.State != ServiceState.RestartNeeded);

    /// <summary>Hidden while parked because neither checking readiness nor closing GPU apps has any use there.</summary>
    public bool ShowGpuUsersAndReadinessActions => IsConnected && _status!.State != ServiceState.Parked;

    /// <summary>Only shown in Normal state so stale blockers never linger while parked or switching.</summary>
    public bool HasBlockers => IsConnected && _status!.State == ServiceState.Normal && Blockers.Count > 0;

    /// <summary>Stops what the main button is for: parking, or the trial as long as it has not passed.</summary>
    private bool IsInTheWay(ReadinessItemViewModel item) => _status!.TrialPassed
        ? item.Item.Severity == Severity.BlocksParking && item.Item.Code != ReadinessCode.TrialNeeded
        : item.IsBlockingTrial;

    /// <summary>Shown right above the main button, so that nobody has to press it to find out.</summary>
    public ReadinessItemViewModel? FirstBlocker => HasBlockers ? Blockers.FirstOrDefault(IsInTheWay) : null;
    public bool HasFirstBlocker => FirstBlocker != null;

    /// <summary>Says that a check runs, and what came out, also if that is nothing new.</summary>
    public string ReadinessNote
    {
        get
        {
            if (!ShowCheckReadiness) return string.Empty;
            if (_checksRunning > 0) return "Checking what is in the way...";
            if (_checkedAt == null) return string.Empty;
            return HasFirstBlocker ? "Not ready yet." : _status!.TrialPassed ? "Ready to park." : "Ready for the trial.";
        }
    }
    public string ReadinessTime => ReadinessNote.Length > 0 && _checksRunning == 0 && _checkedAt != null
        ? $"Checked at {_checkedAt.Value.ToLocalTime().ToString("t", CultureInfo.CurrentCulture)}."
        : string.Empty;

    /// <summary>Not before the first trial, when there is nothing to pause yet.</summary>
    public bool CanOfferUpdateHelp => IsConnected && _status!.TrialPassed && !ShowAppsButton && !NeedsNvidiaDriver &&
                                      (_status.State == ServiceState.Parked || _status.State == ServiceState.Normal && !_status.PausedForUpdate);
    public bool IsUpdateHelpOpen => _isUpdateHelpOpen && CanOfferUpdateHelp;
    public string PauseActionLabel => IsConnected && _status!.State == ServiceState.Parked ? "Bring back GPU and pause" : "Pause GPU Valet";

    public bool ShowSaveWorkFirst => IsConnected && !NeedsNvidiaDriver &&
        (_status!.State is ServiceState.Parked or ServiceState.Replaced or ServiceState.NeedsAttention || _status.State == ServiceState.Normal && _status.TrialPassed);

    public ObservableCollection<DetailLine> Details { get; } = new();
    public string DetailsLabel => _areDetailsOpen ? "Hide details" : "Show details";
    public bool AreDetailsOpen => _areDetailsOpen && IsConnected;

    private void UpdateDetails()
    {
        var lines = AreDetailsOpen ? StatusDetails.From(_status, _lastReadiness) : Array.Empty<DetailLine>();
        if (!lines.Select(l => (l.Label, l.Value)).SequenceEqual(Details.Select(l => (l.Label, l.Value))))
        {
            Details.Clear();
            foreach (var line in lines) Details.Add(line);
        }
        OnPropertyChanged(nameof(DetailsLabel));
        OnPropertyChanged(nameof(AreDetailsOpen));
    }
    public string FirstBlockerTitle => FirstBlocker is { } first ? $"In the way: {first.Title}" : string.Empty;
    private int MoreBlockers => HasFirstBlocker ? Blockers.Count(IsInTheWay) - 1 : 0;
    public string MoreBlockersText => MoreBlockers switch
    {
        0 => string.Empty,
        1 => "1 more thing is in the way. It is listed below.",
        var more => $"{more} more things are in the way. They are listed below.",
    };
    public bool HasOtherItems => OtherItems.Count > 0;
    public string OtherItemsHeading => MoreBlockers > 0 ? "Also in the way" : "Good to know";

    /// <summary>The state says itself that the trial comes first.</summary>
    private void UpdateOtherItems() => ReadinessItemViewModel.Show(OtherItems, HasBlockers
        ? Blockers.Where(b => b != FirstBlocker && b.Item.Code != ReadinessCode.TrialNeeded).Select(b => b.Item).ToList()
        : Array.Empty<ReadinessItem>());

    public CopyMessage? AlertBanner
    {
        get => _alertBanner;
        private set
        {
            if (SetProperty(ref _alertBanner, value))
            {
                OnPropertyChanged(nameof(HasAlertBanner));
                OnPropertyChanged(nameof(ShowAlertBanner));
            }
        }
    }

    public bool HasAlertBanner => AlertBanner != null && !string.IsNullOrEmpty(AlertBanner.Title);

    /// <summary>A refusal because of apps opens the list of them, so the reason has to be there too.</summary>
    public bool ShowAlertBanner => HasAlertBanner && (IsOverviewPage || IsGpuUsersPage && _alertRefusal == Refusal.GpuInUse);

    private void ShowAlert(CopyMessage? message, Refusal refusal = Refusal.None)
    {
        (_alertRefusal, _alertCauseSeen) = (refusal, false);
        AlertBanner = message;
    }

    private static bool IsCauseOf(Refusal refusal, ReadinessItem item) => refusal switch
    {
        Refusal.GpuInUse => item.Code == ReadinessCode.AppsUsingGpu,
        Refusal.DisplayAttached => item.Code == ReadinessCode.DisplayOnGpu,
        Refusal.OtherAppActive => item.Code == ReadinessCode.OtherAppActive,
        Refusal.NotReady => item.Severity == Severity.BlocksParking && item.Code != ReadinessCode.TrialNeeded,
        _ => false,
    };

    /// <summary>
    /// A refusal is over once its cause was seen and is gone. If a check never finds the cause, the alert stays: it is then the only
    /// one that says why nothing happened.
    /// </summary>
    private void NoteAlertCause(bool isThere)
    {
        if (isThere) _alertCauseSeen = true;
        else if (_alertCauseSeen) ShowAlert(null);
    }

    private void OnGpuUsersChanged()
    {
        if (_alertRefusal == Refusal.GpuInUse) NoteAlertCause(GpuUsers.HasAppsInTheWay);
        // What Overview says about them is older.
        if (!GpuUsers.HasAppsInTheWay && Blockers.Any(b => b.Item.Code == ReadinessCode.AppsUsingGpu)) _ = AskQuietlyAsync();
    }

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
            if (!IsConnected) return IsConnectionLate ? "Open recovery steps" : "Reconnecting...";
            if (NeedsNvidiaDriver) return "Get the NVIDIA driver";
            return _status!.State switch
            {
                ServiceState.Normal when !_status.TrialPassed => "Set up the trial",
                ServiceState.Normal => "Park GPU",
                ServiceState.Parked => "Bring back GPU",
                ServiceState.Replaced => "Park GPU again",
                ServiceState.NeedsAttention => "Bring back GPU",
                ServiceState.Trial => "View trial progress",
                ServiceState.Parking => "Parking GPU...",
                ServiceState.BringingBack => "Bringing GPU back...",
                ServiceState.RestartNeeded => "Restart Windows...",
                _ => "Park GPU",
            };
        }
    }

    public bool CanRunPrimaryAction
    {
        get
        {
            if (!IsConnected) return IsConnectionLate;
            if (_isSendingCommand) return false;
            if (NeedsNvidiaDriver) return true;
            return _status!.State switch
            {
                ServiceState.Normal => true,
                ServiceState.Parked => true,
                ServiceState.Replaced => _status.TrialPassed,
                ServiceState.NeedsAttention => true,
                ServiceState.Trial => true,
                ServiceState.RestartNeeded => true,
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
            "The trial runs in the background service, so exiting this window will not stop it. The service will still bring your GPU back when it finishes.\n\nKeep the window open (or hidden in the tray) to keep the screen awake until then. Exit anyway?",
        ExitPromptKind.ConfirmWhileBusy =>
            "A GPU switch is currently running in the background service. Exiting the window will not stop it.\n\nExit GPU Valet anyway?",
        _ => string.Empty,
    };

    public async Task ExecutePrimaryActionAsync()
    {
        if (!IsConnected)
        {
            if (IsConnectionLate) ActivePage = AppPage.Help;
            return;
        }
        if (NeedsNvidiaDriver)
        {
            OpenDriverPage();
            return;
        }
        switch (_status!.State)
        {
            case ServiceState.Normal when !_status.TrialPassed:
                await OpenTrialSetupAsync();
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
            case ServiceState.RestartNeeded:
                RestartWindows();
                break;
        }
    }

    /// <summary>In the browser. The app itself makes no connection.</summary>
    private void OpenDriverPage()
    {
        ShowAlert(null);
        try { _launcher.OpenUrl(DriverPageUrl); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            ShowAlert(AppCopy.ForPageThatDidNotOpen(e.Message, "Go to nvidia.com/drivers, or to the support page of your laptop maker."));
        }
    }

    /// <summary>Only after a clear yes, and without forcing apps to close: they can still ask about unsaved work.</summary>
    private void RestartWindows()
    {
        if (!_confirm(AppCopy.RestartQuestion)) return;
        ShowAlert(null);
        try { _launcher.RestartWindows(); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            ShowAlert(new CopyMessage("Windows did not restart.", e.Message, "Save your work and choose Restart in the Start menu.", StatusBadgeKind.Warning));
        }
    }

    private async Task ParkFromOtherPageAsync()
    {
        ActivePage = AppPage.Overview;      // it shows how it goes
        await ParkAsync();
    }

    public async Task ParkAsync()
    {
        if (!CanPark || _status == null || !_status.TrialPassed) return;
        await StartOperationAsync("Parking", () => _client.ParkAsync());
    }

    private async Task StartOperationAsync(string name, Func<Task<Refusal>> send)
    {
        _isSendingCommand = true;
        ShowAlert(null);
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
            ShowAlert(AppCopy.ForCommandTimeout(name));
        }
        catch (ProtocolException e)
        {
            ShowAlert(AppCopy.ForRefusal(e.Refusal));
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
        _isUpdateHelpOpen = false;
        await StartOperationAsync("Pausing for NVIDIA update", () => _client.PauseForUpdateAsync());
    }

    public async Task CheckReadinessAsync()
    {
        if (!CanCheckReadiness) return;
        _checksRunning++;
        _checkedAt = null;
        RaiseReadinessNote();
        try
        {
            await AskAsync("Checking readiness", async () =>
            {
                var (isNewest, refusal, readiness) = await AskReadinessAsync();
                if (!isNewest) return;
                if (refusal != Refusal.None)
                {
                    ShowAlert(AppCopy.ForRefusal(refusal));
                }
                else if (readiness != null)
                {
                    ApplyReadiness(readiness);
                }
            });
        }
        finally
        {
            _checksRunning--;
            RaiseReadinessNote();
        }
    }

    private void RaiseReadinessNote()
    {
        OnPropertyChanged(nameof(ReadinessNote));
        OnPropertyChanged(nameof(ReadinessTime));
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

    /// <summary>What the service last said is in the way can be over: Task Manager was closed, an app has ended. Seconds between two looks.</summary>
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
        await AskQuietlyAsync();
    }

    private async Task AskQuietlyAsync()
    {
        if (!IsConnected || _status!.State != ServiceState.Normal) return;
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

    /// <summary>The tab: shows the last result, if there is one.</summary>
    public async Task OpenTrialAsync()
    {
        if (!CanOpenTrial) return;
        if (Trial.ShowLastResult())
        {
            ActivePage = AppPage.Trial;
            return;
        }
        await OpenTrialSetupAsync();
    }

    public async Task OpenTrialSetupAsync()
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
        if (!ShowGpuUsersAndReadinessActions || IsCheckingParkedGpu) return;
        ActivePage = AppPage.GpuUsers;
        await GpuUsers.RefreshAsync();
    }

    public async Task OpenWakesAsync()
    {
        ActivePage = AppPage.Wakes;
        await Wakes.RefreshAsync();
    }

    /// <summary>Called now and then while the window can be seen.</summary>
    public Task LookAtWakesAsync() => IsWakesPage ? Wakes.RefreshAsync() : Task.CompletedTask;

    public void ApplyReadiness(Readiness readiness)
    {
        _lastReadiness = readiness;
        _checkedAt = _utcNow();
        ReadinessItemViewModel.Show(Blockers, _status == null || _status.State == ServiceState.Normal ? readiness.Items : Array.Empty<ReadinessItem>());

        Trial.ApplyReadiness(readiness);
        Help.UpdateCompatibilityPreview(_status, _lastReadiness);
        // Without an answer about the apps, nobody knows if they are gone.
        if (_alertRefusal != Refusal.GpuInUse || readiness.Items.All(i => i.Code != ReadinessCode.GpuUsersUnknown))
            NoteAlertCause(readiness.Items.Any(i => IsCauseOf(_alertRefusal, i)));
        RaiseBlockersChanged();
    }

    private void RaiseBlockersChanged()
    {
        UpdateOtherItems();
        OnPropertyChanged(nameof(HasBlockers));
        OnPropertyChanged(nameof(FirstBlocker));
        OnPropertyChanged(nameof(HasFirstBlocker));
        OnPropertyChanged(nameof(FirstBlockerTitle));
        OnPropertyChanged(nameof(MoreBlockersText));
        OnPropertyChanged(nameof(HasOtherItems));
        OnPropertyChanged(nameof(OtherItemsHeading));
        OnPropertyChanged(nameof(ShowAppsButton));
        OnPropertyChanged(nameof(CanOfferUpdateHelp));
        OnPropertyChanged(nameof(IsUpdateHelpOpen));
        RaiseReadinessNote();
        UpdateDetails();
    }

    public void ApplyStatusDirect(Status status)
    {
        ApplyStatus(status);
    }

    public void ApplyDisconnectedDirect(ServiceConnectionState state = ServiceConnectionState.Disconnected)
    {
        ApplyDisconnected(state);
    }

    public void MakeConnectionLateForPreview()
    {
        _notConnectedSince = _utcNow().AddSeconds(-LateAfterSeconds);
        RefreshTimeLeft();
    }

    private async Task HandleOperationRefusalAsync(Refusal refusal)
    {
        if (refusal == Refusal.None) return;
        ShowAlert(AppCopy.ForRefusal(refusal), refusal);

        if (refusal is Refusal.NotReady or Refusal.DisplayAttached or Refusal.OtherAppActive)
        {
            // Names it beside the button. Not waited for: an answer can take seconds, and the buttons are off until then.
            _ = AskQuietlyAsync();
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
                Wakes.ApplyConnectionState(state);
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
        _checkedAt = null;
        if (_hasReceivedInitialStatus) (_notConnectedSince, _saidLate) = (_utcNow(), false);
        _hasReceivedInitialStatus = false;
        if (_hasConnectedBefore && !_disconnectedAtUtc.HasValue)
        {
            _disconnectedAtUtc = _utcNow().ToUniversalTime();
        }
        _previousState = null;
        _previousTrialPassed = null;
        _previousTracksWakes = null;
        _powerTracker.Reset();
        Blockers.Clear();
        _screenAwake.SetKeepScreenOn(false);

        Trial.ApplyConnectionState(state);
        GpuUsers.ApplyConnectionState(state);
        Help.ApplyConnectionState(state);
        Wakes.ApplyConnectionState(state);
        GpuUsers.SetNext(null);
        RaiseAllStateChanged();
        LookAfterTrayAction();
    }

    private void ApplyStatus(Status status)
    {
        var isFirstStatus = !_hasReceivedInitialStatus;
        var disconnectedAtUtc = _disconnectedAtUtc;
        var prevState = _previousState;
        var prevTrialPassed = _previousTrialPassed;
        var prevTracksWakes = _previousTracksWakes;

        _connectionState = ServiceConnectionState.Connected;
        _status = status;
        _statusReceivedAt = _utcNow();
        _hasReceivedInitialStatus = true;
        _hasConnectedBefore = true;
        _disconnectedAtUtc = null;
        _previousState = status.State;
        _previousTrialPassed = status.TrialPassed;
        _previousTracksWakes = status.TracksWakes;

        _powerTracker.Update(status);
        _screenAwake.SetKeepScreenOn(status.State == ServiceState.Trial);

        // It did work in the end, perhaps from a terminal.
        if (status.State == ServiceState.Parked && prevState is not (null or ServiceState.Parked) &&
            _alertRefusal is Refusal.NotReady or Refusal.GpuInUse or Refusal.DisplayAttached or Refusal.OtherAppActive)
        {
            ShowAlert(null);
        }

        // Clear stale blockers whenever not in Normal state, and leave GpuUsers tab if GPU became parked.
        if (status.State != ServiceState.Normal)
        {
            Blockers.Clear();
            _checkedAt = null;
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
        var trialWasRunning = Trial.IsProgressStage;
        Trial.ApplyStatus(status);
        RefreshTimeLeft();
        GpuUsers.ApplyConnectionState(ServiceConnectionState.Connected);
        GpuUsers.SetNext(status.State != ServiceState.Normal ? null : status.TrialPassed ? "Park GPU" : "Continue with the trial");
        Help.ApplyConnectionState(ServiceConnectionState.Connected);
        Wakes.ApplyConnectionState(ServiceConnectionState.Connected);
        Help.UpdateCompatibilityPreview(_status, _lastReadiness);

        RaiseAllStateChanged();
        RaiseNotice(status, trialEnded: trialWasRunning && Trial.IsResultStage);
        LookAfterTrayAction();

        // Reload readiness on initial Normal status, on every return to Normal, and whenever TrialPassed changes.
        if (status.State == ServiceState.Normal &&
            (isFirstStatus || prevState != ServiceState.Normal || prevTrialPassed != status.TrialPassed))
        {
            _ = CheckReadinessAsync();
        }

        // If tracking was switched from outside this window while the Wakes page is open, refresh it.
        if (IsWakesPage && prevTracksWakes.HasValue && prevTracksWakes.Value != status.TracksWakes && Wakes.IsTracking != status.TracksWakes)
        {
            _ = Wakes.RefreshAsync();
        }
    }

    /// <summary>Raised whether or not the window is in front; who shows it decides that.</summary>
    public event Action<AppNotice>? NoticeRaised;

    /// <summary>Once for each time it happens: not at each status, and not again because the service was away for a moment.</summary>
    private void RaiseNotice(Status status, bool trialEnded)
    {
        var message = AppCopy.ForNotification(status.State, status.OriginalDriverMissing);
        if (message == null)
        {
            _noticedState = null;
            if (trialEnded && status.LastOutcome != Outcome.Cancelled)
            {
                NoticeRaised?.Invoke(new AppNotice(AppCopy.ForTrialNotification(Trial.VerdictMessage), AppPage.Trial));
            }
            return;
        }
        if (_noticedState == status.State) return;
        _noticedState = status.State;
        // The window opens by itself then, see LookAfterTrayAction.
        if (_trayWaits && status.State is ServiceState.RestartNeeded or ServiceState.NeedsAttention) return;
        NoticeRaised?.Invoke(new AppNotice(message, AppPage.Overview));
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
                ShowAlert(outcomeBanner, status.LastRefusal);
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
        OnPropertyChanged(nameof(TracksWakes));
        OnPropertyChanged(nameof(IsTrialActive));
        OnPropertyChanged(nameof(IsCheckingParkedGpu));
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
        OnPropertyChanged(nameof(NeedsNvidiaDriver));
        OnPropertyChanged(nameof(ShowDriverPageAsSecondary));
        OnPropertyChanged(nameof(ShowRestartAsSecondary));
        OnPropertyChanged(nameof(ShowRecoveryStepsAsSecondary));
        OnPropertyChanged(nameof(ShowCheckReadiness));
        OnPropertyChanged(nameof(PauseActionLabel));
        OnPropertyChanged(nameof(ShowSaveWorkFirst));
        OnPropertyChanged(nameof(ShowBringBackAsSecondary));
        OnPropertyChanged(nameof(ShowGpuUsersAndReadinessActions));
        RaiseBlockersChanged();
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
        BringBackFromHelpCommand.RaiseCanExecuteChanged();
        PauseForUpdateCommand.RaiseCanExecuteChanged();
        CheckReadinessCommand.RaiseCanExecuteChanged();
        OpenTrialCommand.RaiseCanExecuteChanged();
        OpenGpuUsersCommand.RaiseCanExecuteChanged();
        OpenWakesCommand.RaiseCanExecuteChanged();

        StateRefreshed?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _client.ConnectionStateChanged -= OnClientConnectionStateChanged;
        _client.StatusReceived -= OnClientStatusReceived;
        GpuUsers.UsersChanged -= OnGpuUsersChanged;
        _screenAwake.SetKeepScreenOn(false);
    }
}
