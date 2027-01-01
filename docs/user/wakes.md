# See what wakes your GPU

The **Wakes** page records how often your NVIDIA GPU is turned on, normally and while parked, and what turned it on.

![Wakes page showing counts for the normal and parked states and what woke the GPU](images/wakes.png)

## Switch wake tracking on and off

Wake tracking is **off by default**, including after an update. While it is off, GPU Valet does not listen to Windows' power events at all.

- **In the app:** open **Wakes** and switch wake tracking on or off.
- **In a terminal:**

```powershell
& "C:\Program Files\GPU Valet\valetctl.exe" wakes --on
& "C:\Program Files\GPU Valet\valetctl.exe" wakes --off
```

While tracking is on, GPU Valet listens in the background — also while its window is closed and after you restart your PC — until you switch it off. Listening uses a little processor time, so switch it off again once you have seen what you wanted.

Switching it off keeps your results; switching it on again adds to them. Time while tracking is off does not count as watched.

Select **Clear** (or run `valetctl.exe wakes --reset`) to erase the recorded counts and log for both states and start fresh. **Clear** does not change whether tracking is on or off.

## Reading the results

GPU Valet records wakes separately for **Normal** and **Parked**. Once a state has been watched for at least 30 minutes, it also shows a rate per hour. The time your laptop sleeps, switches between states, the trial, and time while tracking is off do not count.

The normal and parked counts are only alike if you do the same things in both states for about as long. Because wakes depend on what you are doing on your laptop, GPU Valet gives no verdict.

The list of **what woke it** is useful on its own: even without parking, it shows which apps or drivers keep turning your NVIDIA GPU on, so you can decide whether to close them, change their settings, or park the GPU.

## What counts as a wake

One wake lasts from the moment the GPU is turned on until the GPU and its slot are off again. The slot usually stays on for about 10 seconds longer than the GPU, so several short uses can be one wake.

Counting does not wake the GPU. It only listens to what Windows reports.

## What woke it

- **The name of an app:** this app asked Windows for the GPU.
- **An app that asked Windows about the GPU:** often a tool that shows temperatures or hardware details.
- **Windows itself**, or **your laptop woke up from sleep**.
- **Windows, looking for changed hardware:** for example while it installs a driver, or after you plug something in.
- **A driver:** this driver asked for the GPU, its sound part or its USB-C part. Windows does not say which app was behind it, if any.
- **GPU Valet, turning the parked GPU off a second time:** some laptops ignore the first time. This happens about 17 seconds after parking, and after each wake while parked. It counts like any other wake.
- **GPU Valet, checking which apps use the GPU:** you see it in the log, but it does not count.
- **Not known:** Windows named nobody. If something started just before, the log names it as a hint, not as proof.

While parked, apps cannot be named for certain: the NVIDIA driver that they would ask is not there. To help find out more, the copied log has two more columns: the part of the card that was needed first, and technical details of the last 20 parked wakes that are not known.

## Keep or share the log

**Copy log** copies the list as a table that you can paste into a spreadsheet. It holds the names of program and driver files, so look through it before you share it. It is never sent anywhere, and it is not part of the diagnostics.

In a terminal:

```powershell
& "C:\Program Files\GPU Valet\valetctl.exe" wakes
& "C:\Program Files\GPU Valet\valetctl.exe" wakes --on
& "C:\Program Files\GPU Valet\valetctl.exe" wakes --off
& "C:\Program Files\GPU Valet\valetctl.exe" wakes --reset
```
