using System;

namespace GpuValet.Contracts;

/// <summary>Every name that more than one part, or Windows itself, needs to agree on.</summary>
public static class Names
{
    public const string Product = "GPU Valet";
    public const string ServiceName = "GpuValet";

    /// <summary>Without the \\.\pipe\ prefix, as NamedPipeServerStream wants it.</summary>
    public const string PipeName = "GpuValet.v1";
    /// <summary>For the fake service only. The released app must not be able to use it.</summary>
    public const string FakePipeName = "GpuValet.Fake.v1";

    public const string EngineLock = @"Global\GpuValetEngineLock";
    /// <summary>BladeEco's lock. Take it as well as our own: both apps can be on one PC.</summary>
    public const string BladeEcoLock = @"Global\BladeEcoEngineLock";

    /// <summary>Below %ProgramFiles%.</summary>
    public const string ProgramFolder = "GPU Valet";
    /// <summary>Below %ProgramData%.</summary>
    public const string DataFolder = "GpuValet";

    public const string DriverName = "GpuValetPark";
    public const string DriverInf = DriverName + ".inf";
    public const string DriverDll = DriverName + ".dll";
    public const string DriverCatalog = DriverName + ".cat";

    /// <summary>Signing route B only. See SPEC.md, section 7.</summary>
    public const string LocalCertificateSubject = "CN=GPU Valet local driver (this PC only)";

    /// <summary>Device properties set by GpuValetPark.c.</summary>
    public static readonly Guid DriverPropertySet = new("595893f7-ff11-4ef7-8ef0-6e0cecacd73a");
    /// <summary>NTSTATUS of the idle settings; 0 = accepted.</summary>
    public const int DriverPropertyIdleStatus = 2;
    /// <summary>How many extra off/on cycles the driver has done.</summary>
    public const int DriverPropertyCycleCount = 3;

    /// <summary>Held by the app while it runs, once per session.</summary>
    public const string AppMutex = @"Local\GpuValet.App.v1";
    /// <summary>Set by "GpuValet.exe --exit". The running app then exits, without questions.</summary>
    public const string AppExitEvent = @"Local\GpuValet.App.Exit.v1";

    /// <summary>AppId of the installer.</summary>
    public const string InstallerAppId = "{335a6f4a-0429-49f0-8395-c5279423b59f}";
}
