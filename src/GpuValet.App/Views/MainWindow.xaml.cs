using System;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using GpuValet.App.Copy;
using GpuValet.App.SystemIntegration;
using GpuValet.App.Theming;
using GpuValet.App.ViewModels;
using Microsoft.Win32;

namespace GpuValet.App.Views;

public partial class MainWindow : Window
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;

    private readonly MainViewModel _viewModel;
    private readonly bool _hasTrayIcon;
    private bool _allowClose, _closed;
    private bool _themeLockedForTest;
    private AppThemeMode _currentThemeMode;
    private AppPage _lastObservedPage;
    private StatusBadgeKind _lastObservedBadge;

    public MainWindow(MainViewModel viewModel, bool hasTrayIcon = true)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _hasTrayIcon = hasTrayIcon;
        _lastObservedPage = _viewModel.ActivePage;
        _lastObservedBadge = _viewModel.StatusBadge;

        Resources.MergedDictionaries.Add(new StylesDictionary());
        _currentThemeMode = ThemeManager.DetectSystemTheme();
        ThemeManager.Apply(Resources, _currentThemeMode);

        InitializeComponent();
        TryLoadEmbeddedWindowIcon();
        DataContext = _viewModel;

        SourceInitialized += OnSourceInitialized;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        SystemEvents.UserPreferenceChanged += OnSystemThemeChanged;
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
        Closed += OnWindowClosed;
    }

    public MainViewModel ViewModel => _viewModel;
    public event Action? HiddenToTray;

    public void ApplyTheme(AppThemeMode mode, bool lockTheme = false, bool useSystemHighContrastColors = true)
    {
        _themeLockedForTest = lockTheme;
        _currentThemeMode = mode;
        ThemeManager.Apply(Resources, mode, useSystemHighContrastColors);
        ApplyDwmTitleBarTheme(mode);
    }

    public void CloseWithoutQuestions()
    {
        _allowClose = true;
        Close();
    }

    public void BringToFront()
    {
        if (_closed) return;      // the app is on its way out, and a closed window cannot be shown again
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
                HiddenToTray?.Invoke();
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

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        ApplyDwmTitleBarTheme(_currentThemeMode);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsCheckingParkedGpu) && _viewModel.IsCheckingParkedGpu)
        {
            MotionHelper.StopAnimations(PageHost, PageSlideTransform);
            MotionHelper.StopAnimations(HeaderStatusBadge);
            return;
        }

        if (e.PropertyName == nameof(MainViewModel.ActivePage) && _viewModel.ActivePage != _lastObservedPage)
        {
            _lastObservedPage = _viewModel.ActivePage;
            MainScrollViewer?.ScrollToTop();
            if (PageHost.IsKeyboardFocusWithin)
            {
                // What had the focus is about to be hidden.
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() => PageHost.MoveFocus(new TraversalRequest(FocusNavigationDirection.First))));
            }
            if (IsVisible)
            {
                MotionHelper.AnimateEntrance(PageHost, PageSlideTransform, _viewModel.AreAnimationsAllowed);
            }
            return;
        }

        if (e.PropertyName == nameof(MainViewModel.StatusBadge) && _viewModel.StatusBadge != _lastObservedBadge)
        {
            _lastObservedBadge = _viewModel.StatusBadge;
            if (IsVisible)
            {
                MotionHelper.AnimateStateChange(HeaderStatusBadge, _viewModel.AreAnimationsAllowed);
            }
        }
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
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _currentThemeMode = ThemeManager.DetectSystemTheme();
            ThemeManager.Apply(Resources, _currentThemeMode);
            ApplyDwmTitleBarTheme(_currentThemeMode);
        }));
    }

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_themeLockedForTest || e.PropertyName != nameof(SystemParameters.HighContrast)) return;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _currentThemeMode = ThemeManager.DetectSystemTheme();
            ThemeManager.Apply(Resources, _currentThemeMode);
            ApplyDwmTitleBarTheme(_currentThemeMode);
        }));
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _closed = true;
        SourceInitialized -= OnSourceInitialized;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        SystemEvents.UserPreferenceChanged -= OnSystemThemeChanged;
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
    }

    private void TryLoadEmbeddedWindowIcon()
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("GpuValet.App.Assets.GpuValet.ico");
            if (stream == null) return;
            var decoder = new IconBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var best = decoder.Frames.FirstOrDefault(f => f.PixelWidth == 32) ?? decoder.Frames.FirstOrDefault();
            if (best != null)
            {
                Icon = best;
            }
        }
        catch
        {
            // Keep running cleanly even if icon decoding fails in a headless test host.
        }
    }

    private void ApplyDwmTitleBarTheme(AppThemeMode mode)
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            var useDark = mode == AppThemeMode.Dark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref useDark, sizeof(int));
            }
        }
        catch
        {
            // Ignore on systems without DWM immersive dark mode support.
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
