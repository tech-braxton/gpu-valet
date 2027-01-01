using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using GpuValet.App.SystemIntegration;
using GpuValet.App.Theming;

namespace GpuValet.App.Views;

/// <summary>The recovery guide as a QR code and a link, for the consent step and for Help.</summary>
public partial class PhoneGuideView : UserControl
{
    public PhoneGuideView()
    {
        Resources.MergedDictionaries.Add(new StylesDictionary());
        InitializeComponent();
    }

    /// <summary>Only on a page whose view model has OpenRecoveryGuideCommand.</summary>
    public bool ShowOpenInBrowser
    {
        get => OpenButton.Visibility == Visibility.Visible;
        set => OpenButton.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnCopyLinkClick(object sender, RoutedEventArgs e)
    {
        string result;
        try
        {
            Clipboard.SetText(RecoveryGuide.Url);
            result = "Link copied.";
        }
        catch (ExternalException)
        {
            result = "Windows could not copy the link, because another app is using the clipboard. Try again.";
        }
        CopyResult.Visibility = Visibility.Visible;
        Announcer.SetText(CopyResult, null);      // so that a second copy is said again
        Announcer.SetText(CopyResult, result);
    }
}
