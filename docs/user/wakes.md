# See what wakes your GPU

The **Wakes** page counts how often your NVIDIA GPU is turned on, normally and while parked, and what turned it on. So you can test on your own laptop whether parking helps.

![Wakes page comparing the normal and the parked state, with what woke the GPU](images/wakes.png)

## Compare the two states

1. Select **Start the count anew**.
2. Use your laptop as usual for at least 30 minutes with the GPU active.
3. Select **Park GPU** and use it the same way for about as long.
4. Open **Wakes** again. It compares the wakes per hour, and how much of the time the GPU was on.

The longer and the more alike the two stretches are, the more the comparison says. With only a few wakes, GPU Valet says that there is no clear difference.

GPU Valet counts in the background, also while its window is closed. The time your laptop sleeps does not count, and nor do the switches between the states and the trial.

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
& "C:\Program Files\GPU Valet\valetctl.exe" wakes --reset
```
