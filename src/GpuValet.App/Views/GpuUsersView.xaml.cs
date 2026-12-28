using System.Windows.Controls;
using GpuValet.App.Theming;

namespace GpuValet.App.Views;

public partial class GpuUsersView : UserControl
{
    public GpuUsersView()
    {
        Resources.MergedDictionaries.Add(new StylesDictionary());
        InitializeComponent();
    }
}
