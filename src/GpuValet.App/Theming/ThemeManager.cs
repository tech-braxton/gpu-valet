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
/// Uses an original cool-slate, sapphire, and ocean-cyan palette with no NVIDIA green or third-party branding.
/// Every text/surface pair meets or exceeds WCAG 4.5:1 contrast.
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
        r["SurfaceFooterBrush"] = SystemColors.WindowBrush;
        r["SurfaceInputBrush"] = SystemColors.WindowBrush;
        r["BorderSubtleBrush"] = SystemColors.WindowTextBrush;
        r["BorderStrongBrush"] = SystemColors.WindowTextBrush;
        r["InkPrimaryBrush"] = SystemColors.WindowTextBrush;
        r["InkSecondaryBrush"] = SystemColors.WindowTextBrush;
        r["AccentBrush"] = SystemColors.HighlightBrush;
        r["AccentHoverBrush"] = SystemColors.HotTrackBrush;
        r["AccentPressedBrush"] = SystemColors.HotTrackBrush;
        r["AccentTextBrush"] = SystemColors.HighlightTextBrush;
        r["AccentSoftBgBrush"] = SystemColors.WindowBrush;
        r["SecondaryButtonBgBrush"] = SystemColors.ControlBrush;
        r["SecondaryButtonHoverBrush"] = SystemColors.HighlightBrush;
        r["SecondaryButtonHoverFgBrush"] = SystemColors.HighlightTextBrush;
        r["SecondaryButtonPressedBrush"] = SystemColors.HotTrackBrush;
        r["DisabledButtonBgBrush"] = SystemColors.WindowBrush;
        r["DisabledButtonFgBrush"] = SystemColors.GrayTextBrush;
        r["DisabledButtonBorderBrush"] = SystemColors.GrayTextBrush;
        r["NavHoverBgBrush"] = SystemColors.WindowBrush;
        r["ScrollThumbBrush"] = SystemColors.WindowTextBrush;
        r["ScrollThumbHoverBrush"] = SystemColors.HighlightBrush;
        r["FocusRingBrush"] = SystemColors.HotTrackBrush;

        r["BadgeNormalBgBrush"] = SystemColors.WindowBrush;
        r["BadgeNormalFgBrush"] = SystemColors.WindowTextBrush;
        r["BadgeNormalBorderBrush"] = SystemColors.WindowTextBrush;
        r["BadgeParkedBgBrush"] = SystemColors.WindowBrush;
        r["BadgeParkedFgBrush"] = SystemColors.HotTrackBrush;
        r["BadgeParkedBorderBrush"] = SystemColors.HotTrackBrush;
        r["BadgeTurningOffBgBrush"] = SystemColors.WindowBrush;
        r["BadgeTurningOffFgBrush"] = SystemColors.WindowTextBrush;
        r["BadgeTurningOffBorderBrush"] = SystemColors.WindowTextBrush;
        r["BadgeBusyBgBrush"] = SystemColors.WindowBrush;
        r["BadgeBusyFgBrush"] = SystemColors.HotTrackBrush;
        r["BadgeBusyBorderBrush"] = SystemColors.HotTrackBrush;
        r["BadgeWarningBgBrush"] = SystemColors.WindowBrush;
        r["BadgeWarningFgBrush"] = SystemColors.WindowTextBrush;
        r["BadgeWarningBorderBrush"] = SystemColors.WindowTextBrush;
        r["BadgeErrorBgBrush"] = SystemColors.WindowBrush;
        r["BadgeErrorFgBrush"] = SystemColors.HotTrackBrush;
        r["BadgeErrorBorderBrush"] = SystemColors.HotTrackBrush;
        r["BadgeDisconnectedBgBrush"] = SystemColors.WindowBrush;
        r["BadgeDisconnectedFgBrush"] = SystemColors.GrayTextBrush;
        r["BadgeDisconnectedBorderBrush"] = SystemColors.GrayTextBrush;
    }

    private static void ApplyLight(ResourceDictionary r)
    {
        SetBrush(r, "SurfaceCanvasBrush", "#F3F5F9");
        SetBrush(r, "SurfaceCardBrush", "#FFFFFF");
        SetBrush(r, "SurfaceSubtleBrush", "#EEF2F7");
        SetBrush(r, "SurfaceFooterBrush", "#F7F9FC");
        SetBrush(r, "SurfaceInputBrush", "#F8FAFD");
        SetBrush(r, "BorderSubtleBrush", "#D8E0EC");
        SetBrush(r, "BorderStrongBrush", "#93A3B8");
        SetBrush(r, "InkPrimaryBrush", "#141C27");
        SetBrush(r, "InkSecondaryBrush", "#475569");
        SetBrush(r, "AccentBrush", "#1E4B9E");
        SetBrush(r, "AccentHoverBrush", "#163A7D");
        SetBrush(r, "AccentPressedBrush", "#112D63");
        SetBrush(r, "AccentTextBrush", "#FFFFFF");
        SetBrush(r, "AccentSoftBgBrush", "#EBF1FC");
        SetBrush(r, "SecondaryButtonBgBrush", "#F5F7FB");
        SetBrush(r, "SecondaryButtonHoverBrush", "#E8EEF7");
        SetBrush(r, "SecondaryButtonHoverFgBrush", "#141C27");
        SetBrush(r, "SecondaryButtonPressedBrush", "#DCE4F1");
        SetBrush(r, "DisabledButtonBgBrush", "#E4EAF2");
        SetBrush(r, "DisabledButtonFgBrush", "#4F5D73");
        SetBrush(r, "DisabledButtonBorderBrush", "#C7D2E0");
        SetBrush(r, "NavHoverBgBrush", "#EDF2F9");
        SetBrush(r, "ScrollThumbBrush", "#B4C0D2");
        SetBrush(r, "ScrollThumbHoverBrush", "#8C9CB2");
        SetBrush(r, "FocusRingBrush", "#1D4ED8");

        SetBrush(r, "BadgeNormalBgBrush", "#EBF2FC");
        SetBrush(r, "BadgeNormalFgBrush", "#1A448E");
        SetBrush(r, "BadgeNormalBorderBrush", "#BDD2F2");

        SetBrush(r, "BadgeParkedBgBrush", "#E3F4F8");
        SetBrush(r, "BadgeParkedFgBrush", "#0A5466");
        SetBrush(r, "BadgeParkedBorderBrush", "#A8DAE6");

        SetBrush(r, "BadgeTurningOffBgBrush", "#EAF0FA");
        SetBrush(r, "BadgeTurningOffFgBrush", "#234B7A");
        SetBrush(r, "BadgeTurningOffBorderBrush", "#BED0EA");

        SetBrush(r, "BadgeBusyBgBrush", "#EEEDFC");
        SetBrush(r, "BadgeBusyFgBrush", "#3C348F");
        SetBrush(r, "BadgeBusyBorderBrush", "#C8C4F2");

        SetBrush(r, "BadgeWarningBgBrush", "#FEF4E2");
        SetBrush(r, "BadgeWarningFgBrush", "#7C4800");
        SetBrush(r, "BadgeWarningBorderBrush", "#E8C37B");

        SetBrush(r, "BadgeErrorBgBrush", "#FDECEC");
        SetBrush(r, "BadgeErrorFgBrush", "#991B1B");
        SetBrush(r, "BadgeErrorBorderBrush", "#EFB2B2");

        SetBrush(r, "BadgeDisconnectedBgBrush", "#ECEFF4");
        SetBrush(r, "BadgeDisconnectedFgBrush", "#424F61");
        SetBrush(r, "BadgeDisconnectedBorderBrush", "#C8D2DF");
    }

    private static void ApplyDark(ResourceDictionary r)
    {
        SetBrush(r, "SurfaceCanvasBrush", "#12161F");
        SetBrush(r, "SurfaceCardBrush", "#1A202C");
        SetBrush(r, "SurfaceSubtleBrush", "#222A3A");
        SetBrush(r, "SurfaceFooterBrush", "#161B26");
        SetBrush(r, "SurfaceInputBrush", "#151B26");
        SetBrush(r, "BorderSubtleBrush", "#2F3B50");
        SetBrush(r, "BorderStrongBrush", "#5A6A85");
        SetBrush(r, "InkPrimaryBrush", "#F1F5FA");
        SetBrush(r, "InkSecondaryBrush", "#B0BDD0");
        SetBrush(r, "AccentBrush", "#7AA8FF");
        SetBrush(r, "AccentHoverBrush", "#94BAFF");
        SetBrush(r, "AccentPressedBrush", "#6193F5");
        SetBrush(r, "AccentTextBrush", "#0B1322");
        SetBrush(r, "AccentSoftBgBrush", "#1D2E4D");
        SetBrush(r, "SecondaryButtonBgBrush", "#252E3F");
        SetBrush(r, "SecondaryButtonHoverBrush", "#303B52");
        SetBrush(r, "SecondaryButtonHoverFgBrush", "#F1F5FA");
        SetBrush(r, "SecondaryButtonPressedBrush", "#1F2736");
        SetBrush(r, "DisabledButtonBgBrush", "#232B3B");
        SetBrush(r, "DisabledButtonFgBrush", "#9BA8BE");
        SetBrush(r, "DisabledButtonBorderBrush", "#3B4760");
        SetBrush(r, "NavHoverBgBrush", "#242D3E");
        SetBrush(r, "ScrollThumbBrush", "#46546D");
        SetBrush(r, "ScrollThumbHoverBrush", "#627494");
        SetBrush(r, "FocusRingBrush", "#93C5FD");

        SetBrush(r, "BadgeNormalBgBrush", "#1C2E4D");
        SetBrush(r, "BadgeNormalFgBrush", "#B0CDFF");
        SetBrush(r, "BadgeNormalBorderBrush", "#35558C");

        SetBrush(r, "BadgeParkedBgBrush", "#123642");
        SetBrush(r, "BadgeParkedFgBrush", "#8EE0F2");
        SetBrush(r, "BadgeParkedBorderBrush", "#236478");

        SetBrush(r, "BadgeTurningOffBgBrush", "#1B2F47");
        SetBrush(r, "BadgeTurningOffFgBrush", "#ACD0F5");
        SetBrush(r, "BadgeTurningOffBorderBrush", "#345680");

        SetBrush(r, "BadgeBusyBgBrush", "#26244C");
        SetBrush(r, "BadgeBusyFgBrush", "#C7C2FF");
        SetBrush(r, "BadgeBusyBorderBrush", "#4A468F");

        SetBrush(r, "BadgeWarningBgBrush", "#3A2A0E");
        SetBrush(r, "BadgeWarningFgBrush", "#FACC75");
        SetBrush(r, "BadgeWarningBorderBrush", "#7D5B1C");

        SetBrush(r, "BadgeErrorBgBrush", "#401A1C");
        SetBrush(r, "BadgeErrorFgBrush", "#FFA8A1");
        SetBrush(r, "BadgeErrorBorderBrush", "#823438");

        SetBrush(r, "BadgeDisconnectedBgBrush", "#242B38");
        SetBrush(r, "BadgeDisconnectedFgBrush", "#C6D0DF");
        SetBrush(r, "BadgeDisconnectedBorderBrush", "#465269");
    }

    private static void ApplyFixedHighContrast(ResourceDictionary r)
    {
        SetBrush(r, "SurfaceCanvasBrush", "#000000");
        SetBrush(r, "SurfaceCardBrush", "#000000");
        SetBrush(r, "SurfaceSubtleBrush", "#000000");
        SetBrush(r, "SurfaceFooterBrush", "#000000");
        SetBrush(r, "SurfaceInputBrush", "#000000");
        SetBrush(r, "BorderSubtleBrush", "#FFFFFF");
        SetBrush(r, "BorderStrongBrush", "#FFFFFF");
        SetBrush(r, "InkPrimaryBrush", "#FFFFFF");
        SetBrush(r, "InkSecondaryBrush", "#FFFFFF");
        SetBrush(r, "AccentBrush", "#1AEBFF");
        SetBrush(r, "AccentHoverBrush", "#FFFF00");
        SetBrush(r, "AccentPressedBrush", "#FFFF00");
        SetBrush(r, "AccentTextBrush", "#000000");
        SetBrush(r, "AccentSoftBgBrush", "#000000");
        SetBrush(r, "SecondaryButtonBgBrush", "#000000");
        SetBrush(r, "SecondaryButtonHoverBrush", "#1AEBFF");
        SetBrush(r, "SecondaryButtonHoverFgBrush", "#000000");
        SetBrush(r, "SecondaryButtonPressedBrush", "#FFFF00");
        SetBrush(r, "DisabledButtonBgBrush", "#000000");
        SetBrush(r, "DisabledButtonFgBrush", "#B8C0CC");
        SetBrush(r, "DisabledButtonBorderBrush", "#B8C0CC");
        SetBrush(r, "NavHoverBgBrush", "#1A1A1A");
        SetBrush(r, "ScrollThumbBrush", "#FFFFFF");
        SetBrush(r, "ScrollThumbHoverBrush", "#1AEBFF");
        SetBrush(r, "FocusRingBrush", "#FFFF00");

        SetBrush(r, "BadgeNormalBgBrush", "#000000");
        SetBrush(r, "BadgeNormalFgBrush", "#1AEBFF");
        SetBrush(r, "BadgeNormalBorderBrush", "#1AEBFF");

        SetBrush(r, "BadgeParkedBgBrush", "#000000");
        SetBrush(r, "BadgeParkedFgBrush", "#1AEBFF");
        SetBrush(r, "BadgeParkedBorderBrush", "#1AEBFF");

        SetBrush(r, "BadgeTurningOffBgBrush", "#000000");
        SetBrush(r, "BadgeTurningOffFgBrush", "#FFFF00");
        SetBrush(r, "BadgeTurningOffBorderBrush", "#FFFF00");

        SetBrush(r, "BadgeBusyBgBrush", "#000000");
        SetBrush(r, "BadgeBusyFgBrush", "#FFFF00");
        SetBrush(r, "BadgeBusyBorderBrush", "#FFFF00");

        SetBrush(r, "BadgeWarningBgBrush", "#000000");
        SetBrush(r, "BadgeWarningFgBrush", "#FFFF00");
        SetBrush(r, "BadgeWarningBorderBrush", "#FFFF00");

        SetBrush(r, "BadgeErrorBgBrush", "#000000");
        SetBrush(r, "BadgeErrorFgBrush", "#FF8080");
        SetBrush(r, "BadgeErrorBorderBrush", "#FF8080");

        SetBrush(r, "BadgeDisconnectedBgBrush", "#000000");
        SetBrush(r, "BadgeDisconnectedFgBrush", "#FFFFFF");
        SetBrush(r, "BadgeDisconnectedBorderBrush", "#FFFFFF");
    }

    private static void SetBrush(ResourceDictionary r, string key, string hex)
    {
        var color = (Color)ColorConverter.ConvertFromString(hex)!;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        r[key] = brush;
    }
}
