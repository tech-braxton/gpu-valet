# Run the 3-minute trial

Before you can park your GPU for the first time, GPU Valet requires a short trial. It also requires a new trial if you change your BIOS version or GPU.

## Why the trial is required

Every laptop model handles GPU power differently. The firmware pre-check (*Looks supported*, *Unknown*, or *Looks unsupported*) is advice only. The trial checks that the GPU really turns off when it is parked, that it stays off when a program calls it, and that it comes back cleanly.

It does not measure battery use, as that depends on everything else your laptop does. If you want to record what wakes your GPU over time, you can switch on tracking on the [Wakes page](wakes.md).

## Before you start

1. **Save your work and close other programs.** Switching graphics drivers carries a small risk of a freeze.
2. **Disconnect external monitors** plugged into the NVIDIA GPU.
3. **Close Task Manager** and any GPU-monitoring apps.
4. **Unplug devices on any NVIDIA USB-C port**, if your laptop has one.

It does not matter whether the charger is plugged in.

## What happens during the trial

1. GPU Valet checks readiness and shows what is in the way, if anything.
2. You read every consent point, scan the QR code to have the [recovery guide](recovery.md) on your phone, and tick the box to agree.
3. GPU Valet turns the GPU on by calling NVIDIA's own tool, `nvidia-smi`.
4. It parks the GPU, waits for it to turn off, and checks that it stays off.
5. It calls the parked GPU in the same way, several times. The GPU has to stay off.
6. GPU Valet **always brings the NVIDIA GPU back** before finishing.

![Guided trial readiness step showing the firmware pre-check and readiness items](images/trial-readiness.png)

Avoid opening apps until it is done. GPU Valet keeps the screen awake.

Closing the window hides it to the notification area; the trial keeps running in the background service. You can select **Cancel trial and bring GPU back** at any time.

## Reading the result

- **Works:** The parked GPU and its slot turned off, and stayed off when they were called. You can now use **Park GPU**.
- **Does not work:** The GPU or its slot stayed on, got stuck on, or woke up each time it was called. Parking stays disabled.
- **Unclear:** The parked GPU woke up now and then, or Windows did not say whether the slot was off. Close background apps and try again.
- **No answer:** The trial was cancelled or stopped before finishing.

The **Trial** tab keeps the last result, with the next step and **Run the trial again**.

Your GPU comes back after every result. If GPU Valet asks for a restart instead, or says that the GPU needs attention, do that first: see [Recovery](recovery.md).

You can share your laptop's result using **Help > Compatibility report**. It opens a filled-in GitHub issue in your browser with no personal details, and you choose whether to submit it.
