# Stage 5F Step 6C: Gateway normal replacement plan

## Scope and boundary

This slice replaces an active normal Gateway source only after the old source has drained and closed. It owns Gateway/coordinator/client/test code and this evidence path. Unity, Zone runtime packet definitions, and the two 6B control-packet types remain owned by 6B; this slice must not duplicate their types or change the compiled gate. Transfer/Switch/cross-Gateway/process-loss recovery flows are not implemented here: an unavailable required old source/body/proof enters `RecoveryRequired`.

## Frozen replacement state

After Hello authentication, the Gateway performs an O(1) exact active-source lookup and reserves one globally bounded `Z*A` and per-zone `A` replacement slot before modifying the old session. It freezes the old full C2 tuple and current Zone authority, incoming auth/peer/desired zone, and a new retirement id. Until the final handoff, staged admission is separate from `Sessions` and placement admission: it emits no accepted state, old/new gameplay, normal Gather admission, or candidate projection. Normal `TerminateSession(ClientLeave)` and replacing an Active placement with Prepare are forbidden in this path.

Same-auth replacement may issue the exact frozen Register early to obtain a new consumer while keeping placement/Accepted at zero. The new consumer replays/releases the old Gather and closes the old placement. Different-auth replacement performs no Register before close/source retirement; it pins the retained old current consumer. A superseded old consumer, missing frozen body/source, cross-Gateway ownership, or process loss is `RecoveryRequired`.

## Drain, close, and source retirement

Replacement starts a Gather drain seam. It blocks new normal commands/Gather/candidate claims; existing Grant, HTTP, replay, and release converge. It may proceed only when no Gather exists or the exact release receipt has reached `CandidatePending`. Projection in flight is exactly aborted back to pending, while offline producer event ACK behavior remains intact.

The Gateway sends one exact `NormalCloseBegin` for the frozen C2 to the same-manager/name/generation current Zone peer using a bounded RR schedule. Only an exact Ready from that peer/full tuple/retirement id freezes `FinalEventSequence`; a generation change is recovery-fail. The immutable Close body contains the old placement and final sequence plus the drain consumer. `Unknown`, `Busy`, `Unavailable`, and `Canceled` retry the identical body. `ConsumerSuperseded` may switch only same-auth after exact new-consumer Register, retiring the old attempt and constructing a new immutable body; stale identity/final sequence, different-auth supersession, and `SessionExpired` recover-fail. The Zone Close response has no Recorded flag: only strictly validated `Ok` for the immutable request, backed by the DB's idempotent Closed/Sealed result, begins `SourceRetire`.

SourceRetire carries `Reason=Close`, the frozen old full C2, the same retirement id, and final sequence. Only the same-manager/name/generation current Zone peer's exact receipt is accepted. Receipt atomically moves any candidate, without rewriting its original placement tuple, to an opaque retired-source proof bound to validated Close+receipt; then it retires the active source/placement bridge and detaches the old session with a reference-CAS that never removes new ownership/session. Common `TerminateSession` and Zone ClientLeave are not used, and Confirm is queued.

## Confirm and successor handoff

Confirm retries boundedly and only after the retire receipt. Its only Gateway-observable success is acceptance by the current same-generation peer's bounded ReliableOrdered queue; queue drain/ACK does not prove Zone handler execution. Only queue acceptance starts successor work. Same-auth uses the staged Register. Different-auth then performs Register→strict Ok→pending placement reserve→handoff and advances SessionEpoch; replacement state remains until handoff succeeds. A fresh C2 becomes activated and receives SessionAccepted before the candidate gets its current projection target; only that target receives Kind 3 plus terminal. The source proof remains separate from target C2 and releases only after candidate completion.

Begin/Source/Confirm pending maps are bounded by `Z*A`, per-zone `A`, queue under 64, exact duplicate coalescing, and RR 100ms to 2s. Only exact current-peer rebind resets retry. Confirm has a bounded same-process confirmed-close proof cache; a late exact receipt can requeue Confirm even while a candidate retains its retired-source proof. Cleanup-only Confirm requires a current authenticated Zone, exact receipt, same-process validated Close proof, and absence of old active/lifecycle/pending-admission state, active or release-pending permit, and conflicting replacement; `CandidatePending` alone is permitted. Any cache miss or process restart is `RecoveryRequired`; queue drain is never a semantic ACK. If the staged peer disconnects, an already-started Close persists through bounded `AwaitSuccessorPeer` and resumes only on exact reauthentication.

## Direct verification

Tests cover same-auth Unknown Gather readonly replay/release through Begin/Ready/DB Close/retire receipt/local retire/Confirm/new accepted/canonical candidate; different-auth Register is zero before receipt and follows Confirm enqueue→Register→pending reserve→handoff; old consumer supersession recovery; every peer/generation/full-C2/id/final-sequence/reason/receipt substitution; exact retries and stale completions; capacity `A`/`Z*A`; reauth at each phase; partial retire/Confirm enqueue failure with new Register/placement zero; pending-reserve failure retaining replacement state; candidate-retained late exact Receipt reConfirm; common Terminate/ClientLeave zero; source-proof/target separation; cleanup-only positive/cache-miss recovery; executable HTTP Register/Close ordering; and the unchanged B2 full Gateway matrix with all existing assertions.

Remote V2 re-Hello on the same client socket follows this same replacement protocol. The old shortcut that emitted ClientLeave, reused the placement, and accepted without Close was removed from the malformed-control fixture. The fixture still proves malformed rejection, old-owner isolation, and rollback suppression, then proves one recorded Close, SourceRetire/Confirm, and a distinct successor placement.

A current Zone peer replacement also keeps the frozen old C2 rather than starting a fresh Recovery placement. The new same-manager/name/generation peer first receives an exact `ZoneAdmissionCommitted2` replay. NormalClose Begin, Ready, SourceRetire, and successor Accepted remain blocked until that peer returns the exact commit receipt. The actual-host fixture disconnects the old peer, establishes a new current peer, withholds that receipt, checks Begin/Accepted remain zero, then verifies the old tuple closes exactly once on the new peer and the successor receives a distinct placement. A different generation remains outside this same-process rebind path and requires Recovery.

The executable-host tests in this slice use the real Gateway UDP and HTTP forwarding surfaces with deterministic HTTP handlers. The real Postgres/Redis Progress-service acceptance case is tracked separately by the approved Gather actual-database acceptance slice.

## Final evidence

- Coordinator, local retirement, Gather drain, placement bridge, and Zone owner-binding direct tests: `P:/Temp/seamlessmmo-6c/6c-direct-refreeze2.trx` — 77 passed, 0 failed.
- Cleanup exception retry through the coordinator, including foreign-authority rejection and successor release: `P:/Temp/seamlessmmo-6c/6c-cleanup-owner-freeze3.trx` — 1 passed, 0 failed.
- Executable host same-auth, different-auth, incoming reauthentication, and Zone-owner rebind cases: `P:/Temp/seamlessmmo-6c/6c-actual-four-freeze1.trx` — 4 passed, 0 failed.
- Max sequence, malformed control, deferred cleanup, Unknown replay, and current-Zone event event cases: `P:/Temp/seamlessmmo-6c/6c-regression-freeze1.trx` — 13 passed, 0 failed.
- Full GatewayServer test project: `P:/Temp/seamlessmmo-6c/6c-gateway-full-final.trx` — 1063 total, 1061 passed, 0 failed, 2 skipped.
