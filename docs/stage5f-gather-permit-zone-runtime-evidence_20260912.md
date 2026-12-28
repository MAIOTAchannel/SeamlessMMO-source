# Step 5F / Step4: Zone Gather permit wire and runtime slice

This slice adds only Zone-side Gather permit validation, shared outbox reservation, and control delivery. Gateway HTTP/state/replay, gameplay, channel-3 packets, close, and recovery remain unchanged.

The four V2 control packets share an exact frozen layout: full lifecycle tuple, canonical PermitId, command epoch/sequence, Gather operation, uppercase SHA-256 input hash, and frozen request byte count. Zone validates syntax and frozen equality; it neither reads command payloads nor calculates hashes.

An operation permit reserves the durable-event pending count, bytes, journal headroom, and worker slot without appending a journal frame, UUID, or event sequence. Release returns capacity only at main-loop `OperationPermitReleased` finalization. A known terminal `Faulted`/`WorkerStopped` result retires the active registry entry without receipt or tombstone; all other non-success states retain the entry and produce neither receipt nor synthetic cleanup.

The registry retains at most one tombstone per PlacementId. A replacement requires a strict command progression and an accepted new reservation; a failed replacement retains the old tombstone. Disconnect leaves permits held. Connector delivery stores one bounded PermitId control state, retries 100ms exponentially to a 2s cap in round-robin order, rechecks the current owner peer each attempt, and replaces an unsent grant with its later receipt.

Focused evidence:

- `C:\Temp\GatherPermitBackend\GatherPermit.ProtocolV2.final.trx`: 8 passed, 0 failed.
- `C:\Temp\GatherPermitConnector-focused-20260912-1030.xml`: 11 passed, 0 failed.
- `C:\Temp\GatherPermitRuntime-focused-20260912-0040.xml`: 2 passed, 0 failed.
- `C:\Temp\GatherPermitRegistry-focused-20260912-0930.xml`: 10 passed, 0 failed. These cover tombstone replacement/failed retention, external-stop unused-ticket reconciliation, worker-fatal release-pending fault, enqueue rejection, and finalizer failure.

The registry unknown-tuple test proves a request whose frozen tuple cannot be identified leaves the active permit held until an exact release. Runtime release does not expose an arbitrary “unknown” completion: its production terminal results are Faulted/WorkerStopped, which the worker-stop tests cover. The registry preserves active state for any nonterminal/unknown completion guard path.

Final Unity EditMode evidence used this frozen candidate, with the exact Unity 6000.3.16f1 executable and no `-quit`:

- `C:\Temp\GatherPermitZoneRuntime-full-final-20260912-1100.xml`: 723 total, 721 passed, 0 failed, 2 native skips.

The owned Editor child was observed exited before this record was finalized. `EditorBuildSettings.asset` was generated during the run and restored; no package, project-version, or TestResults artifact is included.
