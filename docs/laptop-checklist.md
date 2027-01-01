# Laptop checklist

For a test build on a real laptop. About an hour. The order goes from least to most risky, so **stop at the first step that
fails**, use [Recovery](user/recovery.md), and write down what you saw. You can stop after any part and go on another day.

## Before you start

- [ ] Work saved, everything else closed. A freeze is possible, and unsaved work would be lost.
- [ ] [Recovery steps](user/recovery.md) open on your phone. If the drive is encrypted, have the recovery key as well
      (`aka.ms/myrecoverykey`).
- [ ] If you have BladeEco: switch it to **Hybrid**, check that Device Manager shows the NVIDIA GPU, and leave BladeEco alone
      until the end.
- [ ] No external screen connected, Task Manager closed.
- [ ] Battery at 60% or more, or the charger plugged in.
- [ ] Windows has been on for 6 minutes.

## Part 1: install and trial (15 minutes)

| # | Do | Expect |
|---|---|---|
| 1 | Run `GpuValetSetup.exe`. A test build is not signed, so Windows warns about an unknown publisher. | Tag icon on the installer and in the Start menu. The GPU is still normal. |
| 2 | Open GPU Valet and look at the readiness list. | Nothing in the way, or a clear reason. |
| 3 | Run the trial and leave the laptop alone. | **Works** in about 3 minutes, the GPU stayed off each time it was called, and it is back. |
| 4 | Start something that uses the NVIDIA GPU. | It runs as usual. Close it again. |

## Part 2: everyday use (15 minutes)

| # | Do | Expect |
|---|---|---|
| 5 | Park, wait for **Parked (off)**, bring back. Five times. | Works each time, without a restart. |
| 6 | Park. Exit from the tray icon, then open the app again. | Still parked. |
| 7 | While parked, let it sleep for 2 minutes and wake it. | Still parked, and off again after a moment. Bring back works. |
| 8 | Park, hibernate (`shutdown /h`), start again. | The same. |

## Part 3: restarts (15 minutes)

| # | Do | Expect |
|---|---|---|
| 9 | Park, then **Restart**. After sign-in wait 6 minutes. | Still parked and off. Bring back works. |
| 10 | Park, then **Shut down** and start. | The same. |
| 11 | Park, then hold **Shift** while you choose **Shut down**, and start. This skips Fast Startup. | The same. |
| 12 | Park. With nothing open, hold the power button for 10 seconds. Start, sign in, wait 2 minutes. | The GPU comes back by itself. |

Steps 9 to 11 also show that the parked driver starts when its certificate is no longer trusted.

## Part 4: changes while parked (15 minutes)

| # | Do | Expect |
|---|---|---|
| 13 | Park, then run `GpuValetSetup.exe` again. | The GPU comes back first. Then it installs, and parking still works. |
| 14 | Select **Updating the NVIDIA driver?**, pause GPU Valet there, and install another version of the NVIDIA driver. With the same version there is nothing to notice. | The app notices the driver and offers to park again. |
| 15 | Park, then install the NVIDIA driver again. | **Driver replaced**, or still parked. Bring back works. |
| 16 | Park, then uninstall GPU Valet. | The GPU comes back first. No parked device is left in Device Manager. |

## Optional

- [ ] Narrator (`Ctrl+Win+Enter`) reads the buttons, the battery values and the parked state, and says by itself how parking goes.
- [ ] A Windows contrast theme (`Left Alt+Left Shift+Print Screen`) keeps everything readable.
- [ ] The tray icon is easy to see on a light and on a dark taskbar.
- [ ] **Wake tracking switch**: with tracking off, run `logman query GpuValetWakes -ets` in **Terminal (Admin)** and check that it finds no such session. Switch tracking on and run it again: `GpuValetWakes` is listed. **Restart** the PC: tracking is still on and the session is still there. Switch tracking off and **Restart** again: tracking is still off, earlier results are kept, and `logman query GpuValetWakes -ets` finds no such session.
- [ ] **Wakes**: with tracking on, select **Clear**, open an app that wakes the GPU, and see it there by name within 20 seconds. Then park, wait a minute, and see GPU Valet's own second power-off under **Parked**. While still parked, scan for hardware changes in Device Manager, and see it named if it wakes the GPU. Copy the log: a parked wake that is not known has technical details with a stack. Switch tracking off again afterwards.
- [ ] Start a trial, close the window and wait: a notification says how it ended, and selecting it opens the result.
- [ ] Close the window for the first time: a notification says that GPU Valet is still running. The second time there is none.
- [ ] **Apps using GPU** shows the apps with their usual names and icons.
- [ ] A phone reads the QR code under **Help**, in the light and in the dark theme, and opens the recovery guide.

## If something fails

Note the step number and what the screen said. In GPU Valet, open **Help > Diagnostics** and save the text to a file. It holds no
names or serial numbers.
