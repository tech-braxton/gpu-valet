# Run the 8-minute trial

Before you can park your GPU for the first time, GPU Valet requires a short trial on battery. It also requires a new trial if you change your BIOS version or GPU.

## Why the trial is required

Every laptop model handles GPU power differently. The firmware pre-check (*Looks supported*, *Unknown*, or *Looks unsupported*) is advice only. The trial measures real battery draw on your laptop so GPU Valet knows whether parking actually turns the GPU off and brings it back cleanly.

## Before you start

1. **Save your work and close other programs.** Switching graphics drivers carries a small risk of a freeze.
2. **Unplug the charger.** Your battery should be at least 40%.
3. **Disconnect external monitors** plugged into the NVIDIA GPU.
4. **Close Task Manager** and any GPU-monitoring apps (they keep waking the GPU and spoil the reading).
5. **Unplug devices on any NVIDIA USB-C port**, if your laptop has one.

## What happens during the trial

1. GPU Valet checks readiness and shows what is in the way, if anything.
2. You read every consent point, scan the QR code to have the [recovery guide](recovery.md) on your phone, and tick the box to agree.
3. GPU Valet measures your normal battery draw while idle.
4. GPU Valet parks the NVIDIA GPU, waits for it to power down, and measures again.
5. GPU Valet **always brings the NVIDIA GPU back** before finishing.

![Guided trial readiness step showing the firmware pre-check and readiness items](images/trial-readiness.png)

While measuring, leave the laptop untouched on battery. GPU Valet keeps the screen awake and pauses animations so the reading stays accurate.

Closing the window hides it to the notification area; the trial keeps running in the background service. You can select **Cancel trial and bring GPU back** at any time.

## Reading the result

- **Works:** Your GPU slot powered down and came back cleanly. You can now use **Park GPU**. Actual battery life still depends on what apps you run.
- **Does not work:** The GPU slot stayed awake or drew as much power as before. Parking stays disabled.
- **Unclear:** Battery draw jumped around too much or the GPU woke up partway through. Close background apps and try again when the laptop is idle.
- **No answer:** The trial was cancelled or stopped before finishing.

The **Trial** tab keeps the last result, with the next step and **Run the trial again**.

Your GPU comes back after every result. If GPU Valet asks for a restart instead, or says that the GPU needs attention, do that first: see [Recovery](recovery.md).

You can share your laptop's result using **Help > Compatibility report**. It opens a filled-in GitHub issue in your browser with no personal details, and you choose whether to submit it.
