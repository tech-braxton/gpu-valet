<p align="center"><img src="design/logo/valet-tag-256.svg" width="128" alt="GPU Valet logo: a blue valet tag with a white P"></p>

<h1 align="center">GPU Valet</h1>

<p align="center">Parks a laptop's NVIDIA GPU so that it stays off, and brings it back when you ask. For Windows 11.</p>

![GPU Valet's main window with the NVIDIA GPU parked and off](docs/user/images/overview-parked.png)

**[Download the newest beta](https://github.com/tech-braxton/gpu-valet/releases)** and read its notes first. Then
[check that your copy is genuine](#check-your-download) before you run it.

> **This is an early beta.** So far the full test list has passed on one laptop, a Razer Blade 16 (2026). Windows warns about an
> unknown publisher, because the beta has no public certificate yet. Unofficial, and not affiliated with NVIDIA or any laptop maker.

## Why

A laptop with two GPUs should turn its NVIDIA GPU off when nothing needs it. Often some app keeps waking it, and the battery
pays for that. GPU Valet swaps NVIDIA's driver for a tiny one that does nothing except let Windows cut the GPU's power. Apps
cannot wake it until you bring it back, which takes a few seconds and normally no restart.

If your GPU already sleeps well, parking saves little or nothing. When you want to check, you can switch on [wake tracking](docs/user/wakes.md)
to record how often your GPU wakes up, normally and parked, and what wakes it.

## How it works

### The parts

| Part | Runs as | What it does |
|---|---|---|
| `GpuValet.exe` | You, without administrator rights | The window and the tray icon. It can only ask the service to do things. |
| `GpuValetService.exe` | SYSTEM, starts with Windows | The only part that switches drivers. It accepts a short, fixed list of commands, such as *park* and *bring back*, and none of them can carry a file name, a path or a device ID. |
| `valetctl.exe` | You; administrator for `recover` | The same actions from a terminal, and a recovery command that works without the service. |
| `GpuValetPark.dll` | Windows' user-mode driver host | The parked driver. It is [one short C file](driver/GpuValetPark.c) and is not a kernel driver. |

### What happens when you park

1. **Check.** The service refuses if a screen or an app is using the NVIDIA GPU, if the original driver is not stored on your PC, or
   if no trial has passed with this GPU and BIOS version.
2. **Write down the way back.** The original driver of each device is saved to disk before anything changes.
3. **Prepare the driver.** The parked driver is copied to a folder that only administrators and SYSTEM can write to. Its SHA-256
   hashes there must match the ones built into the service.
4. **Swap.** Windows installs the parked driver on everything on the NVIDIA card: its audio, a USB-C controller if there is one,
   and the GPU last. NVIDIA's own driver files stay on your PC.
5. **Power off.** The parked driver tells Windows that the devices are idle and may lose power completely (a state called D3cold).
   When the whole card is asleep, Windows can turn off its PCIe slot.
6. **Confirm.** The service waits until Windows reports both the GPU and its slot asleep. If that does not happen, it brings the
   GPU back. Only in the first 6 minutes after Windows starts it does not wait: the GPU is kept on a little longer then on purpose. It
   shows *turning off* until the GPU is off, and *unknown* if it is not off by about 8 minutes. Then bring it back yourself.

The GPU stays parked through sleep and normal restarts. A USB-C port that is wired to the NVIDIA card does not work while it is parked.

### What happens when you bring it back

The service starts NVIDIA's driver on the GPU again, removes the parked driver from Windows, and checks that every device really
runs its original driver. Only then does it delete the saved state. This is safe to repeat, and it also works if the saved state is lost.

### What the trial checks

The trial turns the GPU on by calling NVIDIA's own `nvidia-smi`, parks the GPU, and waits until Windows reports it and its slot off. Then it
makes the same call several times: the parked GPU has to stay off. At the end it brings the GPU back. The answer is *Works*, *Does not work* or
*Unclear*, and only *Works* unlocks parking. The exact limits are in the [specification](docs/SPEC.md#trial-result).

### Why it makes a certificate

Windows only installs drivers with a signature that it trusts, and this beta has no public certificate. So on the first switch your PC
makes its own certificate, signs this one driver with it, and deletes the signing key at once. Windows trusts the certificate only
for a few seconds during each switch. You can [check that nothing is left](#check-what-is-on-your-pc).

## How it stays safe

- **A trial comes first.** In about 3 minutes it checks that parking works on your laptop, and it always brings the GPU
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
- Smart App Control turned off. No version works with it yet. If it is on, wait for one that does rather than turning it off.

Desktops, external GPUs and AMD GPUs are not supported.

## Check your download

Do this before you run the installer. **Get it only from this repository's
[releases page](https://github.com/tech-braxton/gpu-valet/releases).** Download `GpuValetSetup.exe`, `SHA256SUMS.txt` and
`Contents.txt` into the same folder, and open PowerShell there.

The beta is not signed with a public certificate, so Windows says *unknown publisher* for a genuine copy and for a fake one. That
warning cannot tell them apart. These checks can.

### 1. Compare the checksum

```powershell
$expected = ((Select-String -Path .\SHA256SUMS.txt -Pattern 'GpuValetSetup.exe' -SimpleMatch).Line -split '\s+')[0]
(Get-FileHash .\GpuValetSetup.exe -Algorithm SHA256).Hash -eq $expected
```

It has to say `True`. This finds a damaged or incomplete download. It does not prove who made the file, because somebody who could replace
the installer on the releases page could replace the checksums as well.

### 2. Confirm where it was built (recommended)

Releases are built on GitHub's own machines, and GitHub signs a record of which repository, workflow and commit each file came from.
With the [GitHub CLI](https://cli.github.com), signed in with `gh auth login`:

```powershell
gh attestation verify .\GpuValetSetup.exe --repo tech-braxton/gpu-valet --signer-workflow tech-braxton/gpu-valet/.github/workflows/release.yml --source-ref refs/heads/main --deny-self-hosted-runners
```

It has to say `Verification succeeded!`. An error such as `HTTP 404: Not Found` means that GitHub has no record of your file.
Success means that the [release workflow](.github/workflows/release.yml) made exactly this file
from the `main` branch of this repository. To see the commit and the build log, look it up under
[attestations](https://github.com/tech-braxton/gpu-valet/attestations).

This proves where the file came from, not that the code is free of mistakes. For that, you can read the source at that commit.

**If a check fails, do not run the file.** Delete it and download it again. If it fails again, please
[report it privately](SECURITY.md).

### Check what is on your PC

`Contents.txt` lists the SHA-256 hash of every program file in the release. After installing, this compares them with what is on your PC:

```powershell
$app = "$env:ProgramFiles\GPU Valet"
Get-Content .\Contents.txt | Where-Object { $_ -match '^[0-9A-F]{64}  ' } | ForEach-Object {
    $hash, $name = $_ -split '  ', 2
    $file = Join-Path $app $name
    $same = (Test-Path -LiteralPath $file) -and (Get-FileHash -LiteralPath $file).Hash -eq $hash
    if ($same) { "OK       $name" } else { "DIFFERS  $name" }
}
```

Every line has to say `OK`. Use the `Contents.txt` of the version you installed. The uninstaller, `unins000.exe` and `unins000.dat`, is made
during installation and is not in the list.

When no switch is running, no certificate of GPU Valet should be trusted. This should show nothing:

```powershell
Get-ChildItem Cert:\LocalMachine\Root, Cert:\LocalMachine\TrustedPublisher | Where-Object Subject -like '*GPU Valet*'
```

## Read more

- [User guide](docs/user/README.md)
- Tell us how it went on your laptop: **Help > Compatibility report** in the app, or an [issue](https://github.com/tech-braxton/gpu-valet/issues)
- [Specification](docs/SPEC.md) and [contracts between the parts](contracts/README.md)
- [Threat model](contracts/threat-model.md) and [how to report a security problem](SECURITY.md)
- [Checklist for testing on a laptop](docs/laptop-checklist.md)

GPU Valet grew out of the Park feature of BladeEco. MIT license.
