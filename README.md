# GPU Valet

Parks a laptop's NVIDIA GPU so that it stays off, and brings it back when you ask. For Windows 11.

![GPU Valet's main window with the NVIDIA GPU parked and off](docs/user/images/overview-parked.png)

> **A beta is on its way. There is no download yet.** So far the full test list has passed on one laptop, a Razer Blade 16 (2026).
> Unofficial, and not affiliated with NVIDIA or any laptop maker.

## Why

A laptop with two GPUs should turn its NVIDIA GPU off when nothing needs it. Often some app keeps waking it, and the battery
pays for that. GPU Valet swaps NVIDIA's driver for a tiny one that does nothing except let Windows cut the GPU's power. Apps
cannot wake it until you bring it back, which takes a few seconds and normally no restart.

If your GPU already sleeps well, parking saves little or nothing. The app measures this on your laptop and shows the numbers.

## How it stays safe

- **A trial comes first.** In about 8 minutes on battery it checks that parking works on your laptop, and it always brings the GPU
  back. Without a trial that passed, you cannot park.
- **There is always a way back.** After a crash or a forced power-off, the GPU comes back by itself at the next start. Updating or
  removing GPU Valet brings it back first.
- **It never says *off* unless Windows reports it.**
- **Nothing in the BIOS or the boot process is touched**, and nothing is sent anywhere.

Swapping a graphics driver still carries a small risk of a freeze. Save your work first, and keep the
[recovery steps](docs/user/recovery.md) on your phone.

## What you need

- Windows 11 (64-bit, not Arm)
- A laptop with one NVIDIA GPU, and integrated graphics that run the built-in screen
- NVIDIA's own driver

Desktops, external GPUs and AMD GPUs are not supported.

## Read more

- [User guide](docs/user/README.md)
- [Specification](docs/SPEC.md) and [contracts between the parts](contracts/README.md)
- [Threat model](contracts/threat-model.md) and [how to report a security problem](SECURITY.md)
- [Checklist for testing on a laptop](docs/laptop-checklist.md)

GPU Valet grew out of the Park feature of BladeEco. MIT license.
