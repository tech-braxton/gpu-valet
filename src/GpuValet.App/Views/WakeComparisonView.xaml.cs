using System.Windows.Controls;
using GpuValet.App.Theming;

namespace GpuValet.App.Views;

/// <summary>Shows a <see cref="ViewModels.WakeComparison"/>.</summary>
public partial class WakeComparisonView : UserControl
{
    public WakeComparisonView()
    {
        Resources.MergedDictionaries.Add(new StylesDictionary());
        InitializeComponent();
    }
}
