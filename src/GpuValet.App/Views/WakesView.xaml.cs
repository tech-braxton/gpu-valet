using System.Windows;
using System.Windows.Controls;
using GpuValet.App.SystemIntegration;
using GpuValet.App.Theming;
using GpuValet.App.ViewModels;

namespace GpuValet.App.Views;

public partial class WakesView : UserControl
{
    public WakesView()
    {
        Resources.MergedDictionaries.Add(new StylesDictionary());
        InitializeComponent();
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        if (DataContext is WakesViewModel wakes) Announcer.Say(CopyNote, ClipboardHelper.Copy(wakes.AsText(), "Log"));
    }
}
