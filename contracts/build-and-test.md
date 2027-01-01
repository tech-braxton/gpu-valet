# Build, command line, setup and machine tests

## 1. Driver hashes in the service

`GpuValet.Core` is compiled with one generated file. MSBuild property **`GpuValetPins`** is its absolute path.

```csharp
namespace GpuValet.Core;
internal static class DriverPins
{
    public const GpuValet.Contracts.SigningRoute Route = GpuValet.Contracts.SigningRoute.LocalCertificate;
    public const string Inf = "...";      // SHA-256, 64 uppercase hex digits
    public const string Dll = "...";
    public const string Catalog = "...";  // as shipped: signed for route A, unsigned for route B
}
```

- Without the property, Core uses its own `DriverPins.Default.cs`: route `Test` and empty hashes. The service then runs, but every
  `Park` and `StartTrial` is refused with `SignatureProblem`. A release job must fail if the route is `Test`.
- The order in a build is: driver, catalog, (route A: sign and timestamp the catalog), pins, service, sign the programs, installer.
- The package is installed in `{app}\driver`. The service never installs from there. It copies the files to an admin-only folder
  below the data folder, and checks the copies.
- Route B: signing changes the catalog, so its shipped hash is checked before signing. The service then saves the hash of the signed
  catalog in its admin-only folder. For each later use it checks that hash, and the INF and DLL against the pins again.

## 2. `valetctl`

`status`, `check`, `trial`, `park`, `back`, `pause`, `wakes`, `diagnostics`, `recover`

| Option | Meaning |
|---|---|
| `--json` | One JSON object on standard output and nothing else there. Progress goes to standard error. |
| `--no-wait` | Return as soon as the operation has started. Without it, wait for the end. |
| `trial --accept <n>` | The user has read version *n* of the consent text. Without it, show the text and ask. If nobody can answer, refuse. |
| `wakes --on` | Switch wake tracking on. |
| `wakes --off` | Switch wake tracking off, keeping earlier results. |
| `wakes --reset` | Start the wake count anew, without changing whether tracking is on. At most one of `--on`, `--off`, `--reset`. |

```json
{ "ok": true, "exitCode": 0, "refusal": "None", "outcome": "Succeeded", "data": { } }
```

`refusal` and `outcome` use the words of `Vocabulary.cs`. `data` is the contract object of the last answer: `Readiness` for `check`,
`Diagnostics` for `diagnostics`, `WakeReport` for `wakes`, nothing for `recover`, `wakes --on`, `wakes --off` and `wakes --reset`, and `Status` for the rest. It is left out if there is none.

| Exit code | Meaning |
|---|---|
| 0 | Done, or there was nothing to do |
| 1 | Failed, cancelled or interrupted |
| 2 | Wrong use of the command line |
| 3 | Refused; see `refusal` |
| 4 | Windows has to restart. Run it again afterwards. |
| 5 | The service cannot be reached |
| 6 | Busy |
| 7 | Needs administrator rights (`recover`) |
| 8 | The trial ended normally, but the verdict is not `Works` |

**`recover`** asks the service first if it runs (`BringBack`, or `CancelTrial` during a trial). If that does not lead to `Normal`, it
does the work itself, holding both locks. It also removes every certificate of ours. 0 means: the original drivers are confirmed
back, and no package or trusted certificate of ours is left. The service reads the saved state again before each operation and after
somebody else held the lock.

## 3. Setup

- **Closing the app:** `GpuValet.exe --exit` asks the running app in this session to exit, through the event `Names.AppExitEvent`,
  and waits up to 10 seconds. It returns 0 if none is left. Administrators may ask too, as setup can run under another account. The app then exits without questions, also during a trial, and never
  changes the GPU. Files that are still in use, such as by another signed-in user, make setup stop and say so.
- **Upgrade and uninstall:** close the app, run `valetctl recover`, and go on only with exit code 0. With 4, ask for a restart and
  another try, and with 6 for another try in a minute. With anything else, stop, change nothing, and start the app again if it was running. A damaged `GpuValet.exe` that
  cannot start does not stop either of them.
- **If the service cannot be set up** after the files are copied, setup says so on its last page and ends with exit code 20.
- **Service recovery:** Windows restarts the service 5 seconds after each failure.
- **Start with Windows** is a choice in setup: `HKLM\...\Run`, `"{app}\GpuValet.exe" --tray`. The app has no switch of its own. It
  links to *Settings > Apps > Startup*.
- Removing the program also removes the data folder. If the user keeps the logs, only `service.log` stays.

## 4. Machine-test build

MSBuild property **`GpuValetMachineTest=true`**, for `Core`, `Service` and `Cli`. All its code is in `src/GpuValet.Core/MachineTest/`,
and that folder is **not compiled** otherwise. The version text then ends in `-machinetest`, and the program contains the text
`GPUVALET-MACHINE-TEST`. The release job fails if it finds either. The service refuses to start in this build unless the machine-wide
environment variable `GPUVALET_MACHINE_TEST` is `1`.

**Faked:** which devices count as the card (compatible IDs `ROOT\GpuValetTest&CC_0300` and `&CC_0403` instead of `PCI\VEN_10DE`), the
laptop, Windows version, Smart App Control and NVIDIA driver checks, waking the GPU, the state of the slot, the battery, and
the waiting times of the trial (3 s off, 1 s after each call).

**Never faked:** hashes, signing, certificates, trust, driver installation, which driver runs, removing the package, saved state,
locks, pipe and permissions.

Hooks are files in `%ProgramData%\GpuValet\machine-test\`:

| File | Effect |
|---|---|
| `pause-at-<point>` | At that point the service creates `reached-<point>`, and goes on when the pause file is gone, after 120 s at most |
| `fail-at-<point>` | That point fails, each time, until the file is gone. For `valetctl recover` too. |
| `unclean-start` | Windows counts as not shut down properly |
| `slot-stays-awake` | The slot never sleeps, so the trial ends with `DoesNotWork` |

Points, in order: `state-saved`, `key-made` (route B), `trust-added`, `first-swapped`, `all-swapped`, `trust-removed`, `parked`; and
`restore-started`, `gpu-restored`, `package-removed`, `restored`.
A trial reaches the same points, `parked` included, with `keepParked` false.

Hook files must belong to the Administrators group or SYSTEM, because
the service removes anything else from its data folder when it starts.

After the service is killed and started again: in `Parked` it stays parked, as Windows itself did not crash. In every other phase,
and during a trial, it brings the GPU back.

The driver keeps a device on for longer in the first 5 minutes after Windows started, so tests that wait for sleep first wait until
Windows has been on for 330 seconds.
