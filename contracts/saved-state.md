# Saved state

`%ProgramData%\GpuValet\state.json`, UTF-8. Written by the service and by `valetctl recover`, nobody else. The Engine owns the
code; this page is the contract, because the machine tests and support read the file too.

| Field | Meaning |
|---|---|
| `format` | `1`. With a newer format, the service reports `NeedsAttention` and does nothing by itself. `BringBack` and `recover` then work without it, and delete it once every device is confirmed back. |
| `phase` | `Parking`, `Parked` or `BringingBack` |
| `keepParked` | `false` during a trial: any start of the service then brings the GPU back |
| `bootId` | Identifies the Windows start in which `phase` last changed. Must not depend on the clock. A shutdown with Fast Startup and a start do not count as a new one, so users are told to choose *Restart*. |
| `stuck` | Optional. `true` if a step ran out of time. In the same Windows start, the service and `valetctl recover` then change nothing and answer `RestartNeeded`. |
| `since` | UTC time |
| `devices` | In the order they are parked, the GPU last |
| `devices[].id`, `.hardwareId` | Device instance ID and hardware ID |
| `devices[].kind` | `Gpu`, `Audio`, `Usb` or `Other` |
| `devices[].inf`, `.service` | The original driver, as published on this PC (`oemNN.inf`), and its service |
| `devices[].d3cold` | Registry keys that had `D3ColdSupported` before we changed anything |
| `devices[].d3coldOff` | Optional. Those of them in which it was 0. Our INF sets it to 1, so it is set back. |
| `trust` | Certificates that we added to a store and have not removed yet: `store` and `thumbprint`. Empty outside a swap. Only these are removed, so that a certificate the user already trusted stays. |

**Rules**

1. Written to a temporary file in the same folder, flushed to disk, and then swapped in.
2. Exists from before the first change until every device is confirmed back. No file means that nothing is parked, but recovery
   still looks for our driver package. If it finds something of ours, it writes `{"format":1,"lost":true}` before its first
   change. That counts as lost, so a later try knows that something was parked.
3. Unreadable, or with values that are not valid, is the same as lost. Never use a part of it. While another program holds the
   file open, the service waits and does not start a recovery because of it.
4. Every value is checked before use, and once before the first change: a card that could not be read back is not parked. IDs must be NVIDIA PCI devices, `inf` must match `oem<number>.inf` or a plain file name
   in `%windir%\INF`, and registry keys must be below that device's own key.
5. Every device means the GPU, and each other function as long as it is there. A function that the firmware hid, or that somebody
   else gave another driver while it was parked, only has to be absent or work. This is decided at the first try in a Windows start.
   Back means that the configured driver really runs, and that none of our power settings and certificates is left.
6. If it was lost, it is only deleted once the GPU is there and runs the NVIDIA driver again, or BladeEco has it off. If our package is gone but the parked driver
   still runs, the answer is `RestartNeeded`, also without a file.

If bringing back fails, the state is `RestartNeeded`. If it fails again after a new Windows start, it is `NeedsAttention`. With the
saved state lost, it is `NeedsAttention` once nothing of ours is left and the GPU still does not run the NVIDIA driver.

Beside it: `stuck.json` (`format` and `bootId`; stands in for `stuck` if a step ran out of time without a readable saved state), `trial.json` (GPU hardware ID, BIOS version, verdict, whether it turned off, how often it was called and woke up, time), `wakes.json` (the wake switch, count and log; deleted only with the folder), `pause.json` (the NVIDIA driver from
before an update, and the time; deleted when parking starts, or after 7 days) and `service.log`. Only SYSTEM and administrators
may read the `.json` files and `engine.lock`, which the service and `valetctl recover` hold while they switch the GPU: whoever can open one can keep the service from reading or replacing it. Users may read the log.

`wakes.json` holds `format` (`1`), `tracking` (boolean; missing means `false`, so an update from 0.2.0 starts with tracking off while keeping earlier results), `trackingSince` (optional UTC time when tracking was last switched on; left out while off), `watching`, `since` (UTC time when the count was last cleared), `normal` and `parked` (`count`, `secondsWatched`, `secondsAwake`), `reasons` and `log`.
