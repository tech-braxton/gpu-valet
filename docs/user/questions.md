# Common questions

## Does GPU Valet promise a set number of battery hours?

No. Battery life depends on screen brightness, CPU load, Wi-Fi, background apps, and battery health. GPU Valet shows live battery draw (in watts) and the average for your current state so you can see the difference on your own laptop. If you want to see what is waking the GPU, you can switch on tracking on the [Wakes page](wakes.md) to record wakes normally and while parked.

## Why does it say "Parked (turning off)" instead of "Parked (off)"?

GPU Valet only says **Parked (off)** when Windows confirms that the GPU and its slot are asleep. Right after a switch — or in the first 6 to 8 minutes after Windows starts — the GPU can stay awake for a bit longer.

## Why did my USB-C port stop working while parked?

On some laptops, a USB-C port is wired directly to a controller on the NVIDIA card. Parking the card turns off every function on that card, including its audio and USB-C controller. Unplug drives on that port before parking, or select **Bring back GPU** when you need that port.

## Why does GPU Valet say Restart instead of Shut down?

Windows Fast Startup saves parts of the system state during a normal **Shut down** instead of doing a clean driver reset. Choosing **Restart** performs a full reset so driver changes complete cleanly.

## Can I use GPU Valet alongside BladeEco?

Both apps can be installed on the same PC, but they cannot turn the GPU off at the same time. If BladeEco currently has the GPU off, bring it back in BladeEco first before using GPU Valet.

## What if Smart App Control blocks GPU Valet?

No version of GPU Valet works with Windows Smart App Control yet, so GPU Valet does not park while it is on. Do not turn off Smart App Control for this. Wait for a version that supports it.

## Does GPU Valet connect to the internet or collect data?

No. GPU Valet makes no network connections of its own and sends no telemetry.

- **Diagnostics** are shown to you in full before you save them to a local file. User names, computer names, serial numbers, network details, and unique device IDs are left out.
- **Compatibility reports** only open a pre-filled GitHub issue page in your browser when you click the button. You can read and edit every line and decide whether to submit it.

## Does closing GPU Valet bring my GPU back?

No. Closing the window hides GPU Valet to the notification area, and choosing **Exit** closes the tray app while leaving the GPU in its current state. Open GPU Valet again whenever you want to bring the GPU back.
