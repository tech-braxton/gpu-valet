# Recovery

Keep this page on your phone in case your laptop ever freezes or your NVIDIA GPU does not come back.

---

## 1. If the laptop froze

1. Hold the **power button for 10 seconds** until the laptop turns completely off.
2. Wait 5 seconds, then press the power button to start Windows.
3. Sign in and **wait 2 minutes**.

GPU Valet notices the unclean shutdown and brings your NVIDIA GPU back automatically.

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
3. Type this command and press Enter:

```text
valetctl recover
```

4. Wait for it to finish.
5. If it asks for a restart, choose **Restart** in the Start menu, then run `valetctl recover` one more time after signing in.

`valetctl recover` works even when the GPU Valet service is stopped or the saved state file is missing.

---

## 4. If the original NVIDIA driver was removed

If GPU Valet says the original NVIDIA driver is no longer on your PC:

1. Download the NVIDIA driver from NVIDIA or your laptop maker's support site.
2. Run the NVIDIA installer.
3. Choose **Restart** in the Start menu.
4. Open GPU Valet or run `valetctl recover` to confirm everything is back to normal.

---

## 5. Last resort: Windows Safe Mode

If Windows itself will not boot normally:

1. Turn the laptop off and on **3 times** as Windows starts to open **Automatic Repair**.
2. Go to **Advanced options > Troubleshoot > Advanced options > Startup Settings > Restart**.
3. Press **4** (or **F4**) for **Safe Mode**.
4. Sign in, open **Terminal (Admin)**, and run:

```text
valetctl recover
```

5. Restart Windows normally.

---

## Need help?

In GPU Valet, open **Help > Diagnostics**, load and review the diagnostics text, and save it to a file. Nothing is ever sent automatically.
