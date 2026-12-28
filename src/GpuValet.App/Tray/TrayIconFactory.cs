using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using GpuValet.App.Copy;

namespace GpuValet.App.Tray;

/// <summary>
/// Renders distinct geometric state icons for the notification area so state is never shown by colour alone.
/// Uses an original cool-slate/indigo palette with zero NVIDIA green or third-party logos.
/// </summary>
internal static class TrayIconFactory
{
    public static Icon CreateIcon(StatusBadgeKind badge, int size = 32)
    {
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            var bgColor = badge switch
            {
                StatusBadgeKind.ParkedOff => Color.FromArgb(14, 90, 106),
                StatusBadgeKind.TurningOff => Color.FromArgb(41, 77, 122),
                StatusBadgeKind.Busy => Color.FromArgb(63, 55, 143),
                StatusBadgeKind.Warning => Color.FromArgb(154, 91, 0),
                StatusBadgeKind.Error => Color.FromArgb(176, 35, 24),
                StatusBadgeKind.Disconnected => Color.FromArgb(80, 92, 108),
                _ => Color.FromArgb(34, 79, 163),
            };

            var inset = Math.Max(1, size / 16);
            var rect = new Rectangle(inset, inset, size - (inset * 2) - 1, size - (inset * 2) - 1);
            using var bgPath = CreateRoundedRect(rect, size / 4);
            using var bgBrush = new SolidBrush(bgColor);
            using var borderPen = new Pen(Color.FromArgb(220, 255, 255, 255), Math.Max(1f, size / 16f));
            g.FillPath(bgBrush, bgPath);
            g.DrawPath(borderPen, bgPath);

            using var fgBrush = new SolidBrush(Color.White);
            using var fgPen = new Pen(Color.White, Math.Max(2f, size / 11f))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
            };

            switch (badge)
            {
                case StatusBadgeKind.ParkedOff:
                    // Distinct bold "P" parking mark + horizontal sleep bar beneath.
                    DrawParkingGlyph(g, size, fgPen);
                    g.DrawLine(fgPen, size * 0.28f, size * 0.78f, size * 0.72f, size * 0.78f);
                    break;

                case StatusBadgeKind.TurningOff:
                    // Half-filled ring showing transition (distinct from Off).
                    var ring = new RectangleF(size * 0.25f, size * 0.25f, size * 0.50f, size * 0.50f);
                    g.DrawEllipse(fgPen, ring);
                    g.FillPie(fgBrush, ring.X, ring.Y, ring.Width, ring.Height, 90, 180);
                    break;

                case StatusBadgeKind.Busy:
                    // Two crisp progress chevrons.
                    DrawChevron(g, size * 0.30f, size * 0.50f, size * 0.16f, fgPen);
                    DrawChevron(g, size * 0.54f, size * 0.50f, size * 0.16f, fgPen);
                    break;

                case StatusBadgeKind.Warning:
                    // Exclamation triangle mark.
                    g.DrawLine(fgPen, size * 0.50f, size * 0.24f, size * 0.50f, size * 0.58f);
                    g.FillEllipse(fgBrush, size * 0.44f, size * 0.68f, size * 0.12f, size * 0.12f);
                    break;

                case StatusBadgeKind.Error:
                    // Crisp X mark.
                    g.DrawLine(fgPen, size * 0.30f, size * 0.30f, size * 0.70f, size * 0.70f);
                    g.DrawLine(fgPen, size * 0.70f, size * 0.30f, size * 0.30f, size * 0.70f);
                    break;

                case StatusBadgeKind.Disconnected:
                    // Slashed circle mark.
                    g.DrawEllipse(fgPen, size * 0.26f, size * 0.26f, size * 0.48f, size * 0.48f);
                    g.DrawLine(fgPen, size * 0.24f, size * 0.76f, size * 0.76f, size * 0.24f);
                    break;

                default:
                    // Active GPU: crisp solid center dot inside open ring.
                    g.FillEllipse(fgBrush, size * 0.34f, size * 0.34f, size * 0.32f, size * 0.32f);
                    break;
            }
        }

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

    private static void DrawParkingGlyph(Graphics g, int size, Pen pen)
    {
        g.DrawLine(pen, size * 0.34f, size * 0.22f, size * 0.34f, size * 0.64f);
        g.DrawArc(pen, size * 0.34f, size * 0.22f, size * 0.32f, size * 0.24f, -90, 180);
        g.DrawLine(pen, size * 0.34f, size * 0.22f, size * 0.50f, size * 0.22f);
        g.DrawLine(pen, size * 0.34f, size * 0.46f, size * 0.50f, size * 0.46f);
    }

    private static void DrawChevron(Graphics g, float x, float cy, float halfH, Pen pen)
    {
        g.DrawLine(pen, x, cy - halfH, x + halfH, cy);
        g.DrawLine(pen, x + halfH, cy, x, cy + halfH);
    }

    private static GraphicsPath CreateRoundedRect(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        var d = radius * 2;
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr handle);
}
