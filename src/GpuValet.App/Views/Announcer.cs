using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace GpuValet.App.Views;

/// <summary>
/// The text of a TextBlock that changes by itself, such as progress, a result or an error, and that screen readers should say
/// then. AutomationProperties.LiveSetting alone does nothing in WPF: the program has to report each change.
/// </summary>
public static class Announcer
{
    public static readonly DependencyProperty TextProperty =
        DependencyProperty.RegisterAttached("Text", typeof(string), typeof(Announcer), new PropertyMetadata(null, OnTextChanged));

    public static string? GetText(DependencyObject element) => (string?)element.GetValue(TextProperty);
    public static void SetText(DependencyObject element, string? value) => element.SetValue(TextProperty, value);

    /// <summary>Shows and says the answer to something the user just did, also if it is the same answer again.</summary>
    internal static void Say(TextBlock block, string text)
    {
        block.Visibility = Visibility.Visible;
        SetText(block, null);
        SetText(block, text);
    }

    /// <summary>For tests, which have no screen reader.</summary>
    internal static event Action<string>? Announced;

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock block) return;
        var text = e.NewValue as string ?? string.Empty;
        block.Text = text;
        AutomationProperties.SetLiveSetting(block, AutomationLiveSetting.Polite);
        if (string.IsNullOrWhiteSpace(text)) return;
        // Later, once the page that goes with it is shown, and only the last of several changes.
        block.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (block.Text != text || !IsOnThisPage(block)) return;
            Announced?.Invoke(text);
            UIElementAutomationPeer.CreatePeerForElement(block)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }));
    }

    private static bool IsOnThisPage(DependencyObject element)
    {
        for (DependencyObject? at = element; at != null; at = VisualTreeHelper.GetParent(at))
        {
            if (at is UIElement { Visibility: not Visibility.Visible } and not Window) return false;
        }
        return true;
    }
}
