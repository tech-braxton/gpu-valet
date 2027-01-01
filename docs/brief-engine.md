# Brief: Engine

**Worker:** Claude Opus 5.6, high effort. **Branch:** `engine`. **Read first:** [SPEC.md](SPEC.md), all of it.

You build the part that changes the PC: the core library, the SYSTEM service and the command line.

**You may edit:** `src/GpuValet.Core`, `src/GpuValet.Service`, `src/GpuValet.Cli`, `tests/Core.Tests`.
**You use but do not edit:** `contracts/`, `src/GpuValet.Contracts`.

## Build

1. **Windows access.** Port the C# class `BladeEcoPnp` from `ParkCommon.ps1`: device queries, power state, `Install`,
   `Reuse`, driver store lookup. Put it behind interfaces, so that tests can replace all of Windows.
2. **Engine.** Park, Bring back, recovery, and noticing a replaced driver, as a state machine with a saved journal. No
   PowerShell at run time.
3. **Readiness and firmware pre-check.** Port `Get-ParkMismatch`, `Get-Problems` and the display check. The pre-check reads
   the ACPI tables Windows keeps in the registry, and the D3cold data. If in doubt, it answers *unknown*.
4. **Trial.** Port the check and the verdict table. It runs in the service, so closing the window does not stop it.
   Cancelling brings the GPU back.
5. **Apps using the GPU.** List them only. Never close them. Do not wake a sleeping GPU just to ask.
6. **Pause for update.** Notice when a new NVIDIA driver is installed and settled, then report it. Do not park by yourself.
7. **Service.** Pipe server with the checks in section 7, one operation at a time, sleep and resume events, recovery at
   start.
8. **Signing, Route B,** checking the hashes, and trusting the certificate only during a swap, for both routes. Hashes come from the generated file that the Platform worker's build makes;
   use a test file until then.
9. **`valetctl`:** `status`, `check`, `trial`, `park`, `back`, `pause`, `wakes`, `diagnostics`, `recover`. Add `--json`. `recover`
   works without the service and needs elevation. Document the exit codes.

## Watch out for

- Fast Startup keeps the service running through a shutdown. Do not count on a fresh start; use the resume event too.
- A stuck Windows call cannot be cancelled. Leave its thread, refuse new work and report `RestartNeeded`.
- `SetThreadExecutionState` may not keep the screen on from a service. The app does that part.

## Done when

- Every numbered rule in section 6 has at least one named test, and you list which test covers which rule.
- A test stops the engine after **each** step of Park and Bring back, starts it again, and ends in `Normal` or a correct
  `RestartNeeded`.
- The verdict tests cover each line of the table and its exact limits.
- Pipe tests cover: a message that is too large, broken JSON, an unknown command, an unknown field, a network caller, a
  second server with the same name, and two operations at once.
- The diagnostics test finds none of the personal details listed in section 7.
- It builds without warnings, and `Core.Tests` passes locally and in CI. These tests must not change the machine.

## Report

What you built, the rule-to-test list, test results, every place where you differ from BladeEco and why, and what only a real
laptop can show.
