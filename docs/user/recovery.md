# Recovery

Keep this page on your phone in case your laptop ever freezes or your NVIDIA GPU does not come back. GPU Valet shows a QR code for it before the trial, and under **Help**.

---

## 1. If the laptop froze

1. Hold the **power button for 10 seconds** until the laptop turns completely off.
2. Wait 5 seconds, then press the power button to start Windows.
3. Sign in and **wait 2 minutes**.

GPU Valet notices the unclean shutdown and brings your NVIDIA GPU back automatically. If it still says **Bringing back** after 2 minutes, give it a few more.

---

## 2. If Windows is running, try Bring back

1. Open **GPU Valet** from the Start menu or tray.
2. Select **Bring back GPU**.
3. If GPU Valet says a restart is needed, open the Start menu and choose **Restart** (not Shut down — with Fast Startup, Shut down is not enough).

---

## 3. Recover from a terminal (works even if the service stopped)

Use this if GPU Valet says **Disconnected** or **Needs attention**.

1. Right-click the **Start** button.
2. Select **Terminal (Admin)** and approve the prompt.
3. Paste this PowerShell command and press Enter:

```powershell
& "C:\Program Files\GPU Valet\valetctl.exe" recover
```

4. Wait for it to finish.
5. If it asks for a restart, choose **Restart** in the Start menu, then run that same command once more after signing in.

This works even when the GPU Valet service is stopped or the saved state file is missing.

---

## 4. If the original NVIDIA driver was removed

If GPU Valet says the original NVIDIA driver is no longer on your PC:

1. Download the NVIDIA driver from NVIDIA or your laptop maker's support site.
2. Run the NVIDIA installer.
3. Choose **Restart** in the Start menu.
4. Open GPU Valet or run `& "C:\Program Files\GPU Valet\valetctl.exe" recover` in **Terminal (Admin)** to confirm everything is back to normal.

---

## 5. Last resort: Windows Safe Mode (by hand)

If Windows itself will not boot normally, recover the driver by hand in Safe Mode.

> **BitLocker note:** Starting Safe Mode may ask for your BitLocker recovery key. Have it ready before continuing (`aka.ms/myrecoverykey`).

1. Turn the laptop off and on **3 times** as Windows starts to open **Automatic Repair**.
2. Go to **Advanced options > Troubleshoot > Advanced options > Startup Settings > Restart**.
3. Press **4** (or **F4**) for **Safe Mode**.
4. Sign in and open **Device Manager**.
5. Expand **System devices**.
6. Right-click **NVIDIA GPU (parked by GPU Valet)** > **Uninstall device**, tick **Attempt to remove the driver for this device**, and confirm.
7. Do the same for **NVIDIA GPU audio (parked by GPU Valet)** (and any other parked NVIDIA device listed under **System devices**).
8. In Device Manager, choose **Action > Scan for hardware changes**.
9. Choose **Restart** in the Start menu to boot back into normal Windows.
10. Once back in normal Windows, open **Terminal (Admin)** and run:

```powershell
& "C:\Program Files\GPU Valet\valetctl.exe" recover
```

---

## Need help?

In GPU Valet, open **Help > Diagnostics**, load and review the diagnostics text, and save it to a file. Nothing is ever sent automatically.

![Help screen with recovery steps, copyable PowerShell command, diagnostics preview, and compatibility report](images/help-recovery.png)
