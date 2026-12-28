# Uninstall GPU Valet

## Steps

1. Open **Settings > Apps > Installed apps**.
2. Find **GPU Valet** and select **Uninstall**.
3. Approve the administrator prompt.

## What uninstalling does

1. **Closes GPU Valet** cleanly if it is open.
2. **Brings your NVIDIA GPU back first.** If your GPU is parked, the uninstaller restores the original NVIDIA driver before removing anything.
3. **Stops safely if recovery fails.** If the GPU cannot be brought back right away, uninstalling stops and keeps the GPU Valet service and `valetctl` recovery tool so you can still recover. If Windows asks for a restart, choose **Restart** (not Shut down) and run uninstall again.
4. **Cleans everything up.** Removes the service, parked driver package, local certificate (if any), power settings, and data folder.
5. **Logs are optional.** You can choose to keep `service.log` if you are troubleshooting; otherwise it is removed too.
