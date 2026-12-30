using System;
using System.ComponentModel;
using System.Drawing;
using System.Windows;
using System.Windows.Forms;
using GpuValet.App.Copy;
using GpuValet.App.ViewModels;
using Microsoft.Win32;

namespace GpuValet.App.Tray;

/// <summary>
/// Notification-area tray icon and menu: State label, Park, Bring back, Open, Exit.
/// Automatically tracks Windows taskbar theme (Light/Dark/High Contrast) and system DPI icon size.
/// </summary>
internal sealed class TrayController : IDisposable
{
    private readonly MainViewModel _viewModel;
    private readonly Action _openWindow;
    private readonly Action _requestUserExit;

    private readonly System.Windows.Threading.Dispatcher _dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _parkItem;
    private readonly ToolStripMenuItem _bringBackItem;
    private readonly ToolStripMenuItem _openItem;
    private readonly ToolStripMenuItem _exitItem;

    private StatusBadgeKind? _lastBadge;
    private TaskbarTheme? _lastTaskbarTheme;
    private int _lastIconSize;
    private Icon? _currentIcon;
    private bool _disposed;

    public TrayController(MainViewModel viewModel, Action openWindow, Action requestUserExit)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _openWindow = openWindow ?? throw new ArgumentNullException(nameof(openWindow));
        _requestUserExit = requestUserExit ?? throw new ArgumentNullException(nameof(requestUserExit));

        _statusItem = new ToolStripMenuItem("GPU Valet") { Enabled = false };
        _parkItem = new ToolStripMenuItem("Park GPU", null, (_, _) => _ = _viewModel.ParkFromTrayAsync());
        _bringBackItem = new ToolStripMenuItem("Bring back GPU", null, (_, _) => _ = _viewModel.BringBackFromTrayAsync());
        _openItem = new ToolStripMenuItem("Open GPU Valet", null, (_, _) => _openWindow());
        _exitItem = new ToolStripMenuItem("Exit", null, (_, _) => _requestUserExit());

        _menu = new ContextMenuStrip();
        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_parkItem);
        _menu.Items.Add(_bringBackItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_openItem);
        _menu.Items.Add(_exitItem);

        _notifyIcon = new NotifyIcon
        {
            ContextMenuStrip = _menu,
            Visible = true,
            Text = "GPU Valet",
        };
        _notifyIcon.DoubleClick += (_, _) => _openWindow();
        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) _openWindow();
        };

        _viewModel.StateRefreshed += Refresh;
        _viewModel.TrayActionFailed += _openWindow;      // it says there what went wrong
        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
        Refresh();
    }

    public void Refresh()
    {
        if (_disposed) return;

        _statusItem.Text = $"GPU Valet: {_viewModel.StatusBadgeLabel}";
        _parkItem.Enabled = _viewModel.CanPark;
        _bringBackItem.Enabled = _viewModel.CanBringBack;
        _notifyIcon.Text = _viewModel.TrayTooltip;

        var badge = _viewModel.StatusBadge;
        var theme = TrayIconFactory.DetectTaskbarTheme();
        var iconSize = TrayIconFactory.GetRecommendedIconSize();

        if (_lastBadge != badge || _lastTaskbarTheme != theme || _lastIconSize != iconSize)
        {
            _lastBadge = badge;
            _lastTaskbarTheme = theme;
            _lastIconSize = iconSize;
            var nextIcon = TrayIconFactory.CreateIcon(badge, iconSize, theme);
            _notifyIcon.Icon = nextIcon;
            _currentIcon?.Dispose();
            _currentIcon = nextIcon;
        }
    }

    private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        RefreshOnUiThread();
    }

    private void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast)) RefreshOnUiThread();
    }

    /// <summary>Windows may report these changes on another thread.</summary>
    private void RefreshOnUiThread() => _dispatcher.BeginInvoke(new Action(() =>
    {
        try { Refresh(); } catch { }
    }));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _viewModel.StateRefreshed -= Refresh;
        _viewModel.TrayActionFailed -= _openWindow;
        SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        try
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
        }
        catch { }
        try { _menu.Dispose(); } catch { }
        try { _currentIcon?.Dispose(); } catch { }
    }
}
