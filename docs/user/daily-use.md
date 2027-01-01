# Daily use

## Park and Bring back

Open GPU Valet from the Start menu or the notification area icon.

- Select **Park GPU** to park the NVIDIA GPU when you are on battery and do not need it.
- Select **Bring back GPU** whenever you want to play a game, use GPU acceleration, or plug in a display wired to the NVIDIA GPU.

![GPU Valet Overview screen while the NVIDIA GPU is parked and off](images/overview-parked.png)

If something stops parking, GPU Valet says so right above **Park GPU**: what it is, and what to do about it. Anything else worth knowing is listed below.

**Check readiness** looks again and says when it did. **Show details** lists what the service reports, for those who want it.

### What the parked states mean

GPU Valet only reports what Windows confirms:

- **Parked (turning off):** The parked driver is loaded, and Windows has not reported the slot asleep yet. Wait a few moments.
- **Parked (off):** Windows reports that the GPU and its PCIe slot are asleep.
- **Parked (unknown):** The parked driver is loaded, but Windows did not confirm whether the slot is asleep. Watch your battery draw on the Overview screen.

## Apps using the GPU

If apps are still using the NVIDIA GPU, GPU Valet will refuse to park, and opens the list of those apps with the reason.

1. Select **Apps using GPU**, if it is not open yet.
2. Tick the apps you want to close. Nothing is ticked by default.
3. Select **Ask selected apps to close**. GPU Valet asks each app to close normally and waits up to 20 seconds so it can ask you to save your work.
4. If an app does not close normally, GPU Valet warns you that **unsaved work can be lost** before offering to force-close it, with **Keep apps open** highlighted.

Some apps you have to close yourself: those that run as administrator or under another account, and those without a window, such as an app that only shows an icon in the notification area. GPU Valet tells you which.

Windows' own processes do not stop parking and cannot be closed from GPU Valet. They are folded away; select **Show** to see them.

Once no app is in the way any more, **Park GPU** is right there.

![Apps using GPU screen showing selectable apps, non-closable system processes, and the Keep apps open warning](images/gpu-users.png)

## What wakes the GPU

Wake tracking is off by default. Switch it on from the **Wakes** page whenever you want to record how often the GPU is turned on, normally and parked, and what woke it. See [See what wakes your GPU](wakes.md).

## Notification area icon

Right-click the GPU Valet tray icon to see the current state, **Park GPU**, **Bring back GPU**, **Open GPU Valet**, or **Exit**.

- Clicking the window's **X** button hides GPU Valet to the tray.
- Choosing **Exit** closes the tray app **without changing your GPU**. If your GPU is parked, it stays parked until you open GPU Valet again and bring it back.

## Notifications

When GPU Valet's window is not in front, a Windows notification tells you that:

- something replaced the parked driver, so your GPU may be using power
- your GPU needs attention, or Windows needs a restart
- the trial has finished

Select the notification to open GPU Valet. It has to be running, in the notification area at least. Windows can hold notifications back, for example while **Do not disturb** is on.

## NVIDIA driver updates

### Planned update (recommended)

1. Before running an NVIDIA installer or Windows driver update, select **Updating the NVIDIA driver?**, read what will happen, and pause GPU Valet there.
2. GPU Valet brings the GPU back and waits while you install the update.
3. Once the new NVIDIA driver is installed and working, GPU Valet offers to **Park GPU again**.

### If an update ran while parked

If Windows Update or another installer replaces the parked driver while the GPU is parked, GPU Valet shows **Driver replaced** and warns that the GPU may be using power. Select **Park GPU again** or **Bring back GPU**.

### If the original NVIDIA driver is missing

If Windows removes the stored NVIDIA driver package while your GPU is parked, GPU Valet warns you that **Bring back** alone may not be enough. Select **Get the NVIDIA driver**, which opens NVIDIA's download page in your browser, or go to your laptop maker's support page. Install the driver, then select **Bring back GPU**.

## Command line

GPU Valet also includes `valetctl.exe` for scripts and quick checks. It is not added to `PATH`, so run it by full path in Windows Terminal (PowerShell):

```powershell
& "C:\Program Files\GPU Valet\valetctl.exe" status
& "C:\Program Files\GPU Valet\valetctl.exe" check
& "C:\Program Files\GPU Valet\valetctl.exe" park
& "C:\Program Files\GPU Valet\valetctl.exe" back
& "C:\Program Files\GPU Valet\valetctl.exe" pause
& "C:\Program Files\GPU Valet\valetctl.exe" wakes
```

## When Windows needs a restart

If GPU Valet asks you to restart Windows, save your work and select **Restart Windows...** in GPU Valet, which asks once more, or choose **Restart** in the Start menu — **not Shut down**. With Windows Fast Startup, shutting down does not fully reset drivers, whereas **Restart** does.
