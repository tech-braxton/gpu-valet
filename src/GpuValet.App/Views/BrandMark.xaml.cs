using System.Windows;
using System.Windows.Controls;

namespace GpuValet.App.Views;

public partial class BrandMark : UserControl
{
    public static readonly DependencyProperty ShowKeyRingProperty = DependencyProperty.Register(
        nameof(ShowKeyRing),
        typeof(bool),
        typeof(BrandMark),
        new PropertyMetadata(false, OnShowKeyRingChanged));

    public BrandMark()
    {
        InitializeComponent();
        UpdateVariant();
    }

    public bool ShowKeyRing
    {
        get => (bool)GetValue(ShowKeyRingProperty);
        set => SetValue(ShowKeyRingProperty, value);
    }

    private static void OnShowKeyRingChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        ((BrandMark)d).UpdateVariant();
    }

    private void UpdateVariant()
    {
        if (CompactMark == null || KeyRingMark == null) return;
        CompactMark.Visibility = ShowKeyRing ? Visibility.Collapsed : Visibility.Visible;
        KeyRingMark.Visibility = ShowKeyRing ? Visibility.Visible : Visibility.Collapsed;
    }
}
