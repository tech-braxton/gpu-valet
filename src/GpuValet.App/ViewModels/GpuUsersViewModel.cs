using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using GpuValet.App.Copy;
using GpuValet.App.Protocol;
using GpuValet.App.SystemIntegration;
using GpuValet.Contracts;

namespace GpuValet.App.ViewModels;

public sealed class GpuUserItemViewModel : ObservableObject
{
    private bool _isSelected;
    private readonly Action _selectionChanged;

    public GpuUserItemViewModel(GpuUser user, ProcessTarget target, Action selectionChanged)
    {
        User = user ?? throw new ArgumentNullException(nameof(user));
        Target = target ?? throw new ArgumentNullException(nameof(target));
        _selectionChanged = selectionChanged ?? throw new ArgumentNullException(nameof(selectionChanged));
        _isSelected = false; // Nothing is ticked at first.
    }

    public GpuUser User { get; }
    public ProcessTarget Target { get; }
    public int ProcessId => User.ProcessId;
    /// <summary>As the program calls itself. Several can have the same name, so the process is named below it.</summary>
    public string Name => Target.FriendlyName ?? User.Name;
    public string? ProgramPath => Target.ProgramPath;
    public bool IsSystem => User.System;
    public bool CanSelect => !User.System && Target.CanCloseInCurrentSession;

    public string KindLabel => User.System
        ? "Windows system process (cannot be closed here)"
        : Target.CanCloseInCurrentSession
            ? $"{User.Name}, process {User.ProcessId}"
            : $"{User.Name}, process {User.ProcessId}. Runs as administrator or under another account (cannot be closed here)";

    private bool _isShown = true;
    /// <summary>Windows' own programs are folded away at first.</summary>
    public bool IsShown { get => _isShown; internal set => SetProperty(ref _isShown, value); }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (!CanSelect) return;
            if (SetProperty(ref _isSelected, value))
            {
                _selectionChanged();
            }
        }
    }
}

public sealed class GpuUsersViewModel : ObservableObject
{
    private readonly IServiceClient _client;
    private readonly IProcessCloser _processCloser;
    private readonly List<GpuUserItemViewModel> _pendingForceItems = new();

    private bool _isConnected;
    private bool _isLoading;
    private bool _isClosing;
    private bool _gpuAsleep;
    private bool _hasLoaded;
    private string _statusMessage = "Select Refresh to check which apps are using your NVIDIA GPU.";
    private string _forceWarningText = string.Empty;
    private CopyMessage? _errorBanner;
    private readonly Func<Task>? _goOn;
    private string? _next;
    private bool _showSystem;

    /// <param name="goOn">What comes once no app is in the way any more.</param>
    public GpuUsersViewModel(IServiceClient client, IProcessCloser processCloser, Func<Task>? goOn = null)
    {
        _goOn = goOn;
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _processCloser = processCloser ?? throw new ArgumentNullException(nameof(processCloser));

        Users = new ObservableCollection<GpuUserItemViewModel>();
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => _isConnected && !_isLoading && !_isClosing);
        CloseSelectedCommand = new AsyncRelayCommand(CloseSelectedNormallyAsync, () => HasSelectedUsers && !_isClosing && !NeedsForceConfirmation);
        ForceCloseCommand = new AsyncRelayCommand(ForceClosePendingAsync, () => NeedsForceConfirmation && !_isClosing);
        GoOnCommand = new AsyncRelayCommand(() => _goOn?.Invoke() ?? Task.CompletedTask, () => CanGoOn);
        ToggleSystemCommand = new RelayCommand(() =>
        {
            _showSystem = !_showSystem;
            RaiseListChanged();
        });
        CancelForceCloseCommand = new RelayCommand(ClearForceConfirmation, () => NeedsForceConfirmation && !_isClosing);
    }

    public ObservableCollection<GpuUserItemViewModel> Users { get; }

    /// <summary>After a new answer about which apps use the GPU, and after apps were closed here.</summary>
    public event Action? UsersChanged;
    /// <summary>Windows' own programs do not stop the GPU from being parked.</summary>
    public bool HasAppsInTheWay => Users.Any(u => !u.IsSystem);

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand CloseSelectedCommand { get; }
    public AsyncRelayCommand ForceCloseCommand { get; }
    public RelayCommand CancelForceCloseCommand { get; }
    public AsyncRelayCommand GoOnCommand { get; }
    public RelayCommand ToggleSystemCommand { get; }

    /// <summary>The button that leads on, or null if the GPU is in no state for it.</summary>
    internal void SetNext(string? label)
    {
        if (_next == label) return;
        _next = label;
        RaiseListChanged();
    }

    public string NextLabel => _next ?? string.Empty;
    public bool CanGoOn => _next != null && HasLoaded && !HasAppsInTheWay && !IsLoading && !IsClosing && !HasErrorBanner;
    public bool ShowCloseSelected => Users.Any(u => u.CanSelect);

    private int SystemCount => Users.Count(u => u.IsSystem);
    public bool HasSystemUsers => SystemCount > 0;
    public string SystemUsersText => SystemCount == 1
        ? "1 Windows process uses the GPU too. It does not stop parking."
        : $"{SystemCount} Windows processes use the GPU too. They do not stop parking.";
    public string ToggleSystemLabel => _showSystem ? "Hide" : "Show";

    private void RaiseListChanged()
    {
        foreach (var user in Users) user.IsShown = !user.IsSystem || _showSystem;
        OnPropertyChanged(nameof(NextLabel));
        OnPropertyChanged(nameof(CanGoOn));
        OnPropertyChanged(nameof(ShowCloseSelected));
        OnPropertyChanged(nameof(HasSystemUsers));
        OnPropertyChanged(nameof(SystemUsersText));
        OnPropertyChanged(nameof(ToggleSystemLabel));
        GoOnCommand.RaiseCanExecuteChanged();
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value)) RefreshCommandStates();
        }
    }

    public bool IsClosing
    {
        get => _isClosing;
        private set
        {
            if (SetProperty(ref _isClosing, value)) RefreshCommandStates();
        }
    }

    public bool GpuAsleep
    {
        get => _gpuAsleep;
        private set => SetProperty(ref _gpuAsleep, value);
    }

    public bool HasLoaded
    {
        get => _hasLoaded;
        private set => SetProperty(ref _hasLoaded, value);
    }

    public bool HasSelectedUsers => Users.Any(u => u.CanSelect && u.IsSelected);
    public bool NeedsForceConfirmation => _pendingForceItems.Count > 0;

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string ForceWarningText
    {
        get => _forceWarningText;
        private set => SetProperty(ref _forceWarningText, value);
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

    public void ApplyConnectionState(ServiceConnectionState state)
    {
        _isConnected = state == ServiceConnectionState.Connected;
        if (!_isConnected)
        {
            ClearForceConfirmation();
            ErrorBanner = AppCopy.ForDisconnected(state == ServiceConnectionState.Connecting);
        }
        else if (ErrorBanner?.Badge == StatusBadgeKind.Disconnected)
        {
            ErrorBanner = null;
        }
        RefreshCommandStates();
    }

    public void ApplyUsers(GpuUsers data)
    {
        ClearForceConfirmation();
        Users.Clear();
        GpuAsleep = data.GpuAsleep;
        HasLoaded = true;

        foreach (var u in data.Users)
        {
            var target = _processCloser.InspectProcess(u.ProcessId, u.Name, u.System);
            if (target.HasEnded) continue;
            // One that cannot be closed here is listed all the same: it is in the way of parking.
            Users.Add(new GpuUserItemViewModel(u, target, OnSelectionChanged));
        }

        if (data.GpuAsleep)
        {
            StatusMessage = "The NVIDIA GPU is asleep, so nothing is using it.";
        }
        else if (Users.Count == 0)
        {
            StatusMessage = "No apps are currently using the NVIDIA GPU.";
        }
        else if (Users.All(u => u.IsSystem))
        {
            StatusMessage = "No apps are using the NVIDIA GPU, only Windows itself. That does not stop parking.";
        }
        else if (Users.All(u => !u.CanSelect))
        {
            StatusMessage = "GPU Valet cannot close these apps. Close them yourself, then select Refresh.";
        }
        else
        {
            StatusMessage = "Tick the apps you want to ask to close normally. Nothing is selected by default." +
                (Users.Any(u => !u.CanSelect && !u.IsSystem) ? " Close the others yourself." : string.Empty);
        }

        RefreshCommandStates();
        UsersChanged?.Invoke();
    }

    public async Task RefreshAsync()
    {
        if (!_isConnected) return;
        IsLoading = true;
        ErrorBanner = null;
        StatusMessage = "Checking which apps use the NVIDIA GPU...";
        try
        {
            var (refusal, users) = await _client.GetGpuUsersAsync();
            if (refusal != Refusal.None)
            {
                ForgetList();
                ErrorBanner = AppCopy.ForRefusal(refusal);
            }
            else if (users != null)
            {
                ApplyUsers(users);
            }
        }
        catch (TimeoutException)
        {
            ForgetList();
            ErrorBanner = AppCopy.ForCommandTimeout("Checking apps using the GPU");
        }
        catch
        {
            ForgetList();
            ErrorBanner = AppCopy.ForDisconnected(connecting: false);
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>An older answer would look like a new one.</summary>
    private void ForgetList()
    {
        ClearForceConfirmation();
        Users.Clear();
        GpuAsleep = false;
        HasLoaded = false;
        StatusMessage = "GPU Valet could not check which apps use the NVIDIA GPU. Select Refresh to try again.";
    }

    public async Task CloseSelectedNormallyAsync()
    {
        var selected = Users.Where(u => u.CanSelect && u.IsSelected).ToList();
        if (selected.Count == 0) return;

        IsClosing = true;
        ErrorBanner = null;
        var waitSeconds = Math.Max(1, (int)Math.Round(_processCloser.GracefulWaitPeriod.TotalSeconds));
        StatusMessage = $"Asking selected apps to close normally... An app may be asking you to save your work. Waiting up to {waitSeconds} seconds.";
        try
        {
            var result = await _processCloser.RequestGracefulCloseAsync(selected.Select(s => s.Target).ToList());
            foreach (var closedPid in result.ClosedPids)
            {
                var item = Users.FirstOrDefault(u => u.ProcessId == closedPid);
                if (item != null) Users.Remove(item);
            }

            _pendingForceItems.Clear();
            foreach (var stillPid in result.StillRunningPids)
            {
                var item = selected.FirstOrDefault(s => s.ProcessId == stillPid);
                // The user may have unticked it while it was asked to close.
                if (item is { IsSelected: true }) _pendingForceItems.Add(item);
            }
            var notAsked = string.Join(", ", selected.Where(s => result.WithoutWindowPids.Contains(s.ProcessId)).Select(s => s.Name));
            var closeYourself = notAsked == string.Empty ? string.Empty
                : $"These have no window that GPU Valet could close: {notAsked}. Exit the app they belong to yourself, also from the notification area.";

            if (_pendingForceItems.Count > 0)
            {
                UpdateForceWarning();
                StatusMessage = ("Choose Keep apps open to save your work first, or Force close. " + closeYourself).TrimEnd();
            }
            else if (closeYourself != string.Empty)
            {
                ForceWarningText = string.Empty;
                StatusMessage = closeYourself;
            }
            else if (result.StillRunningPids.Count > 0)
            {
                ForceWarningText = string.Empty;
                StatusMessage = KeptOpenMessage;
            }
            else
            {
                ForceWarningText = string.Empty;
                StatusMessage = "The selected apps closed normally.";
            }
        }
        finally
        {
            IsClosing = false;
        }
        UsersChanged?.Invoke();
    }

    public async Task ForceClosePendingAsync()
    {
        if (_pendingForceItems.Count == 0) return;

        IsClosing = true;
        try
        {
            var toForce = _pendingForceItems.Where(i => i.CanSelect && i.IsSelected).ToList();
            var result = await _processCloser.ForceCloseAsync(toForce.Select(i => i.Target).ToList());

            foreach (var closedPid in result.ClosedPids)
            {
                var item = Users.FirstOrDefault(u => u.ProcessId == closedPid);
                if (item != null) Users.Remove(item);
            }

            _pendingForceItems.Clear();
            ForceWarningText = string.Empty;

            if (result.StillRunningPids.Count > 0)
            {
                StatusMessage = "Some apps could not be closed. Close them directly or from Task Manager.";
            }
            else
            {
                StatusMessage = "The selected apps were closed.";
            }
        }
        finally
        {
            IsClosing = false;
        }
        UsersChanged?.Invoke();
    }

    /// <summary>An app that is no longer ticked is never forced to close, and the warning no longer names it.</summary>
    private void OnSelectionChanged()
    {
        if (!_isClosing && _pendingForceItems.RemoveAll(i => !i.IsSelected) > 0)
        {
            if (_pendingForceItems.Count > 0)
            {
                UpdateForceWarning();
            }
            else
            {
                ForceWarningText = string.Empty;
                StatusMessage = KeptOpenMessage;
            }
        }
        RefreshCommandStates();
    }

    private const string KeptOpenMessage = "The apps you unticked stay open.";

    /// <summary>Names the apps that it closes, which need not be all that are ticked. A button cannot hold a long list.</summary>
    public string ForceCloseLabel
    {
        get
        {
            var names = _pendingForceItems.Select(i => i.Name).Distinct().ToList();
            var label = $"Force close {string.Join(" and ", names)}";
            return names.Count is 1 or 2 && label.Length <= 30 ? label : names.Count == 1 ? "Force close this app" : $"Force close {_pendingForceItems.Count} apps";
        }
    }

    private void UpdateForceWarning()
    {
        var names = string.Join(", ", _pendingForceItems.Select(i => i.Name));
        ForceWarningText = $"These apps did not close normally: {names}. One of them may be asking whether to save changes. Force-closing them can lose unsaved work.";
    }

    public void ClearForceConfirmation()
    {
        _pendingForceItems.Clear();
        ForceWarningText = string.Empty;
        RefreshCommandStates();
    }

    public void SetForceConfirmationForPreview(string appNames)
    {
        _pendingForceItems.Clear();
        var item = Users.FirstOrDefault(u => u.CanSelect);
        if (item != null)
        {
            item.IsSelected = true;
            _pendingForceItems.Add(item);
        }
        ForceWarningText = $"These apps did not close normally: {appNames}. One of them may be asking whether to save changes. Force-closing them can lose unsaved work.";
        RefreshCommandStates();
    }

    private void RefreshCommandStates()
    {
        OnPropertyChanged(nameof(HasSelectedUsers));
        OnPropertyChanged(nameof(NeedsForceConfirmation));
        OnPropertyChanged(nameof(ForceCloseLabel));
        RaiseListChanged();
        RefreshCommand.RaiseCanExecuteChanged();
        CloseSelectedCommand.RaiseCanExecuteChanged();
        ForceCloseCommand.RaiseCanExecuteChanged();
        CancelForceCloseCommand.RaiseCanExecuteChanged();
    }
}
