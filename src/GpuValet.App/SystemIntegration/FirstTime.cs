using System;
using System.IO;
using System.Security;
using Microsoft.Win32;

namespace GpuValet.App.SystemIntegration;

/// <summary>Remembers, for this Windows user, that something was explained once. The app keeps nothing else.</summary>
internal sealed class FirstTime
{
    private readonly string _keyPath;
    public FirstTime(string keyPath = @"Software\GpuValet") => _keyPath = keyPath;

    /// <summary>True only the first time. If Windows does not let it remember, rather false than the same message each day.</summary>
    public bool Is(string what)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(_keyPath);
            if (key == null || key.GetValue(what) != null) return false;
            key.SetValue(what, 1, RegistryValueKind.DWord);
            return true;
        }
        catch (Exception e) when (e is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
