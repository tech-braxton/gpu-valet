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

/// <summary>
/// Maps each StatusBadgeKind to a distinct geometric Path Geometry so no state is conveyed by colour alone.
/// </summary>
public sealed class BadgeGeometryConverter : IValueConverter
{
    private static readonly Geometry NormalGlyph = Freeze("M 8,2 A 6,6 0 1 1 7.99,2 Z");
    private static readonly Geometry ParkedOffGlyph = Freeze("M 10.8,2.2 A 6,6 0 1 0 13.8,10.5 A 4.8,4.8 0 1 1 10.8,2.2 Z");
    private static readonly Geometry TurningOffGlyph = Freeze("M 8,2 A 6,6 0 1 0 8,14 Z");
    private static readonly Geometry BusyGlyph = Freeze("M 3,5 L 8,8 L 3,11 Z M 8,5 L 13,8 L 8,11 Z");
    private static readonly Geometry WarningGlyph = Freeze("M 8,1.5 L 14.5,13.5 L 1.5,13.5 Z");
    private static readonly Geometry ErrorGlyph = Freeze("M 4,4 L 12,12 M 12,4 L 4,12");
    private static readonly Geometry DisconnectedGlyph = Freeze("M 3,3 L 13,13 M 11.5,4.5 A 5,5 0 0 0 4.5,11.5");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is StatusBadgeKind kind ? kind switch
        {
            StatusBadgeKind.Normal => NormalGlyph,
            StatusBadgeKind.ParkedOff => ParkedOffGlyph,
            StatusBadgeKind.TurningOff => TurningOffGlyph,
            StatusBadgeKind.Busy => BusyGlyph,
            StatusBadgeKind.Warning => WarningGlyph,
            StatusBadgeKind.Error => ErrorGlyph,
            StatusBadgeKind.Disconnected => DisconnectedGlyph,
            _ => NormalGlyph,
        } : NormalGlyph;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;

    private static Geometry Freeze(string data)
    {
        var g = Geometry.Parse(data);
        g.Freeze();
        return g;
    }
}
