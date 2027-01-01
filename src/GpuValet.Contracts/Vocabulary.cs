namespace GpuValet.Contracts;

// These names travel over the pipe as text. Renaming one is a change of the contract.

public enum Command
{
    GetStatus, Subscribe, GetReadiness, GetGpuUsers, GetDiagnostics, GetWakes,
    StartTrial, CancelTrial, Park, BringBack, PauseForUpdate,
    /// <summary>Starts the wake count anew. Keeps the tracking switch as it is.</summary>
    ResetWakes,
    /// <summary>Turns wake tracking on. Accepted in every state; harmless if already on.</summary>
    TrackWakes,
    /// <summary>Turns wake tracking off, keeping what was counted. Accepted in every state; harmless if already off.</summary>
    StopTrackingWakes,
}

public enum ServiceState
{
    /// <summary>The original drivers are on.</summary>
    Normal,
    Trial,
    Parking,
    Parked,
    /// <summary>Something, such as an NVIDIA update, replaced the parked driver. The GPU may be using power.</summary>
    Replaced,
    BringingBack,
    /// <summary>Windows has to restart before anything else can happen.</summary>
    RestartNeeded,
    /// <summary>The GPU could not be brought back, and a restart did not help.</summary>
    NeedsAttention,
}

/// <summary>What is known about the power of a parked GPU. None in every other state.</summary>
public enum ParkedDetail
{
    None,
    TurningOff,
    /// <summary>Windows reports the GPU and its slot asleep.</summary>
    Off,
    Unknown,
}

public enum Refusal
{
    None,
    /// <summary>The message broke the protocol.</summary>
    BadRequest,
    UnsupportedVersion,
    /// <summary>The readiness check found something that blocks this. Ask for it to see what.</summary>
    NotReady,
    TrialNeeded,
    /// <summary>The consent text that was shown is not the current one.</summary>
    ConsentNeeded,
    GpuInUse,
    DisplayAttached,
    /// <summary>Another operation is running, in GPU Valet or in BladeEco.</summary>
    Busy,
    RestartNeeded,
    /// <summary>BladeEco has the GPU off.</summary>
    OtherAppActive,
    /// <summary>The driver files are not the ones this version was built with, or could not be signed.</summary>
    SignatureProblem,
    /// <summary>There is nothing to do: already parked, not parked, or no trial to cancel.</summary>
    NothingToDo,
    Failed,
}

public enum OperationKind { None, Trial, Park, BringBack, PauseForUpdate, Recovery }

public enum OperationStep
{
    None, Checking, WakingGpu, Preparing, SwappingDriver, WaitingForPowerOff,
    /// <summary>Trial: does the parked GPU stay off by itself?</summary>
    WatchingSleep,
    /// <summary>Trial: does it stay off when a program calls it?</summary>
    CallingGpu,
    RestoringDriver, Confirming,
}

public enum Outcome
{
    None, Succeeded, Failed, Cancelled, RestartNeeded,
    /// <summary>The service or Windows stopped half-way.</summary>
    Interrupted,
}

public enum TrialVerdict
{
    None, Works, DoesNotWork, Unclear,
    /// <summary>The trial stopped before there was an answer.</summary>
    NoAnswer,
}

public enum FirmwareHint { Unknown, LooksSupported, LooksUnsupported }

public enum Severity
{
    /// <summary>Good to know. Blocks nothing.</summary>
    Notice,
    BlocksTrial,
    /// <summary>Blocks parking and the trial.</summary>
    BlocksParking,
}

public enum ReadinessCode
{
    UnsupportedWindows, NotLaptop, NoNvidiaGpu, SeveralNvidiaGpus, NotNvidiaDriver, DeviceNotWorking,
    OriginalPackageMissing, SmartAppControlOn, DisplayOnGpu, OtherAppActive, RestartPending, JustStarted,
    AppsUsingGpu, TaskManagerOpen, UsbControllerOnGpu,
    DriverFilesChanged, TrialNeeded,
    /// <summary>The NVIDIA driver did not say which programs use the GPU, so it may be in use.</summary>
    GpuUsersUnknown,
}

/// <summary>How the driver of this build is signed. Fixed at build time.</summary>
public enum SigningRoute
{
    /// <summary>A build for tests. Never released.</summary>
    Test,
    /// <summary>Route B: this PC signs it once.</summary>
    LocalCertificate,
    /// <summary>Route A.</summary>
    PublicCertificate,
}
