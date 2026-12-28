using System;
using System.Windows;
using System.Windows.Interop;

namespace GpuValet.App.SystemIntegration;

/// <summary>
/// Safely picks the ownerless MessageBox.Show overload whenever the window is null, hidden, or has no native handle.
/// Avoids WPF's WindowInteropHelper ArgumentNullException when triggered from the tray while hidden.
/// </summary>
internal static class DialogHelper
{
    public static bool CanUseAsOwner(Window? owner)
    {
        if (owner == null || !owner.IsVisible) return false;
        try
        {
            return new WindowInteropHelper(owner).Handle != IntPtr.Zero;
        }
        catch
        {
            return false;
        }
    }

    public static MessageBoxResult ShowMessage(
        Window? owner,
        string text,
        string caption,
        MessageBoxButton buttons,
        MessageBoxImage icon,
        MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        return CanUseAsOwner(owner)
            ? MessageBox.Show(owner!, text, caption, buttons, icon, defaultResult)
            : MessageBox.Show(text, caption, buttons, icon, defaultResult);
    }
}
