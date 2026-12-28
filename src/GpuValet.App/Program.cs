using System;
using System.Reflection;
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
            appVersion: appVersion);

        var window = new MainWindow(viewModel, hasTrayIcon: true);
        app.MainWindow = window;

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
                var answer = MessageBox.Show(
                    window.IsVisible ? window : null,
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
            requestUserExit: () => app.Dispatcher.BeginInvoke(new Action(RequestUserExit)));

        instance.ExitRequested += () => app.Dispatcher.BeginInvoke(new Action(ExitSilently));
        instance.ActivateRequested += () => app.Dispatcher.BeginInvoke(new Action(window.BringToFront));

        viewModel.Start();

        if (!options.StartInTray)
        {
            window.Show();
        }

        return app.Run();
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
