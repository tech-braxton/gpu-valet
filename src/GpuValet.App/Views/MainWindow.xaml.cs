using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using GpuValet.App.SystemIntegration;
using GpuValet.App.Theming;
using GpuValet.App.ViewModels;
using Microsoft.Win32;

namespace GpuValet.App.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly bool _hasTrayIcon;
    private bool _allowClose;
    private bool _themeLockedForTest;

    public MainWindow(MainViewModel viewModel, bool hasTrayIcon = true)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _hasTrayIcon = hasTrayIcon;

        Resources.MergedDictionaries.Add(new StylesDictionary());
        ThemeManager.Apply(Resources, ThemeManager.DetectSystemTheme());

        InitializeComponent();
        DataContext = _viewModel;

        SystemEvents.UserPreferenceChanged += OnSystemThemeChanged;
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
        Closed += OnWindowClosed;
    }

    public MainViewModel ViewModel => _viewModel;

    public void ApplyTheme(AppThemeMode mode, bool lockTheme = false, bool useSystemHighContrastColors = true)
    {
        _themeLockedForTest = lockTheme;
        ThemeManager.Apply(Resources, mode, useSystemHighContrastColors);
    }

    public void CloseWithoutQuestions()
    {
        _allowClose = true;
        Close();
    }

    public void BringToFront()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        var decision = _viewModel.EvaluateWindowClose(_allowClose, _hasTrayIcon);
        switch (decision)
        {
            case WindowCloseDecision.HideToTray:
                e.Cancel = true;
                Hide();
                return;

            case WindowCloseDecision.WarnTrialRunsInService:
                var answer = DialogHelper.ShowMessage(
                    this,
                    _viewModel.GetExitPromptMessage(ExitPromptKind.ConfirmWhileTrialRunning),
                    "GPU Valet",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Information,
                    MessageBoxResult.No);
                if (answer != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
                break;
        }

        base.OnClosing(e);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _viewModel.ActivePage != AppPage.Overview)
        {
            _viewModel.ActivePage = AppPage.Overview;
            e.Handled = true;
        }
    }

    private void OnSystemThemeChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_themeLockedForTest) return;
        Dispatcher.BeginInvoke(new Action(() => ThemeManager.Apply(Resources, ThemeManager.DetectSystemTheme())));
    }

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_themeLockedForTest || e.PropertyName != nameof(SystemParameters.HighContrast)) return;
        Dispatcher.BeginInvoke(new Action(() => ThemeManager.Apply(Resources, ThemeManager.DetectSystemTheme())));
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        SystemEvents.UserPreferenceChanged -= OnSystemThemeChanged;
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
    }
}
