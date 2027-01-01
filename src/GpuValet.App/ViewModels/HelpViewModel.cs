using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using GpuValet.App.Copy;
using GpuValet.App.Protocol;
using GpuValet.App.SystemIntegration;
using GpuValet.Contracts;

namespace GpuValet.App.ViewModels;

public sealed class HelpViewModel : ObservableObject
{
    private readonly IServiceClient _client;
    private readonly IExternalLauncher _launcher;
    private readonly string _appVersion;

    private bool _isConnected;
    private bool _isLoadingDiagnostics;
    private string _diagnosticsPreview = string.Empty;
    private string _diagnosticsNotice = "Diagnostics are never sent anywhere. Load them to review everything before saving.";
    private string _reportTitle = string.Empty;
    private string _reportBody = string.Empty;
    private string _reportUrl = string.Empty;
    private CopyMessage? _errorBanner;

    public HelpViewModel(IServiceClient client, IExternalLauncher launcher, string appVersion = "0.1.0")
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _appVersion = appVersion;

        LoadDiagnosticsCommand = new AsyncRelayCommand(LoadDiagnosticsAsync, () => _isConnected && !_isLoadingDiagnostics);
        OpenCompatibilityReportCommand = new RelayCommand(OpenCompatibilityReport, () => !string.IsNullOrWhiteSpace(ReportUrl));
        OpenRecoveryGuideCommand = new RelayCommand(() => Launch(() => _launcher.OpenUrl(RecoveryGuide.Url),
            "Scan the code with your phone, or select Copy link."));
        OpenStartupSettingsCommand = new RelayCommand(() => Launch(_launcher.OpenStartupSettings,
            "Open Settings yourself and go to Apps > Startup."));

        UpdateCompatibilityPreview(null, null);
    }

    public AsyncRelayCommand LoadDiagnosticsCommand { get; }
    public RelayCommand OpenCompatibilityReportCommand { get; }
    public RelayCommand OpenRecoveryGuideCommand { get; }
    public RelayCommand OpenStartupSettingsCommand { get; }
    public string AppVersion => string.IsNullOrWhiteSpace(_appVersion) ? "0.1.0" : _appVersion;

    /// <summary>The report is the third card of the page, so the page has to go there.</summary>
    public event Action? ReportRequested;
    internal void AskToShowReport() => ReportRequested?.Invoke();

    public string RecoveryCommandText { get; } = BuildRecoveryCommand();

    public string[] RecoverySteps { get; } =
    {
        "1. If the laptop froze, hold the power button for 10 seconds, then turn it back on. GPU Valet brings the GPU back automatically. That usually takes 2 minutes, and sometimes longer.",
        "2. If Windows is running and the GPU did not come back, select Bring back GPU. The button is below whenever it can help.",
        $"3. If the GPU Valet service is stopped or unreachable, right-click the Start button, choose Terminal (Admin) and approve. Paste this and press Enter:\n{BuildRecoveryCommand()}",
        "4. If prompted to restart, choose Restart (not Shut down), then run that command once more to confirm the original NVIDIA driver is active.",
    };

    internal static string BuildRecoveryCommand()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (string.IsNullOrWhiteSpace(programFiles)) programFiles = @"C:\Program Files";
        var valetctlPath = Path.Combine(programFiles, Names.ProgramFolder, "valetctl.exe");
        return $"& \"{valetctlPath}\" recover";
    }

    public bool IsLoadingDiagnostics
    {
        get => _isLoadingDiagnostics;
        private set
        {
            if (SetProperty(ref _isLoadingDiagnostics, value))
            {
                OnPropertyChanged(nameof(CanSaveDiagnostics));
                LoadDiagnosticsCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string DiagnosticsPreview
    {
        get => _diagnosticsPreview;
        private set
        {
            if (SetProperty(ref _diagnosticsPreview, value))
            {
                OnPropertyChanged(nameof(HasDiagnosticsPreview));
                OnPropertyChanged(nameof(CanSaveDiagnostics));
            }
        }
    }

    public bool HasDiagnosticsPreview => !string.IsNullOrWhiteSpace(DiagnosticsPreview);
    /// <summary>Not while a new text is on its way: only what the user has seen is saved.</summary>
    public bool CanSaveDiagnostics => HasDiagnosticsPreview && !IsLoadingDiagnostics;

    public string DiagnosticsNotice
    {
        get => _diagnosticsNotice;
        private set => SetProperty(ref _diagnosticsNotice, value);
    }

    public string ReportTitle
    {
        get => _reportTitle;
        private set => SetProperty(ref _reportTitle, value);
    }

    public string ReportBody
    {
        get => _reportBody;
        private set => SetProperty(ref _reportBody, value);
    }

    public string ReportUrl
    {
        get => _reportUrl;
        private set
        {
            if (SetProperty(ref _reportUrl, value))
            {
                OpenCompatibilityReportCommand.RaiseCanExecuteChanged();
            }
        }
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
        LoadDiagnosticsCommand.RaiseCanExecuteChanged();
    }

    public void UpdateCompatibilityPreview(Status? status, Readiness? readiness)
    {
        var report = CompatibilityReportBuilder.Build(status, readiness, _appVersion);
        ReportTitle = report.Title;
        ReportBody = report.Body;
        ReportUrl = report.Url;
    }

    public async Task LoadDiagnosticsAsync()
    {
        if (!_isConnected) return;
        IsLoadingDiagnostics = true;
        ErrorBanner = null;
        try
        {
            var (refusal, diagnostics) = await _client.GetDiagnosticsAsync();
            if (refusal != Refusal.None)
            {
                ErrorBanner = AppCopy.ForRefusal(refusal);
            }
            else if (diagnostics != null)
            {
                ApplyDiagnostics(diagnostics);
            }
        }
        catch (TimeoutException)
        {
            ErrorBanner = AppCopy.ForCommandTimeout("Loading diagnostics");
        }
        catch
        {
            ErrorBanner = AppCopy.ForDisconnected(connecting: false);
        }
        finally
        {
            IsLoadingDiagnostics = false;
        }
    }

    public void ApplyDiagnostics(Diagnostics diagnostics)
    {
        var sb = new StringBuilder();
        foreach (var section in diagnostics.Sections)
        {
            if (sb.Length > 0) sb.AppendLine().AppendLine();
            sb.AppendLine($"=== {section.Key} ===");
            sb.Append(section.Value.TrimEnd());
        }

        DiagnosticsPreview = sb.ToString();
        DiagnosticsNotice = "Review the diagnostics below. Nothing is sent anywhere unless you save and share the file yourself.";
    }

    /// <param name="reviewed">What the preview showed when the user chose to save it.</param>
    public void SaveDiagnosticsToFile(string filePath, string reviewed)
    {
        if (string.IsNullOrWhiteSpace(filePath)) throw new ArgumentException("File path is required.", nameof(filePath));
        if (string.IsNullOrWhiteSpace(reviewed)) throw new InvalidOperationException("Load diagnostics before saving.");
        File.WriteAllText(filePath, reviewed, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        DiagnosticsNotice = "Diagnostics file saved.";
    }

    public void OpenCompatibilityReport()
    {
        if (string.IsNullOrWhiteSpace(ReportUrl)) return;
        Launch(() => _launcher.OpenUrl(ReportUrl), "Select Copy report text, and paste it into a new issue on the project's GitHub page.");
    }

    /// <summary>Windows may have no program for a link, or a rule that forbids it. That must not end the app.</summary>
    private void Launch(Action open, string instead)
    {
        ErrorBanner = null;
        try { open(); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            ErrorBanner = AppCopy.ForPageThatDidNotOpen(e.Message, instead);
        }
    }
}
