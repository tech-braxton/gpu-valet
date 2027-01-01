using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using GpuValet.App.Copy;

namespace GpuValet.App.Theming;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Visibility.Visible;
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is not Visibility.Visible;
}

public sealed class StringNotEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string s && !string.IsNullOrWhiteSpace(s) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class OneBasedIndexConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is int i ? (i + 1).ToString(CultureInfo.InvariantCulture) : "1";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>The icon of a program, from its path. Null if it has none or cannot be read.</summary>
public sealed class ProgramIconConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string { Length: > 0 } path) return null;
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon == null) return null;
            var image = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>
/// Maps each StatusBadgeKind to a crisp, distinct, pure-fill geometric Path Geometry on a 16x16 grid
/// so no state is ever conveyed by colour alone and stroke/fill never collide.
/// </summary>
public sealed class BadgeGeometryConverter : IValueConverter
{
    // Active: solid circle
    private static readonly Geometry NormalGlyph = Freeze(
        "M 8,2 A 6,6 0 1 1 7.99,2 Z");

    // Parked (off): sculptural crescent moon
    private static readonly Geometry ParkedOffGlyph = Freeze(
        "M 10.6,2.0 A 6.0,6.0 0 1 0 14.0,10.6 A 4.6,4.6 0 1 1 10.6,2.0 Z");

    // Parked (turning off): hollow outer ring with solid filled left half (EvenOdd cutout on right half)
    private static readonly Geometry TurningOffGlyph = Freeze(
        "F0 M 8,2 A 6,6 0 1 0 8,14 A 6,6 0 1 0 8,2 Z M 8,3.8 A 4.2,4.2 0 0 1 8,12.2 Z");

    // Busy: crisp double forward chevrons
    private static readonly Geometry BusyGlyph = Freeze(
        "M 2.0,3.6 L 7.6,8.0 L 2.0,12.4 L 2.0,9.8 L 4.4,8.0 L 2.0,6.2 Z M 8.0,3.6 L 13.6,8.0 L 8.0,12.4 L 8.0,9.8 L 10.4,8.0 L 8.0,6.2 Z");

    // Warning: crisp upright triangle with exclamation knockout
    private static readonly Geometry WarningGlyph = Freeze(
        "F0 M 8,1.5 L 14.8,13.8 L 1.2,13.8 Z M 7.1,5.6 L 8.9,5.6 L 8.9,9.6 L 7.1,9.6 Z M 8.0,10.7 A 1.0,1.0 0 1 0 8.01,10.7 Z");

    // Error: crisp bold geometric X cross (pure fill)
    private static readonly Geometry ErrorGlyph = Freeze(
        "M 3.2,2.2 L 8.0,7.0 L 12.8,2.2 L 13.8,3.2 L 9.0,8.0 L 13.8,12.8 L 12.8,13.8 L 8.0,9.0 L 3.2,13.8 L 2.2,12.8 L 7.0,8.0 L 2.2,3.2 Z");

    // Disconnected: crisp slashed hollow ring (pure fill)
    private static readonly Geometry DisconnectedGlyph = Freeze(
        "F0 M 8,2 A 6,6 0 1 0 8,14 A 6,6 0 1 0 8,2 Z M 8,3.8 A 4.2,4.2 0 1 0 8,12.2 A 4.2,4.2 0 1 0 8,3.8 Z M 2.1,3.2 L 3.2,2.1 L 13.9,12.8 L 12.8,13.9 Z");

    // Checkmark inside circle for positive trial/firmware outcomes
    private static readonly Geometry CheckGlyph = Freeze(
        "F0 M 8,1.8 A 6.2,6.2 0 1 0 8,14.2 A 6.2,6.2 0 1 0 8,1.8 Z M 11.4,5.4 L 12.5,6.5 L 7.0,11.8 L 3.7,8.5 L 4.8,7.4 L 7.0,9.6 Z");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is StatusBadgeKind kind)
        {
            if (parameter is string mode && string.Equals(mode, "Outcome", StringComparison.OrdinalIgnoreCase) &&
                kind == StatusBadgeKind.ParkedOff)
            {
                return CheckGlyph;
            }

            return kind switch
            {
                StatusBadgeKind.Normal => NormalGlyph,
                StatusBadgeKind.ParkedOff => ParkedOffGlyph,
                StatusBadgeKind.TurningOff => TurningOffGlyph,
                StatusBadgeKind.Busy => BusyGlyph,
                StatusBadgeKind.Warning => WarningGlyph,
                StatusBadgeKind.Error => ErrorGlyph,
                StatusBadgeKind.Disconnected => DisconnectedGlyph,
                _ => NormalGlyph,
            };
        }

        return NormalGlyph;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;

    private static Geometry Freeze(string data)
    {
        var g = Geometry.Parse(data);
        g.Freeze();
        return g;
    }
}
