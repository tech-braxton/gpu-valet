using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using GpuValet.App.Copy;
using GpuValet.App.Protocol;
using GpuValet.Contracts;

namespace GpuValet.App.ViewModels;

public enum TrialStage
{
    Readiness,
    Consent,
    Progress,
    Result,
}

public sealed class ReadinessItemViewModel
{
    public ReadinessItemViewModel(ReadinessItem item)
    {
        Item = item;
        var msg = AppCopy.ForReadiness(item);
        Title = msg.Title;
        Detail = msg.Detail;
        NextStep = msg.NextStep;
        Badge = msg.Badge;
        SeverityLabel = item.Severity switch
        {
            Severity.BlocksParking => "Blocks parking",
            Severity.BlocksTrial => "Blocks trial",
            _ => "Notice",
        };
    }

    public ReadinessItem Item { get; }
    public string Title { get; }
    public string Detail { get; }
    public string NextStep { get; }
    public StatusBadgeKind Badge { get; }
    public string SeverityLabel { get; }
    /// <summary>Leaves the list alone if it says the same already, so that asking again does not disturb the focus or a screen reader.</summary>
    public static void Show(ObservableCollection<ReadinessItemViewModel> list, IReadOnlyList<ReadinessItem> items)
    {
        if (list.Select(i => (i.Item.Code, i.Item.Severity, i.Item.Subject)).SequenceEqual(items.Select(i => (i.Code, i.Severity, i.Subject)))) return;
        list.Clear();
        foreach (var item in items) list.Add(new ReadinessItemViewModel(item));
    }

    public bool IsBlockingTrial => Item.Severity == Severity.BlocksTrial || (Item.Severity == Severity.BlocksParking && Item.Code != ReadinessCode.TrialNeeded);
}

public sealed class TrialWizardViewModel : ObservableObject
{
    private readonly IServiceClient _client;
    private readonly Action _openGpuUsers;
    private readonly Action _openCompatibilityReport;
    private readonly Action _closeWizard;
    private readonly Action _park;

    private TrialStage _stage = TrialStage.Readiness;
    private SigningRoute _signingRoute = SigningRoute.LocalCertificate;
    private FirmwareHint _firmwareHint = FirmwareHint.Unknown;
    private bool _readinessChecked;
    private bool _isLoadingReadiness;
    private bool _consentAccepted;
    private bool _isStarting;
    private bool _isCancelling;
    private string _stepText = string.Empty;
    private string _timeLeftText = string.Empty;
    private bool _isCheckingParked;
    private double _stepProgressPercent;
    private TrialVerdict _verdict = TrialVerdict.None;
    private IReadOnlyList<TrialCheck> _checks = Array.Empty<TrialCheck>();
    private CopyMessage? _errorBanner;
    private bool _isConnected;
    private ServiceState _serviceState = ServiceState.Normal;
    private bool _sawActiveTrial;
    private bool _trialPassed;
    private TrialVerdict _storedVerdict = TrialVerdict.None;

    public TrialWizardViewModel(
        IServiceClient client,
        Action openGpuUsers,
        Action openCompatibilityReport,
        Action closeWizard,
        Action park)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _openGpuUsers = openGpuUsers ?? throw new ArgumentNullException(nameof(openGpuUsers));
        _openCompatibilityReport = openCompatibilityReport ?? throw new ArgumentNullException(nameof(openCompatibilityReport));
        _closeWizard = closeWizard ?? throw new ArgumentNullException(nameof(closeWizard));
        _park = park ?? throw new ArgumentNullException(nameof(park));

        ReadinessItems = new ObservableCollection<ReadinessItemViewModel>();
        ConsentPoints = new ObservableCollection<string>();
        RefreshConsentPoints();

        RefreshReadinessCommand = new AsyncRelayCommand(RefreshReadinessAsync, () => _isConnected && !_isLoadingReadiness && _serviceState != ServiceState.Trial);
        ContinueToConsentCommand = new RelayCommand(GoToConsent, () => CanProceedToConsent);
        BackToReadinessCommand = new RelayCommand(GoToReadiness, () => Stage == TrialStage.Consent);
        StartTrialCommand = new AsyncRelayCommand(StartTrialAsync, () => CanStartTrial);
        CancelTrialCommand = new AsyncRelayCommand(CancelTrialAsync, () => _isConnected && _serviceState == ServiceState.Trial && !_isCancelling);
        OpenGpuUsersCommand = new RelayCommand(() => _openGpuUsers());
        OpenCompatibilityReportCommand = new RelayCommand(() => _openCompatibilityReport());
        FinishCommand = new RelayCommand(() => _closeWizard());
        RunAgainCommand = new AsyncRelayCommand(RunAgainAsync, () => _isConnected && _serviceState == ServiceState.Normal);
        ResultActionCommand = new RelayCommand(RunResultAction);
    }

    public ObservableCollection<ReadinessItemViewModel> ReadinessItems { get; }
    public ObservableCollection<string> ConsentPoints { get; }

    public AsyncRelayCommand RefreshReadinessCommand { get; }
    public RelayCommand ContinueToConsentCommand { get; }
    public RelayCommand BackToReadinessCommand { get; }
    public AsyncRelayCommand StartTrialCommand { get; }
    public AsyncRelayCommand CancelTrialCommand { get; }
    public RelayCommand OpenGpuUsersCommand { get; }
    public RelayCommand OpenCompatibilityReportCommand { get; }
    public RelayCommand FinishCommand { get; }
    public AsyncRelayCommand RunAgainCommand { get; }
    public RelayCommand ResultActionCommand { get; }

    public TrialStage Stage
    {
        get => _stage;
        set
        {
            if (SetProperty(ref _stage, value))
            {
                OnPropertyChanged(nameof(IsReadinessStage));
                OnPropertyChanged(nameof(IsConsentStage));
                OnPropertyChanged(nameof(IsProgressStage));
                OnPropertyChanged(nameof(IsResultStage));
                OnPropertyChanged(nameof(IsReadinessCompleted));
                OnPropertyChanged(nameof(IsConsentCompleted));
                OnPropertyChanged(nameof(IsProgressCompleted));
                RefreshCommandStates();
            }
        }
    }

    public bool IsReadinessStage => Stage == TrialStage.Readiness;
    public bool IsConsentStage => Stage == TrialStage.Consent;
    public bool IsProgressStage => Stage == TrialStage.Progress;
    public bool IsResultStage => Stage == TrialStage.Result;
    public bool IsReadinessCompleted => Stage == TrialStage.Consent || Stage == TrialStage.Progress || Stage == TrialStage.Result;
    public bool IsConsentCompleted => Stage == TrialStage.Progress || Stage == TrialStage.Result;
    public bool IsProgressCompleted => Stage == TrialStage.Result;

    public SigningRoute SigningRoute
    {
        get => _signingRoute;
        private set
        {
            if (SetProperty(ref _signingRoute, value))
            {
                RefreshConsentPoints();
                ConsentAccepted = false;      // it was given for the other points
            }
        }
    }

    public CopyMessage FirmwareMessage => AppCopy.ForFirmwareHint(_firmwareHint);
    public StatusBadgeKind FirmwareBadge => FirmwareMessage.Badge;

    public bool IsLoadingReadiness
    {
        get => _isLoadingReadiness;
        private set
        {
            if (SetProperty(ref _isLoadingReadiness, value))
            {
                OnPropertyChanged(nameof(CheckNote));
                OnPropertyChanged(nameof(ReadyNote));
                RefreshCommandStates();
            }
        }
    }

    public bool HasBlockingItems => ReadinessItems.Any(i => i.IsBlockingTrial);
    public bool HasAppsUsingGpu => ReadinessItems.Any(i => i.Item.Code == ReadinessCode.AppsUsingGpu);
    public bool ShowNoBlockersNote => _readinessChecked && !HasBlockingItems && !IsLoadingReadiness;
    public string ReadyNote => ShowNoBlockersNote ? "Everything looks ready for the trial." : string.Empty;
    /// <summary>Before the first answer, the advice about the firmware would say Unknown, which is an answer too.</summary>
    public bool ShowFirmware => _readinessChecked;
    public string CheckNote => IsLoadingReadiness ? "Checking this laptop..."
        : _readinessChecked && HasBlockingItems ? "Not ready yet. Fix what is listed below to go on."
        : string.Empty;
    public bool CanProceedToConsent => _isConnected && _serviceState == ServiceState.Normal && _readinessChecked && !HasBlockingItems && !IsLoadingReadiness;

    public bool ConsentAccepted
    {
        get => _consentAccepted;
        set
        {
            if (SetProperty(ref _consentAccepted, value))
            {
                OnPropertyChanged(nameof(CanStartTrial));
                RefreshCommandStates();
            }
        }
    }

    public bool CanStartTrial => _isConnected && _serviceState == ServiceState.Normal && ConsentAccepted && !HasBlockingItems && !_isStarting;

    public string StepText
    {
        get => _stepText;
        private set => SetProperty(ref _stepText, value);
    }

    public string TimeLeftText
    {
        get => _timeLeftText;
        internal set => SetProperty(ref _timeLeftText, value);
    }

    public bool IsCheckingParked
    {
        get => _isCheckingParked;
        private set => SetProperty(ref _isCheckingParked, value);
    }

    public double StepProgressPercent
    {
        get => _stepProgressPercent;
        private set => SetProperty(ref _stepProgressPercent, value);
    }

    public CopyMessage VerdictMessage => AppCopy.ForTrialVerdict(_verdict, _serviceState);
    public StatusBadgeKind VerdictBadge => VerdictMessage.Badge;
    public TrialVerdict Verdict => _verdict;

    /// <summary>What the last trial that got to an answer found out.</summary>
    public IReadOnlyList<TrialCheck> Checks => _verdict is TrialVerdict.None or TrialVerdict.NoAnswer ? Array.Empty<TrialCheck>() : _checks;
    public bool HasChecks => Checks.Count > 0;

    private enum ResultAction { Close, Park, RunAgain, Share }

    /// <summary>What the next step under the result says.</summary>
    private ResultAction NextAction => _serviceState != ServiceState.Normal ? ResultAction.Close : _verdict switch
    {
        TrialVerdict.Works => _trialPassed ? ResultAction.Park : ResultAction.RunAgain,
        TrialVerdict.DoesNotWork => ResultAction.Share,
        _ => ResultAction.RunAgain,
    };
    public string ResultActionLabel => NextAction switch
    {
        ResultAction.Park => "Park GPU",
        ResultAction.RunAgain => "Run the trial again",
        ResultAction.Share => "Share compatibility report",
        _ => "Go to Overview",
    };
    public bool IsParkNext => NextAction == ResultAction.Park;
    public bool ShowRunAgainAsSecondary => NextAction is ResultAction.Park or ResultAction.Share;
    public bool ShowShareAsSecondary => NextAction is ResultAction.Park or ResultAction.RunAgain && _verdict != TrialVerdict.NoAnswer;
    public bool ShowCloseAsSecondary => NextAction is ResultAction.Share or ResultAction.RunAgain;

    private void RunResultAction()
    {
        switch (NextAction)
        {
            case ResultAction.Park: _park(); break;
            case ResultAction.RunAgain: RunAgainCommand.Execute(null); break;
            case ResultAction.Share: _openCompatibilityReport(); break;
            default: _closeWizard(); break;
        }
    }

    private async Task RunAgainAsync()
    {
        BeginFromScratch();
        await RefreshReadinessAsync();
    }

    /// <summary>False if there is none to show: no trial yet, or one that passed for another GPU or BIOS version.</summary>
    public bool ShowLastResult()
    {
        if (_serviceState != ServiceState.Normal) return false;
        var last = _verdict != TrialVerdict.None ? _verdict : _storedVerdict;
        if (last == TrialVerdict.None || last == TrialVerdict.Works && !_trialPassed) return false;
        _verdict = last;
        ErrorBanner = null;
        RaiseResultChanged();
        Stage = TrialStage.Result;
        return true;
    }

    private void RaiseResultChanged()
    {
        OnPropertyChanged(nameof(Verdict));
        OnPropertyChanged(nameof(VerdictMessage));
        OnPropertyChanged(nameof(VerdictBadge));
        OnPropertyChanged(nameof(Checks));
        OnPropertyChanged(nameof(HasChecks));
        OnPropertyChanged(nameof(ResultActionLabel));
        OnPropertyChanged(nameof(IsParkNext));
        OnPropertyChanged(nameof(ShowRunAgainAsSecondary));
        OnPropertyChanged(nameof(ShowShareAsSecondary));
        OnPropertyChanged(nameof(ShowCloseAsSecondary));
    }

    public CopyMessage? ErrorBanner
    {
        get => _errorBanner;
        private set
        {
            if (SetProperty(ref _errorBanner, value))
            {
                OnPropertyChanged(nameof(HasErrorBanner));
            }
        }
    }

    public bool HasErrorBanner => ErrorBanner != null && !string.IsNullOrEmpty(ErrorBanner.Title);

    public void BeginFromScratch()
    {
        ConsentAccepted = false;
        ErrorBanner = null;
        _sawActiveTrial = false;
        Stage = _serviceState == ServiceState.Trial ? TrialStage.Progress : TrialStage.Readiness;
        RefreshCommandStates();
    }

    public void ApplyConnectionState(ServiceConnectionState connectionState)
    {
        _isConnected = connectionState == ServiceConnectionState.Connected;
        if (!_isConnected)
        {
            ErrorBanner = AppCopy.ForDisconnected(connectionState == ServiceConnectionState.Connecting);
            IsCheckingParked = false;
        }
        else if (ErrorBanner?.Badge == StatusBadgeKind.Disconnected)
        {
            ErrorBanner = null;
        }
        RefreshCommandStates();
    }

    public void ApplyStatus(Status status)
    {
        _isConnected = true;
        _serviceState = status.State;
        SigningRoute = status.Signing;
        _checks = TrialCheck.From(status.TrialTurnedOff, status.TrialAsked, status.TrialWoke);
        _trialPassed = status.TrialPassed;
        _storedVerdict = status.Verdict;
        RaiseResultChanged();

        if (status.State == ServiceState.Trial)
        {
            if (!_sawActiveTrial || Stage != TrialStage.Progress) StepProgressPercent = 0;
            _sawActiveTrial = true;
            ErrorBanner = null;
            Stage = TrialStage.Progress;
            StepText = AppCopy.ForOperationStep(OperationKind.Trial, status.Step);
            TimeLeftText = AppCopy.FormatSecondsLeft(status.SecondsLeft);
            IsCheckingParked = status.Step is OperationStep.WatchingSleep or OperationStep.CallingGpu;
            _step = status.Step;
            ShowTimeLeft(status.SecondsLeft, TimeLeftText);
        }
        else
        {
            IsCheckingParked = false;
            if (_sawActiveTrial && status.Operation == OperationKind.None)
            {
                _sawActiveTrial = false;
                // The verdict in the status can be that of an earlier trial, if this one did not get to an answer. After a restart of the
                // service, the last operation may not even be a trial.
                var ended = status.LastOperation == OperationKind.Trial;
                _verdict = ended && status.LastOutcome is Outcome.Succeeded or Outcome.RestartNeeded ? status.Verdict : TrialVerdict.NoAnswer;
                RaiseResultChanged();
                if (!ended)
                {
                    ErrorBanner = AppCopy.ForLastOutcome(OperationKind.Trial, Outcome.Interrupted, Refusal.None);
                }
                else if (status.LastOutcome == Outcome.Failed || status.LastOutcome == Outcome.RestartNeeded)
                {
                    ErrorBanner = AppCopy.ForLastOutcome(status.LastOperation, status.LastOutcome, status.LastRefusal);
                }
                Stage = TrialStage.Result;
            }
        }

        RefreshCommandStates();
    }

    public void ApplyReadiness(Readiness readiness)
    {
        _firmwareHint = readiness.Firmware;
        _readinessChecked = true;
        // What stops the trial comes first. That the trial is needed is why the user is here.
        ReadinessItemViewModel.Show(ReadinessItems, readiness.Items.Where(i => i.Code != ReadinessCode.TrialNeeded)
            .OrderBy(i => i.Severity == Severity.Notice ? 1 : 0).ToList());

        OnPropertyChanged(nameof(ShowFirmware));
        OnPropertyChanged(nameof(CheckNote));
        OnPropertyChanged(nameof(ReadyNote));
        OnPropertyChanged(nameof(FirmwareMessage));
        OnPropertyChanged(nameof(FirmwareBadge));
        OnPropertyChanged(nameof(HasBlockingItems));
        OnPropertyChanged(nameof(HasAppsUsingGpu));
        OnPropertyChanged(nameof(ShowNoBlockersNote));
        OnPropertyChanged(nameof(CanProceedToConsent));
        OnPropertyChanged(nameof(CanStartTrial));
        RefreshCommandStates();
    }

    public async Task RefreshReadinessAsync()
    {
        if (!_isConnected || _serviceState == ServiceState.Trial) return;
        IsLoadingReadiness = true;
        ErrorBanner = null;
        try
        {
            var (refusal, readiness) = await _client.GetReadinessAsync();
            if (refusal != Refusal.None)
            {
                ErrorBanner = AppCopy.ForRefusal(refusal);
            }
            else if (readiness != null)
            {
                ApplyReadiness(readiness);
            }
        }
        catch (TimeoutException)
        {
            ErrorBanner = AppCopy.ForCommandTimeout("Checking readiness");
        }
        catch
        {
            ErrorBanner = AppCopy.ForDisconnected(connecting: false);
        }
        finally
        {
            IsLoadingReadiness = false;
        }
    }

    public void GoToConsent()
    {
        if (!CanProceedToConsent) return;
        ConsentAccepted = false;
        ErrorBanner = null;
        StepProgressPercent = 0;
        Stage = TrialStage.Consent;
    }

    public void GoToReadiness()
    {
        ConsentAccepted = false;
        ErrorBanner = null;
        Stage = TrialStage.Readiness;
    }

    public async Task StartTrialAsync()
    {
        // Enforce consent strictly before ever sending StartTrial over the pipe.
        if (!ConsentAccepted || !CanStartTrial) return;

        _isStarting = true;
        ErrorBanner = null;
        RefreshCommandStates();
        try
        {
            var refusal = await _client.StartTrialAsync(Consent.Version);
            if (refusal != Refusal.None)
            {
                ErrorBanner = AppCopy.ForRefusal(refusal);
                if (refusal == Refusal.NotReady)
                {
                    await RefreshReadinessAsync();
                    Stage = TrialStage.Readiness;
                }
            }
            else
            {
                _sawActiveTrial = true;
                Stage = TrialStage.Progress;
                StepText = AppCopy.ForOperationStep(OperationKind.Trial, OperationStep.Checking);
            }
        }
        catch (TimeoutException)
        {
            ErrorBanner = AppCopy.ForCommandTimeout("Starting the trial");
        }
        catch
        {
            ErrorBanner = AppCopy.ForDisconnected(connecting: false);
        }
        finally
        {
            _isStarting = false;
            RefreshCommandStates();
        }
    }

    public async Task CancelTrialAsync()
    {
        if (!_isConnected || _serviceState != ServiceState.Trial) return;
        _isCancelling = true;
        RefreshCommandStates();
        try
        {
            var refusal = await _client.CancelTrialAsync();
            if (refusal != Refusal.None && refusal != Refusal.NothingToDo)
            {
                ErrorBanner = AppCopy.ForRefusal(refusal);
            }
        }
        catch (TimeoutException)
        {
            ErrorBanner = AppCopy.ForCommandTimeout("Cancelling the trial");
        }
        catch
        {
            ErrorBanner = AppCopy.ForDisconnected(connecting: false);
        }
        finally
        {
            _isCancelling = false;
            RefreshCommandStates();
        }
    }

    public void SetResultForPreview(TrialVerdict verdict, bool? turnedOff, int? asked, int? woke)
    {
        _verdict = verdict;
        _checks = TrialCheck.From(turnedOff, asked, woke);
        RaiseResultChanged();
        Stage = TrialStage.Result;
    }

    private void RefreshConsentPoints()
    {
        ConsentPoints.Clear();
        foreach (var point in AppCopy.ConsentPoints(_signingRoute))
        {
            ConsentPoints.Add(point);
        }
    }

    private void RefreshCommandStates()
    {
        OnPropertyChanged(nameof(CanProceedToConsent));
        OnPropertyChanged(nameof(CanStartTrial));
        RefreshReadinessCommand.RaiseCanExecuteChanged();
        ContinueToConsentCommand.RaiseCanExecuteChanged();
        BackToReadinessCommand.RaiseCanExecuteChanged();
        StartTrialCommand.RaiseCanExecuteChanged();
        CancelTrialCommand.RaiseCanExecuteChanged();
        RunAgainCommand.RaiseCanExecuteChanged();
    }

    private OperationStep _step;
    private const double TrialSeconds = 180;

    /// <summary>
    /// Moves the bar with the time, and never back. A step can take longer than the service expects; the bar then waits where
    /// the next step begins. Each change is a single jump every 10 seconds: nothing may animate while the trial checks the parked GPU.
    /// </summary>
    internal void ShowTimeLeft(int? secondsLeft, string text)
    {
        TimeLeftText = text;
        var leftAtNextStep = LeftAtNextStep(_step);
        var left = Math.Max(secondsLeft ?? leftAtNextStep, leftAtNextStep);
        var percent = Math.Max(2, Math.Min(99, 100 * (TrialSeconds - left) / TrialSeconds));
        if (percent > StepProgressPercent) StepProgressPercent = percent;
    }

    /// <summary>As the service estimates it, see SecondsLeft in Valet.cs.</summary>
    private static int LeftAtNextStep(OperationStep step) => step switch
    {
        OperationStep.WakingGpu => 160,
        OperationStep.Preparing => 150,
        OperationStep.SwappingDriver => 130,
        OperationStep.WaitingForPowerOff => 100,
        OperationStep.WatchingSleep => 75,
        OperationStep.CallingGpu => 50,
        OperationStep.RestoringDriver => 20,
        OperationStep.Confirming => 5,
        _ => 165,
    };
}
