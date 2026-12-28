using System.Windows.Controls;
using GpuValet.App.Theming;

namespace GpuValet.App.Views;

public partial class TrialWizardView : UserControl
{
    public TrialWizardView()
    {
        Resources.MergedDictionaries.Add(new StylesDictionary());
        InitializeComponent();
    }
}
