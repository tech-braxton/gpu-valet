using System.Windows;
using System.Windows.Media;
using GpuValet.App.SystemIntegration;

namespace GpuValet.App.Views;

/// <summary>
/// The QR code of <see cref="RecoveryGuide"/>. Black on white in every theme, high contrast too, because many phones cannot read an
/// inverted one. Screen readers pass over it: the same link can be copied beside it.
/// </summary>
public sealed class QrCodeImage : FrameworkElement
{
    /// <summary>A whole number of pixels per square at each of Windows' usual scales, so that the edges stay sharp.</summary>
    private const double Square = 4;
    /// <summary>The white border that a reader needs, in squares.</summary>
    private const int Quiet = 4;
    private static readonly double Side = (RecoveryGuide.QrRows.Length + 2 * Quiet) * Square;

    public QrCodeImage() => RenderOptions.SetEdgeMode(this, EdgeMode.Aliased);

    protected override Size MeasureOverride(Size availableSize) => new(Side, Side);
    protected override Size ArrangeOverride(Size finalSize) => new(Side, Side);

    protected override void OnRender(DrawingContext drawing)
    {
        drawing.DrawRectangle(Brushes.White, null, new Rect(0, 0, Side, Side));
        for (var y = 0; y < RecoveryGuide.QrRows.Length; y++)
        {
            var row = RecoveryGuide.QrRows[y];
            for (var x = 0; x < row.Length; x++)
            {
                if (row[x] != '#') continue;
                var start = x;
                while (x + 1 < row.Length && row[x + 1] == '#') x++;
                drawing.DrawRectangle(Brushes.Black, null, new Rect((start + Quiet) * Square, (y + Quiet) * Square, (x - start + 1) * Square, Square));
            }
        }
    }
}
