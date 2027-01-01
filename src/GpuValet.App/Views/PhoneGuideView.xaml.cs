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

    private void OnCopyLinkClick(object sender, RoutedEventArgs e) => Announcer.Say(CopyResult, ClipboardHelper.Copy(RecoveryGuide.Url, "Link"));
}
