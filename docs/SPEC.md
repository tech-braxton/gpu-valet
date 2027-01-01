# GPU Valet: specification

Status: approved 28 December 2026. Phase 0 is done; its results are in section 7.

GPU Valet is a standalone Windows 11 app that parks a laptop's NVIDIA GPU so that it uses no power, and brings it back
when you ask. It is the Park feature of BladeEco, rebuilt for the public. Eject, the boot loader and everything about
Secure Boot stay behind in BladeEco.

Reference code: BladeEco at commit `e13ea9a`, mainly `files/ParkCommon.ps1`, the Park part of `files/BladeIGPUMode.ps1`,
`driver/` and `tests/Test-ParkedDriver.ps1`. Where this spec is silent, the behaviour of that code is the requirement.

## 1. Decisions

| Topic | Decision |
|---|---|
| Name | GPU Valet. The two actions are **Park** and **Bring back**. |
| License, repository | MIT, new repository `gpu-valet`. Private until the beta is ready, then public. |
| Platform | Windows 11 x64 laptops with exactly one NVIDIA GPU |
| Technology | C# and WPF on .NET Framework 4.8, C for the driver |
| Dependencies | No third-party binaries at run time. Fewer files to sign and trust, and no DLLs to plant. |
| Installer | Inno Setup |
| Signing | Route A with Azure Artifact Signing for releases, Route B until then. See section 7. |
| Network | The first release makes no network connections of its own |

Not planned: AMD GPUs, desktops, external GPUs, Arm, overclocking, fan control, anything in the boot chain.

## 2. Features

**First release**

1. Readiness check: says in plain words what is in the way. Changes nothing.
2. Firmware pre-check: *looks supported*, *unknown* or *looks unsupported*. Advice only; the trial decides.
3. Guided trial: about 3 minutes. Always brings the GPU back.
4. Park and Bring back, from the window, the tray and the command line.
5. The apps that are using the GPU, with an offer to close the ones the user picks.
6. Pause for NVIDIA update: brings the GPU back, and offers to park again once the update is finished.
7. Notices when an update has replaced the parked driver, and offers to park again.
8. Recovery: automatic after a crash, and one button or command by hand.
9. Diagnostics file, shown to the user before it is saved. Never sent anywhere.
10. Compatibility report: opens a filled-in GitHub issue in the browser. The user decides whether to post it.
11. Wake count (off by default): how often the GPU is turned on, normally and parked, and by what, when the user switches it on.

**Later:** automatic parking on battery (off by default, never closes apps), a "this game needs the GPU" prompt, battery
history, update notices, winget, translations.

Automatic parking waits because each switch carries a small risk of a freeze: some firmware waits for the GPU without
a time limit.

## 3. Parts

| Part | Runs as | Does |
|---|---|---|
| `GpuValetService.exe` | SYSTEM, starts with Windows | The only part that changes the PC |
| `GpuValet.exe` | The user, **not** elevated | Window and tray |
| `valetctl.exe` | The user; elevated for `recover` | Command line |
| `GpuValetPark.dll` | Windows' user-mode driver host | The parked driver. Lets the device sleep, does nothing else. |

```
contracts/   protocol, state format and threat model          coordinator
src/GpuValet.Contracts                                        coordinator
src/GpuValet.Core, .Service, .Cli     tests/Core.Tests        Engine
driver/  installer/  build/  .github/  tests/Machine          Platform
src/GpuValet.App, .FakeService   tests/App.Tests   docs/user  App
```

## 4. Names

| Item | Value |
|---|---|
| Service, pipe | `GpuValet`, `\\.\pipe\GpuValet.v1` |
| Program folder | `%ProgramFiles%\GPU Valet` |
| Data folder | `%ProgramData%\GpuValet` (SYSTEM and Administrators write, Users read, except for the state files) |
| Driver package | `GpuValetPark.inf`, `.dll`, `.cat` |
| Device name | `NVIDIA GPU (parked by GPU Valet)`, and the same pattern for audio and other functions |
| Local certificate | `CN=GPU Valet local driver (this PC only)` |

GUIDs are generated in Phase 0. None is reused from BladeEco, because both apps can be on one PC.

## 5. Service commands

Length-prefixed UTF-8 JSON, at most 64 KB per message, version 1.

| Command | Argument | Changes the PC |
|---|---|---|
| `GetStatus`, `Subscribe` | none | No |
| `GetReadiness` | none | No, but it can wake the GPU |
| `GetGpuUsers` | none | No, but it can wake the GPU |
| `GetDiagnostics` | none | No |
| `GetWakes` | none | No |
| `ResetWakes` | none | No. It deletes the wake count, without changing the switch |
| `TrackWakes` | none | No. Switches wake tracking on and starts its trace session |
| `StopTrackingWakes` | none | No. Switches wake tracking off and stops its trace session; keeps results |
| `StartTrial` | version of the consent text that was shown | Yes |
| `CancelTrial` | none | Yes: brings the GPU back |
| `Park` | none | Yes |
| `BringBack` | none | Yes |
| `PauseForUpdate` | none | Yes: brings the GPU back |

Refusals are fixed codes, such as `NotReady`, `TrialNeeded`, `GpuInUse`, `DisplayAttached`, `Busy`, `RestartNeeded`,
`OtherAppActive`, `SignatureProblem` and `Failed`. The app turns them into text.

**States:** `Normal`, `Trial`, `Parking`, `Parked`, `Replaced`, `BringingBack`, `RestartNeeded`, `NeedsAttention`.
`Parked` has a detail: `TurningOff`, `Off` or `Unknown`. The app never says *off* unless Windows reports the slot asleep.

## 6. Safety rules

These come from faults already found in BladeEco. Each one needs a test.

**Order**

1. The saved state is on disk, and recovery is armed, before the first change.
2. When parking, the GPU is seen awake (D0) right before each driver is swapped, not only at some time before. When bringing back, Windows wakes it.
3. Parking swaps the GPU last. Bringing back does the GPU first.
4. Our D3cold setting is removed before the original driver starts, and one that was off before is off again.
5. Our driver package never stays installed while the GPU is not parked: Windows would prefer it for the audio device.

**Truth**

6. Check which driver really runs (the device stack), not only which one is configured.
7. After each swap, confirm that the device took our package.
8. A step that takes more than 180 seconds is stuck. Do not retry it. Say that a restart is needed.
9. A long gap in the clock means the PC slept: start that wait again.
10. In the first 330 seconds after a start, the driver keeps the GPU on for longer. That is not a failure, also for a swap that began then.

**Recovery**

11. Never stay parked without a working way back.
12. Any failure while parking ends in Bring back.
13. Bring back can be run at any time, twice, and with the saved state lost.
14. The saved state stays until every device is confirmed back.
15. After an unclean shutdown while parked, bring the GPU back at the next start. After a normal start, stay parked.
16. `valetctl recover` works without the service.
17. If the original NVIDIA package is no longer on the PC, do not park. If it disappears while parked, say so
    (`OriginalDriverMissing`), also once bringing back has failed because of it.

**Permission**

18. Park needs a trial that passed on this GPU and BIOS version.
19. Refuse if a screen runs on the GPU, if there is not exactly one NVIDIA GPU, or if Smart App Control would block us. Look for
    a screen again right before each swap.
20. Refuse while BladeEco has the GPU off. Take BladeEco's lock (`Global\BladeEcoEngineLock`) as well as our own, whoever made
    it. Only bringing the GPU back may go on without one that an ordinary user made, after 2 minutes.

### Trial result

The trial answers one question: does the parked GPU turn off, and stay off also when a program calls it directly? It does not measure power, as that
depends on everything else that the laptop does.

*Off* means that Windows reports every device of the card in D3 and the slot asleep. *Called* means that the service runs `nvidia-smi`. Right before
parking, the same call has to turn the GPU on (rule 2), so it is known to work. The first line that fits counts.

| Situation | Result |
|---|---|
| Not off within 45 seconds after the swap | Does not work |
| The GPU is off, but Windows does not say anything about the slot | Unclear |
| It was off, and then stays on for 45 seconds | Does not work |
| Not off for 20 seconds in a row within 2 minutes, after the parked driver's own extra cycle | Unclear |
| Called, and watched for 5 seconds each time: off all the time, 3 times in a row | Works |
| Called 6 times without that: it woke up each time | Does not work |
| Called 6 times without that: it woke up sometimes | Unclear |

If the PC sleeps meanwhile, the step starts again. A result of version 0.1.2 or older, which measured power, still counts.

### Wake count

Wake tracking is a plain on/off switch. It is **off by default**, including after an update from 0.2.0 (existing counts in `wakes.json` are kept). While off, no trace session exists at all. Windows makes every event of an enabled keyword before it filters by event number, so keeping a trace session open costs kernel processor time even when few events are kept.

When switched on (`TrackWakes`), the service listens to Windows' power events (`Kernel-Power`, `DxgKrnl`, `Kernel-Process`, `Kernel-PnP`, `WMI-Activity`) in a trace session of its own, `GpuValetWakes`. It never asks the GPU anything. Tracking stays on across closing the app and restarting the service or PC, with no timer or automatic off, until switched off (`StopTrackingWakes`). Switching off keeps the results; switching on again adds to them. Only `ResetWakes` clears them, without changing the switch.

- A wake begins when the GPU or its slot turns on, and ends when both are off. Where the slot never sleeps, the GPU counts alone.
- It counts for the state at that moment, `Normal` or `Parked`. Switches, the trial, the time that the PC sleeps and the time while tracking is off count for neither.
- The cause is the program that asked Windows for the GPU up to half a second before. If that was Windows Management, it is the program that asked there.
  Without one it is the first of these that fits: the PC waking up, the parked driver's own extra cycle, a look for new hardware on the card or its slot
  up to 3 seconds before, the driver that asked for the first device of the card, or *not known*. Windows' own parts that pass on every request (`pci`, `ACPI` and so on) are not named.
- The program in whose process Windows noted the request, or else one that started up to 2 seconds before, is a hint only: Windows may use any process.
- The part of the card that was needed first is kept with each wake. For the last 20 wakes while parked that stay *not known*, so are the process, the latest look for
  new hardware, and the list of drivers and offsets that led to the request, without memory addresses. The app shows these only in the copied log.
- What GPU Valet wakes itself, to list the apps on the GPU, is in the log but not in the totals. The parked driver's extra cycle does count.
- A rate per hour is shown for a state only once it has been watched for at least 30 minutes. GPU Valet does not compare the two states or give a verdict, because wakes depend on what the user does.
- Names of programs are stored without their folder, on this PC only, and are not in the diagnostics.
- If it fails while tracking is on, everything else goes on, and the app says that Windows is not telling right now.

## 7. Security

The service runs as SYSTEM and takes requests from ordinary programs. That boundary is the most sensitive part.

- Requests carry **no** paths, device IDs, process IDs, command lines or file names.
- The pipe admits local interactive users, SYSTEM and Administrators. It refuses network callers.
- The service creates the first pipe instance or stops. Clients check that the other end is our service.
- The service never closes apps. The app does, as the user, for the apps the user ticked.
- System programs are started by full path, never through `PATH`. That includes `nvidia-smi.exe`.
- The driver files are copied to an admin-only folder first, and then compared with SHA-256 values built into the service.
- Device IDs read from the saved state are validated before use.

### Signing the driver

The driver is user-mode, so Microsoft's kernel-mode signing rules should not apply to it. Its catalog still needs a
signature that Windows trusts.

**What Phase 0 showed.** With stand-in certificates on Windows Server 2025, build 26100
([script](../spikes/signing/Test-StandInSigning.ps1)):

| Question | Answer |
|---|---|
| Is a certificate from a trusted authority enough for a silent install? | No: error `0xE0000242`. Ours must also be in *Trusted Publishers*. |
| And with it there? | Yes |
| Must it stay there? | No. Only the install looks at it. The driver still runs after the device restarts, for both routes. |
| Does an older certificate of ours cover a renewed one? | No. Each release has to bring its own. |
| Does it still install after the certificate has run out? | Yes, if the signature is timestamped. Without a timestamp, no. |
| Is an altered DLL refused? | Yes |
| Route B: can one signed package be used again later? | Yes, without signing it again |

So for both routes, **the certificate is trusted only during a swap**: added right before, removed right after, and also removed
when the service starts, in case it was cut off.

Shown since, on a Blade 16 with Windows 11 (29 December 2026, route B): the parked driver also starts after a restart, a shutdown
and Fast Startup with no trust left. Not shown yet: a real Artifact Signing certificate.

**Route A, public certificate (for releases).** The catalog is signed and timestamped in CI. Nothing is added to the PC's
trusted roots. The service takes the certificate from the catalog, after the catalog's hash has been checked.

Before the first release, one test with a real Artifact Signing certificate: $9.99 for a month, and an identity check of 1 to 30
business days.

**Route B, each PC signs once (test builds and fallback).**

1. The user reads what will happen and agrees.
2. The service copies the package, and checks the pinned hashes.
3. It makes a certificate that can only sign code and cannot issue others, signs the catalog, and destroys the key.
4. It confirms that the key is gone. If it cannot, it removes the certificate and stops.
5. The same signed package is reused for later switches. The certificate is trusted only during a swap.
6. Uninstalling removes the certificate and the package.

Each build uses one route, fixed at build time. A Route A build never falls back to Route B by itself.

**What the user can check.** In Route B the pinned hashes only help if the app is genuine, and an unsigned app cannot prove
that. So every release has published checksums and, once the repository is public, GitHub build attestations.

### Privacy

No telemetry. Diagnostics leave out user and computer names, serial numbers, network details and the unique end of each
device ID. A test looks for these in the output.

## 8. Installing and removing

- Installing needs administrator rights once. It does not park anything and does not start the trial.
- An upgrade brings the GPU back first. If that fails, it stops and changes nothing.
- Uninstalling brings the GPU back first. If that fails, it stops and keeps the service and the recovery tool.
- Afterwards no service, driver package, certificate, power setting or task is left. Logs stay only if the user says so.

## 9. Work and gates

| Phase | Who | Work | Done when |
|---|---|---|---|
| 0 | Coordinator | Repository, contracts, GUIDs, threat model, CI skeleton, stand-in signing test | Signing route chosen, contracts frozen |
| 1 | Three workers, in parallel | [Engine](brief-engine.md), [Platform](brief-platform.md), [App](brief-app.md) | Each brief's checks pass in CI |
| 2 | Coordinator | Review, merge, full install-park-recover-uninstall run in CI | All tests pass on the merged build |
| 3 | You | Test list on your Blade | Every item passes |
| 4 | Testers | Public beta | See below |

A change to the contracts goes through the coordinator, who tells all three workers.

**Phase 3, on the Blade:** trial; five switches in a row; sleep; hibernate; restart; shut down and start (also with no trust
left, see section 7); forced power-off while parked; NVIDIA update while parked and with Pause; upgrade; uninstall while parked.

**Stable release:** the same list on at least five laptop models from three brands, one of them with an AMD processor, and
no open report of a GPU that did not come back. Until then it is called a beta. So far the whole list has passed on one model, a
Razer Blade 16 (2026) with an RTX 5080, at commit `c909403`.

## 10. Rules for all workers

1. **Never swap a driver on this computer.** Also never install a certificate, service or scheduled task on it, write to
   `HKLM`, or run BladeEco's Park scripts. It is the owner's daily laptop, and it could freeze.
2. Tests that change a machine run only on a GitHub runner, and stop at once if `GITHUB_ACTIONS` is not `true`.
3. Edit only the folders in your brief. BladeEco is read-only.
4. Commit and push to your own branch, and open one draft pull request, which starts CI. Do not merge, tag, release or change
   repository settings. `GpuValet.slnx`, `Directory.Build.props` and `tests/Contracts.Tests` belong to the coordinator.
5. Never commit keys, certificates with keys, tokens or personal details.
6. If the spec looks wrong or unclear, ask the coordinator. Do not guess about anything in section 6 or 7.
7. Report what you ran and its result, including what failed or was not tested.
8. Write user-facing text in short, plain English.
