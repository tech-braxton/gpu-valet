using System.Windows.Controls;
using GpuValet.App.Theming;

namespace GpuValet.App.Views;

public partial class OverviewView : UserControl
{
    public OverviewView()
    {
        Resources.MergedDictionaries.Add(new StylesDictionary());
        InitializeComponent();
    }
}
