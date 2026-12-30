using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

// Never from the folder of the program, where somebody could have planted one.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace GpuValet.Core.Windows;

/// <summary>Windows functions that .NET Framework does not have. Declared once, used by the classes in this folder.</summary>
internal static class Native
{
    /// <summary>System programs are always started by their full path.</summary>
    public static string System32(string file) => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), file);
    public static string InfFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF");

    // ---- kernel32
    public const uint MoveReplaceExisting = 1, MoveWriteThrough = 8;
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool MoveFileExW(string from, string to, uint flags);
    [DllImport("kernel32.dll")]
    public static extern ulong GetTickCount64();
    [DllImport("kernel32.dll")]
    public static extern uint SetThreadExecutionState(uint flags);

    [StructLayout(LayoutKind.Sequential)]
    public struct PowerStatus { public byte AcLine, BatteryFlag, BatteryPercent, SystemFlag; public int LifeTime, FullLifeTime; }
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetSystemPowerStatus(out PowerStatus status);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle device, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);

    // ---- files by handle
    public const uint Delete = 0x10000, ReadControl = 0x20000, WriteDac = 0x40000, ReadAttributes = 0x80;
    [StructLayout(LayoutKind.Sequential)]
    public struct FileInformation
    {
        public FileAttributes Attributes;
        public uint Created, Created2, Accessed, Accessed2, Written, Written2;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    public static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, out FileInformation information);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, int what, byte[] data, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CreateDirectoryW(string path, ref SecurityAttributes security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    public static extern uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle file, StringBuilder path, uint length, uint flags);
    /// <summary>Unlike SetSecurityInfo and .NET's SetAccessControl, this changes the one object only and never its children.</summary>
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetKernelObjectSecurity(Microsoft.Win32.SafeHandles.SafeFileHandle file, uint what, byte[] descriptor);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetKernelObjectSecurity(Microsoft.Win32.SafeHandles.SafeFileHandle file, uint what, byte[]? descriptor, int size, out int needed);

    [DllImport("ntdll.dll")]
    public static extern int NtQuerySystemInformation(int what, IntPtr buffer, int size, out int needed);

    // ---- cfgmgr32
    [StructLayout(LayoutKind.Sequential)]
    public struct PropertyKey
    {
        public PropertyKey(string set, uint id) => (Set, Id) = (new Guid(set), id);
        public PropertyKey(Guid set, uint id) => (Set, Id) = (set, id);
        public Guid Set;
        public uint Id;
    }
    public const uint LocatePhantom = 1;
    public const uint BufferSmall = 0x1A;
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern uint CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern uint CM_Get_DevNode_PropertyW(uint node, ref PropertyKey key, out uint type, byte[] data, ref uint size, uint flags);
    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    public static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern uint CM_Get_Device_IDW(uint node, StringBuilder id, uint length, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern uint CM_Get_Device_ID_List_SizeW(out uint length, string filter, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern uint CM_Get_Device_ID_ListW(string filter, byte[] ids, uint length, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern uint CM_Get_Device_Interface_List_SizeW(out uint length, ref Guid kind, string? device, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern uint CM_Get_Device_Interface_ListW(ref Guid kind, string? device, [Out] char[] list, uint length, uint flags);

    // ---- newdev, setupapi
    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr window, string hardwareId, string inf, uint flags, [MarshalAs(UnmanagedType.Bool)] out bool restart);

    [StructLayout(LayoutKind.Sequential)]
    public sealed class DevInfo { public int Size = Marshal.SizeOf(typeof(DevInfo)); public Guid Class; public uint Inst; public IntPtr Reserved; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public sealed class InstallParams
    {
        public int Size = Marshal.SizeOf(typeof(InstallParams));
        public uint Flags, FlagsEx;
        public IntPtr Window, Handler, Context, Queue, ClassReserved;
        public uint Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Path = "";
    }
    [DllImport("setupapi.dll", SetLastError = true, ExactSpelling = true)]
    public static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr cls, IntPtr window);
    [DllImport("setupapi.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetupDiOpenDeviceInfoW(IntPtr set, string id, IntPtr window, uint flags, [In, Out] DevInfo device);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetupDiGetDeviceInstallParamsW(IntPtr set, DevInfo device, [In, Out] InstallParams p);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetupDiSetDeviceInstallParamsW(IntPtr set, DevInfo device, InstallParams p);
    [DllImport("setupapi.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetupDiBuildDriverInfoList(IntPtr set, [In, Out] DevInfo device, uint type);
    [DllImport("setupapi.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetupDiCallClassInstaller(uint function, IntPtr set, [In, Out] DevInfo device);
    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetupGetInfDriverStoreLocationW(string inf, IntPtr platform, string? locale, StringBuilder path, int size, IntPtr needed);

    // ---- services
    [StructLayout(LayoutKind.Sequential)]
    public struct ServiceConfig
    {
        public uint ServiceType, StartType, ErrorControl;
        public IntPtr BinaryPath, LoadOrderGroup;
        public uint TagId;
        public IntPtr Dependencies, StartName, DisplayName;
    }
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern IntPtr OpenServiceW(IntPtr manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryServiceConfigW(IntPtr service, IntPtr config, int size, out int needed);
    [StructLayout(LayoutKind.Sequential)]
    public struct FailureActions { public uint ResetSeconds; public IntPtr RebootMessage, Command; public uint Count; public IntPtr Actions; }
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryServiceConfig2W(IntPtr service, uint what, IntPtr buffer, int size, out int needed);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseServiceHandle(IntPtr handle);

    // ---- pipe
    [StructLayout(LayoutKind.Sequential)]
    public struct SecurityAttributes { public int Length; public IntPtr Descriptor; [MarshalAs(UnmanagedType.Bool)] public bool Inherit; }
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern Microsoft.Win32.SafeHandles.SafePipeHandle CreateNamedPipeW(string name, uint openMode, uint pipeMode, uint maxInstances,
        uint outBuffer, uint inBuffer, uint timeout, ref SecurityAttributes security);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);

    // ---- signatures
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public sealed class WinTrustFile
    {
        public int Size = Marshal.SizeOf(typeof(WinTrustFile));
        [MarshalAs(UnmanagedType.LPWStr)] public string Path = "";
        public IntPtr File, KnownSubject;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public sealed class WinTrustData
    {
        public int Size = Marshal.SizeOf(typeof(WinTrustData));
        public IntPtr PolicyCallback, SipClient;
        public uint UiChoice, RevocationChecks, UnionChoice;
        public IntPtr File;
        public uint StateAction;
        public IntPtr StateData, UrlReference;
        public uint ProviderFlags, UiContext;
        public IntPtr SignatureSettings;
    }
    [DllImport("wintrust.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern uint WinVerifyTrust(IntPtr window, [MarshalAs(UnmanagedType.LPStruct)] Guid action, WinTrustData data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DigitalSignInfo
    {
        public int Size;
        public uint SubjectChoice;
        [MarshalAs(UnmanagedType.LPWStr)] public string FileName;
        public uint SigningCertChoice;
        public IntPtr SigningCert;
        [MarshalAs(UnmanagedType.LPWStr)] public string? TimestampUrl;
        public uint AdditionalCertChoice;
        public IntPtr SignExtInfo;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DigitalSignExtendedInfo
    {
        public int Size;
        public uint AttrFlags;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Description;
        [MarshalAs(UnmanagedType.LPWStr)] public string? MoreInfoLocation;
        [MarshalAs(UnmanagedType.LPStr)] public string HashAlgorithm;
        [MarshalAs(UnmanagedType.LPWStr)] public string? SigningCertDisplayString;
        public IntPtr AdditionalCertStore, Authenticated, Unauthenticated;
    }
    [DllImport("cryptui.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CryptUIWizDigitalSign(uint flags, IntPtr parent, string? title, ref DigitalSignInfo info, out IntPtr context);
    [DllImport("cryptui.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CryptUIWizFreeDigitalSignContext(IntPtr context);
}
