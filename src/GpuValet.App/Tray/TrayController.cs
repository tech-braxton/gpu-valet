using System;
using System.Drawing;
using System.Windows.Forms;
using GpuValet.App.Copy;
using GpuValet.App.ViewModels;

namespace GpuValet.App.Tray;

/// <summary>
/// Notification-area tray icon and menu: State label, Park, Bring back, Open, Exit.
/// </summary>
internal sealed class TrayController : IDisposable
{
    private readonly MainViewModel _viewModel;
    private readonly Action _openWindow;
    private readonly Action _requestUserExit;

    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _parkItem;
    private readonly ToolStripMenuItem _bringBackItem;
    private readonly ToolStripMenuItem _openItem;
    private readonly ToolStripMenuItem _exitItem;

    private StatusBadgeKind? _lastBadge;
    private Icon? _currentIcon;
    private bool _disposed;

    public TrayController(MainViewModel viewModel, Action openWindow, Action requestUserExit)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _openWindow = openWindow ?? throw new ArgumentNullException(nameof(openWindow));
        _requestUserExit = requestUserExit ?? throw new ArgumentNullException(nameof(requestUserExit));

        _statusItem = new ToolStripMenuItem("GPU Valet") { Enabled = false };
        _parkItem = new ToolStripMenuItem("Park GPU", null, (_, _) => _viewModel.ParkCommand.Execute(null));
        _bringBackItem = new ToolStripMenuItem("Bring back GPU", null, (_, _) => _viewModel.BringBackCommand.Execute(null));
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
        if (_lastBadge != badge)
        {
            _lastBadge = badge;
            var nextIcon = TrayIconFactory.CreateIcon(badge);
            _notifyIcon.Icon = nextIcon;
            _currentIcon?.Dispose();
            _currentIcon = nextIcon;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _viewModel.StateRefreshed -= Refresh;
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
