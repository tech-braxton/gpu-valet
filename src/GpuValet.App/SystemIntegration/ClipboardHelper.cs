using System.Runtime.InteropServices;
using System.Windows;

namespace GpuValet.App.SystemIntegration;

internal static class ClipboardHelper
{
    /// <summary>Copies, and says how it went. Another program can hold the clipboard for a moment.</summary>
    public static string Copy(string text, string what)
    {
        try
        {
            Clipboard.SetText(text);
            return $"{what} copied.";
        }
        catch (ExternalException)
        {
            return $"{what} not copied, because another app is using the clipboard. Try again.";
        }
    }
}
