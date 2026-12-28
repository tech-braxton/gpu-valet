# Saved state

`%ProgramData%\GpuValet\state.json`, UTF-8. Written by the service and by `valetctl recover`, nobody else. The Engine owns the
code; this page is the contract, because the machine tests and support read the file too.

| Field | Meaning |
|---|---|
| `format` | `1`. A newer format is not touched: only recovery without saved state is offered. |
| `phase` | `Parking`, `Parked` or `BringingBack` |
| `keepParked` | `false` during a trial: any start of the service then brings the GPU back |
| `bootId` | Identifies the Windows start in which this was written |
| `since` | UTC time |
| `devices` | In the order they are parked, the GPU last |
| `devices[].id`, `.hardwareId` | Device instance ID and hardware ID |
| `devices[].kind` | `Gpu`, `Audio`, `Usb` or `Other` |
| `devices[].inf`, `.service` | The original driver, as published on this PC (`oemNN.inf`), and its service |
| `devices[].d3cold` | Registry keys that had `D3ColdSupported` before we changed anything |
| `trust` | Certificates that we added to a store and have not removed yet: `store` and `thumbprint`. Empty outside a swap. Only these are removed, so that a certificate the user already trusted stays. |

**Rules**

1. Written to a temporary file in the same folder, flushed to disk, and then swapped in.
2. Exists from before the first change until every device is confirmed back. No file means that nothing is parked, but recovery
   still looks for our driver package.
3. Unreadable, or with values that are not valid, is the same as lost. Never use a part of it.
4. Every value is checked before use: IDs must be NVIDIA PCI devices, `inf` must match `oem<number>.inf` or a plain file name
   in `%windir%\INF`, and registry keys must be below that device's own key.

Beside it: `trial.json` (GPU hardware ID, BIOS version, verdict, both readings, time) and `service.log`.
