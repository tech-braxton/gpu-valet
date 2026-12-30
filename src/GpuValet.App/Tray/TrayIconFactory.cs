using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows;
using GpuValet.App.Copy;
using Microsoft.Win32;

namespace GpuValet.App.Tray;

public enum TaskbarTheme
{
    Light,
    Dark,
    HighContrast,
}

/// <summary>
/// Renders cohesive Valet Tag notification-area icons for every GPU state so all states read as one family
/// and remain clearly distinguishable without colour on Light, Dark, and High Contrast taskbars at 100%-300% DPI.
/// </summary>
internal static class TrayIconFactory
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const int SmCxSmIcon = 49;

    public static TaskbarTheme DetectTaskbarTheme()
    {
        if (SystemParameters.HighContrast)
        {
            return TaskbarTheme.HighContrast;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey, writable: false);
            var val = key?.GetValue("SystemUsesLightTheme");
            if (val is int i && i == 1)
            {
                return TaskbarTheme.Light;
            }
        }
        catch
        {
            // Default to dark taskbar, which is the Windows 11 default.
        }

        return TaskbarTheme.Dark;
    }

    public static int GetRecommendedIconSize()
    {
        try
        {
            var metric = GetSystemMetrics(SmCxSmIcon);
            if (metric >= 16 && metric <= 64)
            {
                return metric;
            }
        }
        catch
        {
        }

        return 32;
    }

    public static Icon CreateIcon(StatusBadgeKind badge, int? size = null, TaskbarTheme? theme = null)
    {
        var pixelSize = Math.Max(16, Math.Min(64, size ?? GetRecommendedIconSize()));
        var taskbarTheme = theme ?? DetectTaskbarTheme();

        using var bmp = RenderBitmap(badge, pixelSize, taskbarTheme);
        var hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    internal static Bitmap RenderBitmap(StatusBadgeKind badge, int size, TaskbarTheme theme)
    {
        var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        // Work in normalized 16x16 coordinate space scaled crisply to any DPI (16, 20, 24, 32, 40, 48).
        var scale = size / 16f;
        g.ScaleTransform(scale, scale);

        var palette = ResolvePalette(badge, theme);
        using var mainBrush = new SolidBrush(palette.Main);
        using var mainPen = new Pen(palette.Main, 1.55f)
        {
            LineJoin = LineJoin.Round,
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
        };
        using var cutoutBrush = new SolidBrush(palette.Cutout);
        using var trimBrush = new SolidBrush(palette.Trim);

        using var outlinePath = CreateTagPath(1.8f, 0.9f, 14.2f, 15.1f, 3.0f, 1.5f);
        using var solidPath = CreateTagPath(1.5f, 0.5f, 14.5f, 15.5f, 3.0f, 1.5f);

        switch (badge)
        {
            case StatusBadgeKind.Normal:
                // Empty open valet tag outline + crisp eyelet dot (GPU active / not parked).
                g.DrawPath(mainPen, outlinePath);
                g.FillEllipse(mainBrush, 6.95f, 3.0f, 2.1f, 2.1f);
                break;

            case StatusBadgeKind.ParkedOff:
                // Solid filled valet tag + bold P cutout + crisp brass/contrast stall bar.
                g.FillPath(mainBrush, solidPath);
                g.FillEllipse(cutoutBrush, 7.1f, 1.55f, 1.8f, 1.8f);
                DrawBoldP(g, cutoutBrush);
                using (var barPath = CreateRoundedRect(4.0f, 13.15f, 8.0f, 1.15f, 0.55f))
                {
                    g.FillPath(trimBrush, barPath);
                }
                break;

            case StatusBadgeKind.TurningOff:
                // Valet tag outline with lower half solid filled (transitioning between open Normal and solid Parked).
                using (var clipRegion = new Region(outlinePath))
                using (var prev = g.Clip)
                {
                    g.Clip = clipRegion;
                    g.FillRectangle(mainBrush, 1.5f, 8.5f, 13.0f, 7.0f);
                    g.Clip = prev;
                }
                g.DrawPath(mainPen, outlinePath);
                g.FillEllipse(mainBrush, 6.95f, 3.0f, 2.1f, 2.1f);
                break;

            case StatusBadgeKind.Busy:
                // Valet tag outline with crisp double progress chevrons (>>).
                g.DrawPath(mainPen, outlinePath);
                using (var chevPen = new Pen(palette.Main, 1.75f)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round,
                    LineJoin = LineJoin.Round,
                })
                {
                    g.DrawLines(chevPen, new[] { new PointF(4.5f, 6.0f), new PointF(7.4f, 8.9f), new PointF(4.5f, 11.8f) });
                    g.DrawLines(chevPen, new[] { new PointF(8.7f, 6.0f), new PointF(11.6f, 8.9f), new PointF(8.7f, 11.8f) });
                }
                break;

            case StatusBadgeKind.Warning:
                // Outlined valet tag with bold exclamation mark (!) inside.
                g.DrawPath(mainPen, outlinePath);
                using (var bar = CreateRoundedRect(7.0f, 3.8f, 2.0f, 5.4f, 0.9f))
                {
                    g.FillPath(mainBrush, bar);
                }
                g.FillEllipse(mainBrush, 6.8f, 10.4f, 2.4f, 2.4f);
                break;

            case StatusBadgeKind.Error:
                // Solid filled valet tag with bold exclamation mark (!) cutout (solid vs outlined Warning).
                g.FillPath(mainBrush, solidPath);
                using (var bar = CreateRoundedRect(6.9f, 3.5f, 2.2f, 5.7f, 1.0f))
                {
                    g.FillPath(cutoutBrush, bar);
                }
                g.FillEllipse(cutoutBrush, 6.75f, 10.55f, 2.5f, 2.5f);
                break;

            case StatusBadgeKind.Disconnected:
                // Outlined valet tag with bold diagonal slash clipped cleanly inside the tag outline.
                using (var clipRegion = new Region(outlinePath))
                using (var prev = g.Clip)
                {
                    g.Clip = clipRegion;
                    using (var slashPen = new Pen(palette.Main, 1.85f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {
                        g.DrawLine(slashPen, 2.2f, 13.8f, 13.8f, 2.2f);
                    }
                    g.Clip = prev;
                }
                g.DrawPath(mainPen, outlinePath);
                break;
        }

        return bmp;
    }

    private readonly struct TrayPalette
    {
        public readonly Color Main;
        public readonly Color Cutout;
        public readonly Color Trim;
        public TrayPalette(Color main, Color cutout, Color trim) { Main = main; Cutout = cutout; Trim = trim; }
    }

    private static TrayPalette ResolvePalette(StatusBadgeKind badge, TaskbarTheme theme)
    {
        if (theme == TaskbarTheme.HighContrast)
        {
            var fg = ToDrawingColor(System.Windows.SystemColors.WindowTextColor);
            var bg = ToDrawingColor(System.Windows.SystemColors.WindowColor);
            var accent = ToDrawingColor(System.Windows.SystemColors.HotTrackColor);
            var main = badge == StatusBadgeKind.ParkedOff || badge == StatusBadgeKind.Busy || badge == StatusBadgeKind.Error
                ? accent
                : fg;
            return new TrayPalette(main, bg, bg);
        }

        if (theme == TaskbarTheme.Light)
        {
            return badge switch
            {
                StatusBadgeKind.ParkedOff => new TrayPalette(Color.FromArgb(11, 94, 115), Color.White, Color.FromArgb(232, 188, 102)),
                StatusBadgeKind.TurningOff => new TrayPalette(Color.FromArgb(35, 75, 130), Color.White, Color.White),
                StatusBadgeKind.Busy => new TrayPalette(Color.FromArgb(67, 57, 158), Color.White, Color.White),
                StatusBadgeKind.Warning => new TrayPalette(Color.FromArgb(166, 68, 0), Color.White, Color.White),
                StatusBadgeKind.Error => new TrayPalette(Color.FromArgb(166, 28, 28), Color.White, Color.White),
                StatusBadgeKind.Disconnected => new TrayPalette(Color.FromArgb(77, 92, 112), Color.White, Color.White),
                _ => new TrayPalette(Color.FromArgb(29, 59, 115), Color.White, Color.FromArgb(232, 188, 102)),
            };
        }

        // Dark taskbar (Windows 11 default): high-luminance foregrounds with deep navy cutouts for filled states.
        var darkCut = Color.FromArgb(14, 23, 38);
        return badge switch
        {
            StatusBadgeKind.ParkedOff => new TrayPalette(Color.FromArgb(92, 212, 238), darkCut, darkCut),
            StatusBadgeKind.TurningOff => new TrayPalette(Color.FromArgb(141, 192, 245), darkCut, darkCut),
            StatusBadgeKind.Busy => new TrayPalette(Color.FromArgb(190, 184, 255), darkCut, darkCut),
            StatusBadgeKind.Warning => new TrayPalette(Color.FromArgb(255, 176, 103), darkCut, darkCut),
            StatusBadgeKind.Error => new TrayPalette(Color.FromArgb(255, 134, 124), darkCut, darkCut),
            StatusBadgeKind.Disconnected => new TrayPalette(Color.FromArgb(184, 196, 214), darkCut, darkCut),
            _ => new TrayPalette(Color.FromArgb(166, 196, 255), darkCut, Color.FromArgb(242, 203, 120)),
        };
    }

    private static void DrawBoldP(Graphics g, Brush brush)
    {
        // Optically centered bold geometric P (matches redrawn 16px Valet Tag micro grid)
        using var pPath = new GraphicsPath(FillMode.Alternate);
        pPath.AddLine(4.5f, 4.2f, 9.5f, 4.2f);
        pPath.AddArc(7.0f, 4.2f, 5.0f, 5.0f, -90f, 180f);
        pPath.AddLine(9.5f, 9.2f, 6.5f, 9.2f);
        pPath.AddLine(6.5f, 9.2f, 6.5f, 12.1f);
        pPath.AddLine(6.5f, 12.1f, 4.5f, 12.1f);
        pPath.CloseFigure();

        // Inner counter cutout
        pPath.StartFigure();
        pPath.AddLine(6.5f, 5.7f, 9.0f, 5.7f);
        pPath.AddArc(8.0f, 5.7f, 2.0f, 2.0f, -90f, 180f);
        pPath.AddLine(9.0f, 7.7f, 6.5f, 7.7f);
        pPath.CloseFigure();

        g.FillPath(brush, pPath);
    }

    private static GraphicsPath CreateTagPath(float left, float top, float right, float bottom, float chamfer, float bottomRadius)
    {
        var path = new GraphicsPath();
        var d = bottomRadius * 2f;
        path.AddLine(left + chamfer, top, right - chamfer, top);
        path.AddLine(right - chamfer, top, right, top + chamfer);
        path.AddLine(right, top + chamfer, right, bottom - bottomRadius);
        path.AddArc(right - d, bottom - d, d, d, 0f, 90f);
        path.AddLine(right - bottomRadius, bottom, left + bottomRadius, bottom);
        path.AddArc(left, bottom - d, d, d, 90f, 90f);
        path.AddLine(left, bottom - bottomRadius, left, top + chamfer);
        path.CloseFigure();
        return path;
    }

    private static GraphicsPath CreateRoundedRect(float x, float y, float w, float h, float r)
    {
        var path = new GraphicsPath();
        var d = Math.Min(r * 2f, Math.Min(w, h));
        path.AddArc(x, y, d, d, 180f, 90f);
        path.AddArc(x + w - d, y, d, d, 270f, 90f);
        path.AddArc(x + w - d, y + h - d, d, d, 0f, 90f);
        path.AddArc(x, y + h - d, d, d, 90f, 90f);
        path.CloseFigure();
        return path;
    }

    private static Color ToDrawingColor(System.Windows.Media.Color c) => Color.FromArgb(c.A, c.R, c.G, c.B);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);
}
