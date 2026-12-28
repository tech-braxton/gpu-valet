# Brief: Platform

**Worker:** GPT-6.3 Astra, high effort. **Branch:** `platform`. **Read first:** [SPEC.md](SPEC.md), all of it.

You build the driver package, the signing and release pipeline, the installer, and the tests that use a real Windows
machine in CI.

**You may edit:** `driver/`, `installer/`, `build/`, `.github/`, `tests/Machine`.
**You use but do not edit:** `contracts/`, everything in `src/`.

## Build

1. **Driver.** Start from `BladeEcoPark.c` and `.inx`. Rename it and use the new GUIDs. Keep its behaviour: idle times, the
   longer wait after a start, the extra off/on cycle on function 0, and powering up when the PC wakes. Review it for races
   and unhandled errors, and explain every change in behaviour.
2. **Driver package.** Build, run InfVerif, make the catalog. Fail if the DLL needs the Visual C++ runtime. Also make the
   variant for dummy devices, as BladeEco's CI does.
3. **Hash file.** Generate the C# file with the package's SHA-256 values, which the service is built with.
4. **Signing.** One script with both routes, chosen at build time. For Route A, sign the catalog, programs and installer, and
   timestamp them. Until there is an account, use the stand-in chain from
   `spikes/signing`. Fail the build if a Route A signature has no timestamp. No secrets in the repository; use GitHub's
   short-lived login to Azure. Only a protected release job may sign.
5. **Installer.** Inno Setup, following section 8 of the spec: service, Start menu, optional start with Windows, upgrade and
   uninstall. Check the folder permissions after installing.
6. **Release job.** Started by hand, makes a **draft** release with the installer, checksums and a list of contents. Add
   build attestations, switched off until the repository is public.
7. **Machine tests.** Port `Test-ParkedDriver.ps1` and its dummy devices to run against the real service and `valetctl`.
   Hardware readings are faked only in a separate test build. The release build must not contain that switch.

## Watch out for

- The INF must keep matching generic NVIDIA IDs without ever staying installed while the GPU is not parked.
- Pin GitHub Actions to commit hashes, and give each job the fewest permissions it needs.
- CI minutes are limited while the repository is private. Run the machine tests for pull requests and by hand, not on every
  push.

## Done when

CI shows all of this on a clean runner:

- Install, park a dummy pair (GPU and audio), bring back, uninstall. A comparison from before and after shows nothing left
  behind: services, tasks, driver packages, certificates, keys, D3cold settings, folders.
- Recovery after the service is killed while parking, while parked and while bringing back.
- Uninstall and upgrade while parked. Also both when bringing back fails: they stop, and recovery still works.
- An altered DLL, INF or catalog is refused before anything is signed or installed.
- Route B: the private key is gone after signing, and the certificate is trusted only during a swap.
- Both routes: no certificate of ours is trusted after a swap, or after the service was killed during one and started again.
- An ordinary user cannot write to the program folder, data folder or service settings.
- The release build does not contain the test switch.

## Report

What you built, links to the CI runs, driver changes compared with BladeEco, exactly what the owner must set up in Azure and
GitHub, and what CI cannot prove.
