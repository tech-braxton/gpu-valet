using System;
using System.Windows;
using System.Windows.Controls;
using GpuValet.App.SystemIntegration;
using GpuValet.App.Theming;
using GpuValet.App.ViewModels;
using Microsoft.Win32;

namespace GpuValet.App.Views;

public partial class HelpView : UserControl
{
    public HelpView()
    {
        Resources.MergedDictionaries.Add(new StylesDictionary());
        InitializeComponent();
    }

    private HelpViewModel? ViewModel => DataContext as HelpViewModel;

    private void OnCopyRecoveryCommandClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        try { Clipboard.SetText(ViewModel.RecoveryCommandText); } catch { }
    }

    private void OnCopyReportClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        try { Clipboard.SetText(ViewModel.ReportBody); } catch { }
    }

    private void OnSaveDiagnosticsClick(object sender, RoutedEventArgs e)
    {
        var vm = ViewModel;
        if (vm == null || !vm.CanSaveDiagnostics) return;
        var reviewed = vm.DiagnosticsPreview;

        var dialog = new SaveFileDialog
        {
            Title = "Save GPU Valet diagnostics",
            FileName = $"gpu-valet-diagnostics-{DateTime.Now:yyyyMMdd-HHmm}.txt",
            Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*",
            DefaultExt = ".txt",
            OverwritePrompt = true,
        };

        if (dialog.ShowDialog() == true)
        {
            try
            {
                vm.SaveDiagnosticsToFile(dialog.FileName, reviewed);
            }
            catch (Exception ex)
            {
                DialogHelper.ShowMessage(
                    Window.GetWindow(this),
                    $"Could not save the diagnostics file: {ex.Message}",
                    "GPU Valet",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }
    }
}
