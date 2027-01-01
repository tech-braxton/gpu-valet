using System;
using System.Reflection;
using System.Threading;
using System.Windows;
using GpuValet.App.Protocol;
using GpuValet.App.SystemIntegration;
using GpuValet.App.Tray;
using GpuValet.App.ViewModels;
using GpuValet.App.Views;
using GpuValet.Contracts;

namespace GpuValet.App;

internal sealed class AppLaunchOptions
{
    public bool StartInTray { get; private set; }
    public bool SignalExit { get; private set; }
#if DEBUG
    public bool UseFakeService { get; private set; }
#endif

    public static bool TryParse(string[] args, out AppLaunchOptions options, out string error)
    {
        options = new AppLaunchOptions();
        error = string.Empty;

        foreach (var raw in args)
        {
            switch (raw)
            {
                case "--tray":
                    options.StartInTray = true;
                    break;
                case "--exit":
                    options.SignalExit = true;
                    break;
#if DEBUG
                case "--fake":
                    options.UseFakeService = true;
                    break;
#endif
                default:
                    error = $"Unknown option: {raw}";
                    return false;
            }
        }

        return true;
    }
}

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (!AppLaunchOptions.TryParse(args, out var options, out var error))
        {
            Console.Error.WriteLine(error);
            return 2;
        }

        if (options.SignalExit)
        {
            return AppInstanceManager.SignalExitAndWait(TimeSpan.FromSeconds(10));
        }

        using var instance = new AppInstanceManager();
        if (!instance.TryAcquirePrimaryInstance())
        {
            if (!options.StartInTray)
            {
                AppInstanceManager.SignalActivate();
            }
            return 0;
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var appVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.1.0";

        using var client = CreateServiceClient(options);
        using var screenAwake = new Win32ScreenAwakeController();
        var processCloser = new Win32ProcessCloser();
        var launcher = new ShellExternalLauncher();

        MainWindow? owner = null;
        using var viewModel = new MainViewModel(
            client,
            screenAwake,
            processCloser,
            launcher,
            dispatch: action =>
            {
                var dispatcher = app.Dispatcher;
                if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
                if (dispatcher.CheckAccess()) action();
                else dispatcher.BeginInvoke(action);
            },
            appVersion: appVersion,
            confirm: question => DialogHelper.ShowMessage(owner, question, Names.Product, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);

        var window = new MainWindow(viewModel, hasTrayIcon: true);
        app.MainWindow = owner = window;

        var cleanExitCompleted = 0;

        void ExitSilently()
        {
            window.CloseWithoutQuestions();
            app.Shutdown(0);
        }

        void RequestUserExit()
        {
            var promptKind = viewModel.EvaluateUserExitPrompt(forcedByExitSignal: false);
            if (promptKind != ExitPromptKind.None)
            {
                var answer = DialogHelper.ShowMessage(
                    window,
                    viewModel.GetExitPromptMessage(promptKind),
                    Names.Product,
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning,
                    MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes)
                {
                    return;
                }
            }
            ExitSilently();
        }

        using var tray = new TrayController(
            viewModel,
            openWindow: () => app.Dispatcher.BeginInvoke(new Action(window.BringToFront)),
            requestUserExit: () => app.Dispatcher.BeginInvoke(new Action(RequestUserExit)),
            isWindowInFront: () => window.IsVisible && window.IsActive && window.WindowState != WindowState.Minimized);

        var firstTime = new FirstTime();
        window.HiddenToTray += () => { if (firstTime.Is("HidingExplained")) tray.ExplainHiding(); };

        // Wire exit and activation handlers BEFORE creating Names.AppExitEvent so no startup signal is missed.
        // If a modal MessageBox or file dialog blocks the UI thread, the watchdog exits the process within ~1.5s.
        instance.ExitRequested += () =>
        {
            try { screenAwake.SetKeepScreenOn(false); } catch { }
            try { app.Dispatcher.BeginInvoke(new Action(ExitSilently)); } catch { }

            ExitWatchdog.Start(
                hasExited: () => Volatile.Read(ref cleanExitCompleted) != 0,
                cleanUp: () =>
                {
                    tray.Dispose();
                    instance.Dispose();
                },
                exit: () => Environment.Exit(0));
        };
        instance.ActivateRequested += () => app.Dispatcher.BeginInvoke(new Action(window.BringToFront));
        instance.StartWatchingSignals();

        // The service does not say how the time goes by. Every 10 seconds is enough, and hardly uses the battery.
        var countdown = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        countdown.Tick += (_, _) => viewModel.RefreshTimeLeft();
        // It also notices when a lost connection has lasted too long.
        viewModel.StateRefreshed += () => countdown.IsEnabled = viewModel.HasActiveOperation || !viewModel.IsConnected;
        countdown.IsEnabled = true;

        // Off during a trial, and nothing is asked while nobody can see the answer.
        var lookAgain = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(MainViewModel.LookAgainSeconds) };
        lookAgain.Tick += (_, _) => { if (window.IsVisible && window.WindowState != WindowState.Minimized) _ = viewModel.LookAgainAsync(); };
        viewModel.StateRefreshed += () => lookAgain.IsEnabled = viewModel.CanCheckReadiness;
        // Only while the Wakes page is shown and tracking is on. Reading the report wakes nothing.
        var wakes = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        wakes.Tick += (_, _) => { if (window.IsVisible && window.WindowState != WindowState.Minimized) _ = viewModel.LookAtWakesAsync(); };
        void UpdateWakesTimer() => wakes.IsEnabled = viewModel.IsWakesPage && viewModel.TracksWakes;
        viewModel.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.ActivePage)) UpdateWakesTimer(); };
        viewModel.StateRefreshed += UpdateWakesTimer;
        window.Activated += (_, _) => _ = viewModel.LookAgainAsync(userCameBack: true);

        viewModel.Start();

        if (!options.StartInTray)
        {
            window.Show();
        }

        var code = app.Run();
        Interlocked.Exchange(ref cleanExitCompleted, 1);
        return code;
    }

    private static PipeServiceClient CreateServiceClient(AppLaunchOptions options)
    {
#if DEBUG
        if (options.UseFakeService)
        {
            return new PipeServiceClient((timeoutMs, cancel) =>
                PipeClient.ConnectUncheckedAsync(Names.FakePipeName, timeoutMs, cancel));
        }
#endif
        return new PipeServiceClient();
    }
}
