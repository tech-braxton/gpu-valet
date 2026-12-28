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

    public GpuUserItemViewModel(GpuUser user, Action selectionChanged)
    {
        User = user ?? throw new ArgumentNullException(nameof(user));
        _selectionChanged = selectionChanged ?? throw new ArgumentNullException(nameof(selectionChanged));
        _isSelected = false; // Nothing is ticked at first.
    }

    public GpuUser User { get; }
    public int ProcessId => User.ProcessId;
    public string Name => User.Name;
    public bool IsSystem => User.System;
    public bool CanSelect => !User.System;
    public string KindLabel => User.System ? "Windows system process (cannot be closed here)" : "App";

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

    public GpuUsersViewModel(IServiceClient client, IProcessCloser processCloser)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _processCloser = processCloser ?? throw new ArgumentNullException(nameof(processCloser));

        Users = new ObservableCollection<GpuUserItemViewModel>();
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => _isConnected && !_isLoading && !_isClosing);
        CloseSelectedCommand = new AsyncRelayCommand(CloseSelectedNormallyAsync, () => HasSelectedUsers && !_isClosing && !NeedsForceConfirmation);
        ForceCloseCommand = new AsyncRelayCommand(ForceClosePendingAsync, () => NeedsForceConfirmation && !_isClosing);
        CancelForceCloseCommand = new RelayCommand(ClearForceConfirmation, () => NeedsForceConfirmation && !_isClosing);
    }

    public ObservableCollection<GpuUserItemViewModel> Users { get; }

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand CloseSelectedCommand { get; }
    public AsyncRelayCommand ForceCloseCommand { get; }
    public RelayCommand CancelForceCloseCommand { get; }

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (SetProperty(ref _isLoading, value)) RefreshCommandStates();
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
            Users.Add(new GpuUserItemViewModel(u, RefreshCommandStates));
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
            StatusMessage = "Only Windows system processes are listed. Windows manages these automatically.";
        }
        else
        {
            StatusMessage = "Tick the apps you want to ask to close normally. Nothing is selected by default.";
        }

        RefreshCommandStates();
    }

    public async Task RefreshAsync()
    {
        if (!_isConnected) return;
        IsLoading = true;
        ErrorBanner = null;
        try
        {
            var (refusal, users) = await _client.GetGpuUsersAsync();
            if (refusal != Refusal.None)
            {
                ErrorBanner = AppCopy.ForRefusal(refusal);
            }
            else if (users != null)
            {
                ApplyUsers(users);
            }
        }
        catch
        {
            ErrorBanner = AppCopy.ForDisconnected(connecting: false);
        }
        finally
        {
            IsLoading = false;
        }
    }

    public async Task CloseSelectedNormallyAsync()
    {
        var selected = Users.Where(u => u.CanSelect && u.IsSelected).ToList();
        if (selected.Count == 0) return;

        _isClosing = true;
        ErrorBanner = null;
        RefreshCommandStates();
        try
        {
            var result = await _processCloser.RequestGracefulCloseAsync(selected.Select(s => s.ProcessId).ToList());
            foreach (var closedPid in result.ClosedPids)
            {
                var item = Users.FirstOrDefault(u => u.ProcessId == closedPid);
                if (item != null) Users.Remove(item);
            }

            _pendingForceItems.Clear();
            foreach (var stillPid in result.StillRunningPids)
            {
                var item = selected.FirstOrDefault(s => s.ProcessId == stillPid);
                if (item != null) _pendingForceItems.Add(item);
            }

            if (_pendingForceItems.Count > 0)
            {
                var names = string.Join(", ", _pendingForceItems.Select(i => i.Name));
                ForceWarningText = $"These apps did not close normally: {names}. Force-closing them can lose unsaved work. Save your work in those apps first, or choose Force close.";
                StatusMessage = "Waiting for your choice before forcing apps to close.";
            }
            else
            {
                ForceWarningText = string.Empty;
                StatusMessage = "The selected apps closed normally.";
            }
        }
        finally
        {
            _isClosing = false;
            RefreshCommandStates();
        }
    }

    public async Task ForceClosePendingAsync()
    {
        if (_pendingForceItems.Count == 0) return;

        _isClosing = true;
        RefreshCommandStates();
        try
        {
            var toForce = _pendingForceItems.Where(i => i.CanSelect).ToList();
            var result = await _processCloser.ForceCloseAsync(toForce.Select(i => i.ProcessId).ToList());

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
            _isClosing = false;
            RefreshCommandStates();
        }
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
        ForceWarningText = $"These apps did not close normally: {appNames}. Force-closing them can lose unsaved work. Save your work in those apps first, or choose Force close.";
        RefreshCommandStates();
    }

    private void RefreshCommandStates()
    {
        OnPropertyChanged(nameof(HasSelectedUsers));
        OnPropertyChanged(nameof(NeedsForceConfirmation));
        RefreshCommand.RaiseCanExecuteChanged();
        CloseSelectedCommand.RaiseCanExecuteChanged();
        ForceCloseCommand.RaiseCanExecuteChanged();
        CancelForceCloseCommand.RaiseCanExecuteChanged();
    }
}
