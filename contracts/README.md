# Contracts

What the parts of GPU Valet agree on. **Changes go through the coordinator**, who tells every worker.

| What | Where |
|---|---|
| Names, folders, pipe, GUIDs | [`Names.cs`](../src/GpuValet.Contracts/Names.cs) |
| Commands, states, refusals and other fixed words | [`Vocabulary.cs`](../src/GpuValet.Contracts/Vocabulary.cs) |
| Messages | [`Messages.cs`](../src/GpuValet.Contracts/Messages.cs) |
| Wake count | [`Wakes.cs`](../src/GpuValet.Contracts/Wakes.cs) |
| Message framing and strict JSON | [`Frame.cs`](../src/GpuValet.Contracts/Frame.cs), [`Fields.cs`](../src/GpuValet.Contracts/Fields.cs) |
| Saved state | [`saved-state.md`](saved-state.md) |
| Driver hashes, `valetctl`, setup and test build | [`build-and-test.md`](build-and-test.md) |
| What the user agrees to | [`Consent.cs`](../src/GpuValet.Contracts/Consent.cs) |
| Attackers, and what stops them | [`threat-model.md`](threat-model.md) |

## A conversation

1. The client connects with `PipeClient.ConnectToServiceAsync`. It asks for no more rights than it gets, and checks that the process at
   the other end is the `GpuValet` service. Do not open the pipe in any other way.
2. It sends requests. Each gets one reply with the same `id`. A message that cannot be read gets `BadRequest` without an
   `id`, and then the service closes the connection.
3. `StartTrial`, `CancelTrial`, `Park`, `BringBack` and `PauseForUpdate` are answered at once. *Accepted* only means started.
   `GetStatus` tells how it goes, in `operation` and `step`, and how it ended, in `lastOperation` and `lastOutcome`.
4. After `Subscribe`, the reply holds the current status. A new status follows after every change, and with new battery values
   at most every 5 seconds. None are sent for battery values during a trial.
5. Operations do not belong to a connection. They go on if the client goes away.

**Limits:** 16 connections, 4 for each process. `GetReadiness`, `GetGpuUsers` and `GetDiagnostics`: 4 at a time for all clients together, and
4 waiting for each connection. A message has to be complete within 5 seconds after it began, and a client has 5
seconds to take what the service sends. Without `Subscribe`, a connection is closed after 2 idle minutes.

`GetGpuUsers` is refused if there is no true answer: `Busy` while something runs, `Failed` if the NVIDIA driver does not answer. For
parking, no answer counts as in use (`GpuUsersUnknown`). The driver cannot answer yet when the GPU has only just been brought back, so
the service asks again for up to 10 seconds first. What `GetReadiness` says can be over a moment later: ask again before relying on it.

While parked, `GetReadiness` never wakes the GPU. `TrialNeeded` is only a `Notice` there, as it does not block the trial.

`Subscribe` events and replies can arrive in any order. Only a reply has an `id`. Every status has an `order` that counts up: drop one
with a lower number than the last one of the same connection.

If the saved state is lost or from a newer version, `GetReadiness` is refused (`Busy`, `RestartNeeded` or `Failed`), as nothing can be said.

`GetWakes`, `ResetWakes`, `TrackWakes` and `StopTrackingWakes` work in every state. `TrackWakes` and `StopTrackingWakes` take no
fields, are harmless if tracking is already in that state, and send subscribers a new `Status` (with `tracksWakes`, missing means
`false`). `ResetWakes` clears the count without changing the switch. No event is sent for a new wake: ask again while somebody
looks. The count is a few seconds behind, as Windows hands its events over late. `GetWakes`, `TrackWakes` and `StopTrackingWakes`
are refused with `Failed` only if the service cannot count at all. In `WakeReport`, `tracking` is the switch (missing means
`false`), `trackingSince` is when it was last switched on (UTC, null while off), `since` is when the count was last cleared, and
`watching` is true only while events really arrive (`tracking` true with `watching` false means tracking is on, but Windows does
not tell right now).

## Which commands work when

| State | Allowed, besides the reading commands |
|---|---|
| `Normal` | `StartTrial`, `Park`, `PauseForUpdate` |
| `Trial` | `CancelTrial` |
| `Parking`, `BringingBack` | none: `Busy`, and `NothingToDo` for `CancelTrial` |
| `Parked`, `Replaced` | `BringBack`, `PauseForUpdate`; in `Replaced` also `Park` |
| `RestartNeeded` | none: `RestartNeeded` |
| `NeedsAttention` | `BringBack` |

`BringBack` and `CancelTrial` in `Normal` answer `NothingToDo`.
