using System.Windows.Controls;
using GpuValet.App.Theming;

namespace GpuValet.App.Views;

/// <summary>Shows a <see cref="ViewModels.TrialSaving"/>, on Overview and with the result of the trial.</summary>
public partial class TrialSavingView : UserControl
{
    public TrialSavingView()
    {
        Resources.MergedDictionaries.Add(new StylesDictionary());
        InitializeComponent();
    }
}
