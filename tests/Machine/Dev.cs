using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
public static class Dev {
    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr hwnd, string hardwareId, string inf, uint flags, out bool reboot);
    // INSTALLFLAG_FORCE | INSTALLFLAG_NONINTERACTIVE: a prompt becomes an error.
    public static uint Install(string hardwareId, string inf) {
        bool reboot;
        return UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, hardwareId, inf, 5, out reboot) ? 0 : unchecked((uint)Marshal.GetLastWin32Error());
    }
    [StructLayout(LayoutKind.Sequential)] struct Data { public int Size; public Guid Class; public uint Inst; public IntPtr Reserved; }
    [DllImport("setupapi.dll", SetLastError = true)] static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid cls, IntPtr hwnd);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiCreateDeviceInfoW(IntPtr set, string name, ref Guid cls, string desc, IntPtr hwnd, uint flags, ref Data d);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, ref Data d, uint prop, byte[] buf, uint size);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiCallClassInstaller(uint function, IntPtr set, ref Data d);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool SetupDiGetDeviceInstanceIdW(IntPtr set, ref Data d, StringBuilder id, int size, IntPtr needed);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    public static string Create(string[] hardwareIds, string[] compatibleIds) {
        Guid cls = new Guid("4d36e97d-e325-11ce-bfc1-08002be10318");
        IntPtr set = SetupDiCreateDeviceInfoList(ref cls, IntPtr.Zero);
        Data d = new Data(); d.Size = Marshal.SizeOf(typeof(Data));
        byte[] ids = Encoding.Unicode.GetBytes(string.Join("\0", hardwareIds) + "\0\0");
        byte[] more = Encoding.Unicode.GetBytes(string.Join("\0", compatibleIds) + "\0\0");
        StringBuilder id = new StringBuilder(300);
        try {
            if (!SetupDiCreateDeviceInfoW(set, "GPUVALETTEST", ref cls, null, IntPtr.Zero, 1, ref d) ||
                !SetupDiSetDeviceRegistryPropertyW(set, ref d, 1, ids, (uint)ids.Length) ||
                !SetupDiSetDeviceRegistryPropertyW(set, ref d, 2, more, (uint)more.Length) ||
                !SetupDiCallClassInstaller(0x19, set, ref d) ||
                !SetupDiGetDeviceInstanceIdW(set, ref d, id, id.Capacity, IntPtr.Zero)) throw new Win32Exception();
            return id.ToString();
        } finally { SetupDiDestroyDeviceInfoList(set); }
    }
}
