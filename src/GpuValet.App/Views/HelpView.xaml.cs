using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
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
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is HelpViewModel old) old.ReportRequested -= ShowReport;
            if (e.NewValue is HelpViewModel now) now.ReportRequested += ShowReport;
        };
    }

    /// <summary>After the window has shown the page, scrolled to its top and moved the focus there.</summary>
    private void ShowReport() => Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
    {
        ReportCard.BringIntoView();
        ReportHeading.Focus();
    }));

    private HelpViewModel? ViewModel => DataContext as HelpViewModel;

    private void OnCopyRecoveryCommandClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        Announcer.Say(CopyCommandResult, ClipboardHelper.Copy(ViewModel.RecoveryCommandText, "Command"));
    }

    private void OnCopyReportClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        Announcer.Say(CopyReportResult, ClipboardHelper.Copy(ViewModel.ReportBody, "Report"));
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
