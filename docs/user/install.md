# Install GPU Valet

## Requirements

- Windows 11 (64-bit)
- A laptop with **one** NVIDIA GPU and integrated graphics running the built-in screen
- Official NVIDIA drivers installed and working normally
- Administrator permission once, during setup

GPU Valet does not support desktop PCs, AMD-only laptops, external NVIDIA GPUs, or Windows on Arm.

## Steps

1. Download `GpuValetSetup.exe` from the [releases page](https://github.com/tech-braxton/gpu-valet/releases).
2. Check it: in PowerShell, `(Get-FileHash .\GpuValetSetup.exe).Hash.ToLower()` has to show the value in `SHA256SUMS.txt`.
3. Run the installer and approve the administrator prompt. The beta has no public certificate yet, so Windows warns about an unknown publisher.
4. Choose whether you want GPU Valet to start when you sign in (starts quietly in the notification area).
5. Finish setup and open **GPU Valet** from the Start menu.

Installing does **not** park your GPU and does **not** start the trial. Nothing changes on your graphics card until you agree to the trial.

## Start with Windows

If you chose this during setup, you can turn it off and on again in Windows:

1. Open **Settings**.
2. Go to **Apps > Startup**.
3. Switch **GPU Valet** on or off.

You can also open that Windows page directly from **Help** inside GPU Valet. If GPU Valet is not listed there, run the installer again and tick **Start GPU Valet when I sign in**.

## Driver signing

Windows only loads drivers it trusts.

- **Publicly signed releases:** The parked driver is signed with a public publisher certificate. For a few seconds during each switch, Windows trusts that publisher and then removes the trust right away.
- **Locally signed builds (test or fallback):** During the first switch, your PC creates its own local certificate, signs the parked driver once, and deletes the signing key immediately. That certificate is trusted only for a few seconds during each switch.

## Next step

Continue to [Run the 3-minute trial](trial.md).
