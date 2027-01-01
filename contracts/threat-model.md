# Threat model

## What we protect

1. **SYSTEM rights.** The service must not become a way for a program to gain them.
2. **The driver.** Nobody else's file may be signed or installed through us.
3. **The PC's trust in certificates.** Nothing that outlives its purpose, and no key that anyone could reuse.
4. **The way back.** The original driver can always be restored.
5. **Privacy** of diagnostics and reports.

## Who we expect

| Attacker | Can | Must not be able to |
|---|---|---|
| A program running as the user | Talk to the pipe, read our folders, start and stop the app | Gain SYSTEM rights, choose what is installed, change our files or saved state |
| Another user of the same PC | The same, when signed in | The same |
| Somebody on the network | Reach the PC | Reach the pipe |
| Somebody who offers an altered download | Put anything in it | Pass the published checksums and, for signed releases, the signature |

An administrator can already do everything that we can, so we do not defend against one.

## Accepted

- A program running as the user can park the GPU or bring it back. That can close nothing and loses no data, but it can be a
  nuisance. The service allows one operation at a time and waits 5 seconds between two.
- A program running as the user can read the wake count, which names programs that woke the GPU, also those of other users of this PC, and can start it
  anew. Any local interactive user can also switch wake tracking on or off; the effect is a little processor time while on, or a count that stops without erasing earlier results, and nothing else. `GetGpuUsers` names programs as well.
- A crash of the firmware while the GPU powers on cannot be prevented by software. It can be survived: recovery runs at the
  next start.

## Threats and answers

| Threat | Answer | Checked by |
|---|---|---|
| Commands that carry paths, IDs or code | There are none; unknown fields are refused | Contract tests |
| Huge, broken or endless messages | Length checked before memory is taken; time limit per message; limit on connections | Contract and Engine tests |
| Fake server on our pipe name | First instance only; the client checks the process. The app contains no call that connects without that check | Contract, Engine and App tests |
| Service passes on the caller's rights, or takes them | It never impersonates. Clients connect with identification only | Review |
| Planted `nvidia-smi.exe`, DLL or script | Full paths; no third-party DLLs; no scripts at run time | Review |
| Driver files swapped between check and use | Copied to an admin-only folder first, then checked there | Machine tests for altered files and for the folder; the moment in between by review |
| Altered saved state | Admin-only folder, and every value is checked | Engine tests |
| Saved state held open, so that the service cannot use it | Ordinary users cannot open the state files | Engine tests |
| Our lock made beforehand, so that the service cannot start, or so that it and `valetctl recover` run at the same time | It is ignored, and a file that ordinary users cannot open keeps the two apart | Engine tests |
| BladeEco's lock made beforehand, so that both apps switch the GPU at once, or so that the GPU stays off | It is used all the same, as BladeEco does. While it is taken or cannot be used, nothing is parked (`Busy`). Bringing the GPU back goes on without it after 2 minutes. Only then can both be at work, if BladeEco takes longer than that | Engine tests |
| Data folder made beforehand by another user, or a link in its place | Owner and permissions are set at each start; links are refused. Cleaning up removes a link itself and never goes through it, checked on the open handle and not by path, so that nothing outside the folder can be changed or deleted | Engine tests; machine tests only that users cannot write there |
| A file that looks like BladeEco's, so that nobody can park | It counts only in a folder that administrators own, as BladeEco makes it each time | Engine tests |
| An INF or our log held open, so that recovery stops or a switch is slowed down | The name in the driver store decides; the log grows for a while instead of waiting | Engine tests |
| Endless slow questions from clients that come and go | Few at a time, and dropped once their client is gone | Engine tests |
| Signing key left behind | Made as not exportable, deleted right after use, and checked | Machine tests |
| Certificate trusted for longer than needed | Trusted only during a swap; checked again when the service starts | Machine tests |
| Service settings changed by a user | Default service permissions, checked after installing | Machine tests |
| Release job signs something it should not | Protected environment with approval by hand; pinned actions | Review |
| Names of programs in the wake count | Without their folder, in a file for administrators only, and not in the diagnostics. The user who asked Windows Management is in the event, but is not read | Engine tests |
| Personal details in diagnostics | Left out, and shown to the user before saving | Engine tests |
