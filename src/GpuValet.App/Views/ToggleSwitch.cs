using System.Windows.Controls;
using System.Windows.Input;

namespace GpuValet.App.Views;

/// <summary>
/// A CheckBox whose state comes only from the service, never from a local flip.
/// Runs its command from mouse clicks, Space, and screen-reader Toggle() alike.
/// </summary>
public sealed class ToggleSwitch : CheckBox
{
    private bool _inClick;

    protected override void OnClick()
    {
        _inClick = true;
        try { base.OnClick(); }
        finally { _inClick = false; }
    }

    protected override void OnToggle()
    {
        // Leave IsChecked alone so the switch never shows a wish before the service answers.
        // UI Automation's IToggleProvider.Toggle() calls OnToggle() directly instead of OnClick().
        if (!_inClick && Command != null && Command.CanExecute(CommandParameter))
        {
            Command.Execute(CommandParameter);
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // CheckBox maps + and - directly to IsChecked without running Command.
        if (e.Key is Key.OemPlus or Key.Add or Key.OemMinus or Key.Subtract) return;
        base.OnKeyDown(e);
    }
}
