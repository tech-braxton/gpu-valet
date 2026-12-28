using System;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace GpuValet.App.Theming;

public enum AppThemeMode
{
    Light,
    Dark,
    HighContrast,
}

/// <summary>
/// Manages Light, Dark, and High Contrast resource brushes.
/// In live Windows High Contrast mode, binds to Windows SystemColors so the user's own high-contrast scheme is respected.
/// Uses an original cool-slate and indigo palette with no NVIDIA green or third-party branding.
/// </summary>
public static class ThemeManager
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    public static AppThemeMode DetectSystemTheme()
    {
        if (SystemParameters.HighContrast)
        {
            return AppThemeMode.HighContrast;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey, writable: false);
            var val = key?.GetValue("AppsUseLightTheme");
            if (val is int i && i == 0)
            {
                return AppThemeMode.Dark;
            }
        }
        catch
        {
            // Default cleanly to Light if the user preference key is unavailable.
        }

        return AppThemeMode.Light;
    }

    public static void Apply(ResourceDictionary resources, AppThemeMode mode, bool useSystemHighContrastColors = true)
    {
        if (resources == null) throw new ArgumentNullException(nameof(resources));

        switch (mode)
        {
            case AppThemeMode.Dark:
                ApplyDark(resources);
                break;
            case AppThemeMode.HighContrast:
                if (useSystemHighContrastColors && SystemParameters.HighContrast)
                {
                    ApplySystemHighContrast(resources);
                }
                else
                {
                    ApplyFixedHighContrast(resources);
                }
                break;
            default:
                ApplyLight(resources);
                break;
        }
    }

    internal static void ApplySystemHighContrast(ResourceDictionary r)
    {
        r["SurfaceCanvasBrush"] = SystemColors.WindowBrush;
        r["SurfaceCardBrush"] = SystemColors.WindowBrush;
        r["SurfaceSubtleBrush"] = SystemColors.WindowBrush;
        r["BorderSubtleBrush"] = SystemColors.WindowTextBrush;
        r["BorderStrongBrush"] = SystemColors.WindowTextBrush;
        r["InkPrimaryBrush"] = SystemColors.WindowTextBrush;
        r["InkSecondaryBrush"] = SystemColors.WindowTextBrush;
        r["AccentBrush"] = SystemColors.HighlightBrush;
        r["AccentHoverBrush"] = SystemColors.HotTrackBrush;
        r["AccentTextBrush"] = SystemColors.HighlightTextBrush;
        r["SecondaryButtonBgBrush"] = SystemColors.ControlBrush;
        r["SecondaryButtonHoverBrush"] = SystemColors.HighlightBrush;
        r["FocusRingBrush"] = SystemColors.HotTrackBrush;

        r["BadgeNormalBgBrush"] = SystemColors.WindowBrush;
        r["BadgeNormalFgBrush"] = SystemColors.WindowTextBrush;
        r["BadgeParkedBgBrush"] = SystemColors.WindowBrush;
        r["BadgeParkedFgBrush"] = SystemColors.HotTrackBrush;
        r["BadgeTurningOffBgBrush"] = SystemColors.WindowBrush;
        r["BadgeTurningOffFgBrush"] = SystemColors.WindowTextBrush;
        r["BadgeBusyBgBrush"] = SystemColors.WindowBrush;
        r["BadgeBusyFgBrush"] = SystemColors.HotTrackBrush;
        r["BadgeWarningBgBrush"] = SystemColors.WindowBrush;
        r["BadgeWarningFgBrush"] = SystemColors.WindowTextBrush;
        r["BadgeErrorBgBrush"] = SystemColors.WindowBrush;
        r["BadgeErrorFgBrush"] = SystemColors.HotTrackBrush;
        r["BadgeDisconnectedBgBrush"] = SystemColors.WindowBrush;
        r["BadgeDisconnectedFgBrush"] = SystemColors.GrayTextBrush;
    }

    private static void ApplyLight(ResourceDictionary r)
    {
        SetBrush(r, "SurfaceCanvasBrush", "#F5F7FA");
        SetBrush(r, "SurfaceCardBrush", "#FFFFFF");
        SetBrush(r, "SurfaceSubtleBrush", "#EDF1F7");
        SetBrush(r, "BorderSubtleBrush", "#D3DCE8");
        SetBrush(r, "BorderStrongBrush", "#8C9CB0");
        SetBrush(r, "InkPrimaryBrush", "#161E29");
        SetBrush(r, "InkSecondaryBrush", "#445164");
        SetBrush(r, "AccentBrush", "#224FA3");
        SetBrush(r, "AccentHoverBrush", "#1A3E82");
        SetBrush(r, "AccentTextBrush", "#FFFFFF");
        SetBrush(r, "SecondaryButtonBgBrush", "#E9EEF6");
        SetBrush(r, "SecondaryButtonHoverBrush", "#DCE4F0");
        SetBrush(r, "FocusRingBrush", "#1D4ED8");

        SetBrush(r, "BadgeNormalBgBrush", "#E7EFFB");
        SetBrush(r, "BadgeNormalFgBrush", "#1D468F");
        SetBrush(r, "BadgeParkedBgBrush", "#E1F2F6");
        SetBrush(r, "BadgeParkedFgBrush", "#0D5566");
        SetBrush(r, "BadgeTurningOffBgBrush", "#E8EEF7");
        SetBrush(r, "BadgeTurningOffFgBrush", "#294D7A");
        SetBrush(r, "BadgeBusyBgBrush", "#ECEBFA");
        SetBrush(r, "BadgeBusyFgBrush", "#3F378F");
        SetBrush(r, "BadgeWarningBgBrush", "#FDF3DF");
        SetBrush(r, "BadgeWarningFgBrush", "#824D00");
        SetBrush(r, "BadgeErrorBgBrush", "#FCEAE9");
        SetBrush(r, "BadgeErrorFgBrush", "#9E1F16");
        SetBrush(r, "BadgeDisconnectedBgBrush", "#ECEFF4");
        SetBrush(r, "BadgeDisconnectedFgBrush", "#455264");
    }

    private static void ApplyDark(ResourceDictionary r)
    {
        SetBrush(r, "SurfaceCanvasBrush", "#131720");
        SetBrush(r, "SurfaceCardBrush", "#1C222E");
        SetBrush(r, "SurfaceSubtleBrush", "#252D3D");
        SetBrush(r, "BorderSubtleBrush", "#364156");
        SetBrush(r, "BorderStrongBrush", "#687894");
        SetBrush(r, "InkPrimaryBrush", "#F1F5FA");
        SetBrush(r, "InkSecondaryBrush", "#B4C0D2");
        SetBrush(r, "AccentBrush", "#7AA6FF");
        SetBrush(r, "AccentHoverBrush", "#96BAFF");
        SetBrush(r, "AccentTextBrush", "#0D1524");
        SetBrush(r, "SecondaryButtonBgBrush", "#283142");
        SetBrush(r, "SecondaryButtonHoverBrush", "#333E54");
        SetBrush(r, "FocusRingBrush", "#93C5FD");

        SetBrush(r, "BadgeNormalBgBrush", "#1E304F");
        SetBrush(r, "BadgeNormalFgBrush", "#A6C5FF");
        SetBrush(r, "BadgeParkedBgBrush", "#143842");
        SetBrush(r, "BadgeParkedFgBrush", "#8AD6E8");
        SetBrush(r, "BadgeTurningOffBgBrush", "#1E3045");
        SetBrush(r, "BadgeTurningOffFgBrush", "#A5C7EB");
        SetBrush(r, "BadgeBusyBgBrush", "#27254D");
        SetBrush(r, "BadgeBusyFgBrush", "#BEB9FF");
        SetBrush(r, "BadgeWarningBgBrush", "#3D2D10");
        SetBrush(r, "BadgeWarningFgBrush", "#F7C56B");
        SetBrush(r, "BadgeErrorBgBrush", "#421B1B");
        SetBrush(r, "BadgeErrorFgBrush", "#FFA29B");
        SetBrush(r, "BadgeDisconnectedBgBrush", "#272E3B");
        SetBrush(r, "BadgeDisconnectedFgBrush", "#C3CDDB");
    }

    private static void ApplyFixedHighContrast(ResourceDictionary r)
    {
        SetBrush(r, "SurfaceCanvasBrush", "#000000");
        SetBrush(r, "SurfaceCardBrush", "#000000");
        SetBrush(r, "SurfaceSubtleBrush", "#000000");
        SetBrush(r, "BorderSubtleBrush", "#FFFFFF");
        SetBrush(r, "BorderStrongBrush", "#FFFFFF");
        SetBrush(r, "InkPrimaryBrush", "#FFFFFF");
        SetBrush(r, "InkSecondaryBrush", "#FFFFFF");
        SetBrush(r, "AccentBrush", "#1AEBFF");
        SetBrush(r, "AccentHoverBrush", "#FFFF00");
        SetBrush(r, "AccentTextBrush", "#000000");
        SetBrush(r, "SecondaryButtonBgBrush", "#000000");
        SetBrush(r, "SecondaryButtonHoverBrush", "#1AEBFF");
        SetBrush(r, "FocusRingBrush", "#FFFF00");

        SetBrush(r, "BadgeNormalBgBrush", "#000000");
        SetBrush(r, "BadgeNormalFgBrush", "#1AEBFF");
        SetBrush(r, "BadgeParkedBgBrush", "#000000");
        SetBrush(r, "BadgeParkedFgBrush", "#1AEBFF");
        SetBrush(r, "BadgeTurningOffBgBrush", "#000000");
        SetBrush(r, "BadgeTurningOffFgBrush", "#FFFF00");
        SetBrush(r, "BadgeBusyBgBrush", "#000000");
        SetBrush(r, "BadgeBusyFgBrush", "#FFFF00");
        SetBrush(r, "BadgeWarningBgBrush", "#000000");
        SetBrush(r, "BadgeWarningFgBrush", "#FFFF00");
        SetBrush(r, "BadgeErrorBgBrush", "#000000");
        SetBrush(r, "BadgeErrorFgBrush", "#FF6B6B");
        SetBrush(r, "BadgeDisconnectedBgBrush", "#000000");
        SetBrush(r, "BadgeDisconnectedFgBrush", "#FFFFFF");
    }

    private static void SetBrush(ResourceDictionary r, string key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex)!;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        r[key] = brush;
    }
}
