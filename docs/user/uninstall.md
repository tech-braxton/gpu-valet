# Uninstall GPU Valet

## Steps

1. Open **Settings > Apps > Installed apps**.
2. Find **GPU Valet** and select **Uninstall**.
3. Approve the administrator prompt.

## What uninstalling does

1. **Closes GPU Valet** cleanly if it is open.
2. **Brings your NVIDIA GPU back first.** If your GPU is parked, the uninstaller restores the original NVIDIA driver before removing anything.
3. **Stops safely if recovery fails.** If the GPU cannot be brought back right away, uninstalling stops and keeps the GPU Valet service and `valetctl.exe` recovery tool so you can still recover. If Windows asks for a restart, choose **Restart** (not Shut down) and run uninstall again.
4. **If the recovery tool is missing or damaged.** If uninstalling says that the recovery tool is missing or damaged, run the GPU Valet installer again to repair it, and then uninstall.
5. **Cleans everything up.** Removes the service, parked driver package, local certificate (if any), power settings, and data folder.
6. **Logs are optional.** You can choose to keep `service.log` if you are troubleshooting; otherwise it is removed too.
