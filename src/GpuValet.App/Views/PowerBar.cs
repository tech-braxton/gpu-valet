using System.Windows;
using System.Windows.Media;

namespace GpuValet.App.Views;

/// <summary>A bar that fills a share of its width. The number stands beside it, so screen readers pass over the bar.</summary>
public sealed class PowerBar : FrameworkElement
{
    public static readonly DependencyProperty ShareProperty = DependencyProperty.Register(
        nameof(Share), typeof(double), typeof(PowerBar), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(
        nameof(Fill), typeof(Brush), typeof(PowerBar), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Share { get => (double)GetValue(ShareProperty); set => SetValue(ShareProperty, value); }
    public Brush? Fill { get => (Brush?)GetValue(FillProperty); set => SetValue(FillProperty, value); }

    protected override void OnRender(DrawingContext drawing)
    {
        var share = double.IsNaN(Share) ? 0 : System.Math.Max(0, System.Math.Min(1, Share));
        drawing.DrawRoundedRectangle(Fill, null, new Rect(0, 0, ActualWidth * share, ActualHeight), 3, 3);
    }
}
