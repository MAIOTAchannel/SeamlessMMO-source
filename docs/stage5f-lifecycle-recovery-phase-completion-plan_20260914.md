# Stage 5F lifecycle recovery phase completion plan (P5-2 to P5-4)

Status: implementation plan. It refines `stage5f-lifecycle-runtime-integration-slices_20260913.md` P5 commits 2 to 4 after the live prerequisites (L0, L0a, D1, L1, L2+E, F) were integrated. It does not change the approved recovery state transitions, the ten packet kinds' schemas, or the Progress lifecycle recovery routes; it adds the Zone-side recovered phase progression, one control packet family for Gateway-recorded lifecycle results, the Gateway Inspect/Advance state machine, and terminal completion.

## Where the integrated system stops today

A claimed placement (`Create`, `Located`, `Takeover`, `LocatedKnown`) is silent on both sides. The Zone coordinator only speaks again for a peer replacement (`ClaimRecoveryOffer`) or when the runtime reports `RecoveryCheckpointPending` (`CheckpointRequest`). Nothing writes the next recovered sidecar generation, nothing calls Inspect/Advance, and nothing releases the bounded obligation.

## Invariants carried forward

- `OriginalC2` and the `RecoveryId` persisted before the first offer are immutable. A later Gateway resumes the same identifiers and never allocates replacements.
- Every recovered sidecar write blocks the next generation until the exact Progress checkpoint acknowledgement (`CheckpointRequest`/`CheckpointAck`). The Zone writes one generation, waits for the acknowledged checkpoint, then decides the next step from the acknowledged record only.
- The Gateway performs a Progress lifecycle mutation only after the Zone's durable intent for that exact mutation is checkpointed. A control reply reports a recorded database result; it is never the authority that created it.
- Ordinary APIs, Step 8A capabilities and gameplay never observe a recovered placement. `RecoveredActiveForDrain` spawns nothing and publishes nothing.
- Unresolved obligations remain bounded by A/ZA with no TTL eviction. Every failure path keeps the sidecar, outbox, lease and the accepted claim.

## P5-2a: Zone recovered drain progression (Zone only)

Owner: `ZoneLifecycleRecoveryTransportCoordinator.cs`, `ZonePlacementOutboxRuntime.cs` (one new worker entry point), `ZoneLifecycleAuthorityRuntime.cs` (recovered persist gate), direct tests. No wire change.

After the claim is applied and `RecoveryCheckpointPending` is false, the coordinator reads the acknowledged current record and drives exactly one transition per acknowledged checkpoint:

| Acknowledged phase | Condition | Next durable write |
|---|---|---|
| `DrainIntent` (Close or Switch intent, `RecoveryAction` None or RecoveryClose) | recovered admission fence applied in the runtime | `Draining` with the same correlations |
| `Draining` | outbox `LastIssuedSequence == LastAcknowledgedSequence`; runtime seal succeeds | `DrainReady` with the sealed outbox snapshot (`FinalSequence == LastAcknowledgedSequence`) |
| `Draining` | outbox has unacknowledged events | wait for P5-3 replay; no write |
| `DrainReady` | outbox identity and final sequence re-verified | `LifecycleIntent` |
| `Active` with `RecoveryAction == RecoveredActiveForDrain` | Gateway `RecoveryCloseBegin` accepted (P5-2b) | `DrainIntent` with `OperationIntent = Close`, `RecoveryAction = RecoveryClose`, the persisted `RecoveryId`, and exactly one new stable `RetirementId` |
| `LifecycleIntent` and later | Gateway result required (P5-2b) | none here |

Each write goes through a new worker entry `TryPersistRecoveredLifecycleAuthority(placementId, next, claim)` that rechecks the exact accepted claim, current Recovery lease, `RecoveryCheckpointPending == false`, `IsLegalDescendant`, and the frozen outbox snapshot before persisting. The write leaves the runtime `RecoveryCheckpointPending`, and the existing coordinator path sends `CheckpointRequest`. A transition whose precondition is unmet, a failed seal or a flush fault writes nothing and retries on the bounded cadence.

The coordinator publishes `RecoveredPhaseProgress(placementId, phase)` on the trace hook only; no gameplay or Connector effect.

Direct tests: `DrainIntent` to `Draining` to `DrainReady` to `LifecycleIntent` with an empty outbox and a real checkpoint round trip per generation; unacknowledged outbox holds at `Draining`; a checkpoint-pending record never writes twice; a lost lease or replaced claim writes nothing; process loss after each flush resumes at the acknowledged generation.

## P5-2b: Gateway Inspect, RecoveryCloseBegin and lifecycle result acknowledgement

Owner: `LifecycleRecoveryWireProtocol.cs` (both mirrors), `GatewayControlPackets.cs` (both copies), `GatewayLifecycleRecoveryBootstrapCoordinator.cs`, `GatewayLifecycleRecoveryVerifiedAuthorityFactory.cs`, `GatewayServer.cs` dispatch, `ZoneLifecycleRecoveryTransportCoordinator.cs` ingress, direct tests on both sides.

Add two packet kinds to the shared wire protocol, both carrying the full evidence echo, the claim, the current registration tuple and `RequestSha256`:

- `ZoneLifecycleRecoveryCloseBegin2Packet` (Gateway to Zone, kind 11). Sent only after Inspect classifies the exact claimed `Active`/`RecoveredActiveForDrain` placement as `Active` with no successor admission and no prior drain, lifecycle, retirement or transfer correlation. It carries the one stable `RetirementId` the Gateway allocates and persists in its bounded entry; a later Gateway resumes the same value from the Zone's echoed `DrainIntent` record.
- `ZoneLifecycleRecoveryLifecycleResultAck2Packet` (Gateway to Zone, kind 12). Sent after `AdvanceClose`, `AdvanceSwitch` or `PreparedCancel` returns `Ok` with classification `RecordedClose`, `RecordedSwitchHistorical`, `RecordedPreparedCancel`, or Inspect returns an already recorded result. It echoes the Progress classification, source state and final sequence.

Gateway state machine after `Claimed`:

1. On every `CheckpointAck` it holds the acknowledged record. When the record phase is `LifecycleIntent` with Close, it calls Inspect; `PendingClose` leads to `AdvanceClose`; `RecordedClose` leads directly to the result acknowledgement. Switch uses `AdvanceSwitch`; CancelPrepared uses `PreparedCancel`. `RecoveryConflict`, `LineageMismatch` and `RecoveryRequired` retain the entry in `RecoveryRequired` and are surfaced through the coordinator snapshot; nothing is sent to the Zone.
2. When the acknowledged record is `Active` with no intent, Inspect with classification `Active` and a routing owner check authorizes `RecoveryCloseBegin`. `MissingCloseResult` or any other classification retains without sending.
3. Every Progress call uses the existing exact-lease pre/post validation and retained-result rules from F0a.

Zone ingress: `RecoveryCloseBegin` is accepted only for the exact retained claim, exact current registration and `Active` record; it triggers the P5-2a `DrainIntent` write. `LifecycleResultAck` is accepted only when the acknowledged record is `LifecycleIntent` with the matching intent; it authorizes the `LifecycleRecorded` write, which is checkpointed like every other recovered write. Duplicates are idempotent; a mismatched digest, claim, registration or phase has no effect.

Direct tests: both packet kinds' shape, digest and echo checks; Inspect classification matrix; `RecoveryCloseBegin` only once per obligation and resumed by a replacement Gateway from the echoed `DrainIntent`; result acknowledgement only after a recorded Progress result; process loss between Advance and acknowledgement retains the retained response.

## P5-2c: retirement, receipt and confirmation under recovery

Owner: Zone coordinator, `ZonePlacementOutboxRuntime.cs` retirement handoff for recovered placements, Gateway coordinator completion path.

After `LifecycleRecorded` is checkpointed the Zone continues on its own: allocate the receipt identifier already fixed in the bounded obligation, persist `RetirementAccepted`, perform the existing one-shot metadata writer/OS lock/lease handoff and local leave with no gameplay effect, persist `ReceiptReady`, and send the receipt through the existing `CheckpointRequest` (the receipt is inside the record). The Gateway checkpoint of `ReceiptReady` authorizes `Confirmed`; its checkpoint moves the Gateway entry to `SuccessAckPending` for completion.

## P5-4: terminal completion and bounded release

Owner: Gateway coordinator (`Completion`, `TerminalCleanupTakeover`), Zone coordinator and runtime deletion path, direct tests.

For a `Confirmed` record with `RecoveryId` the Gateway calls `claims/complete`; a lost response is resolved by `completions/query`. `Completed` is returned to the Zone as a `LifecycleResultAck` with classification `Completed`. The Zone verifies the exact record, then releases in this order: Recovery lease release, sidecar deletion, outbox deletion, runtime slot release. Deletion is refused while the metadata owner still exists or the receipt has not been confirmed. `Confirmed` without `RecoveryId` (terminal cleanup obligations) stays retained until the ordinary retirement proof exists; this checkpoint does not delete it.

## P5-3: recovered events and Gather (deferred behind P5-2)

Recovered event replay (`recovered-events/lease`, `recovered-events/submit`) and recovered Gather (`recovered-gather/lease`, `recovered-gather/query`) attach to P5-2a's `Draining` hold. They need a Zone-side reader of the sealed outbox that yields frozen saved bytes and a Gateway lease/reissue/submit loop with authority revalidation on every await. They are implemented after P5-2 and P5-4 because the empty-outbox path already lets most cold placements complete.

## Integration order and acceptance

1. P5-2a Zone drain progression (Unity direct tests plus the transport coordinator suite).
2. P5-2b wire kinds 11 and 12, Gateway Inspect/Advance, Zone ingress (Gateway and Unity direct tests, wire parity test across both mirrors).
3. P5-2c retirement/receipt/confirmation.
4. P5-4 completion and bounded release.
5. P5-3 recovered events and Gather.

Final acceptance for this plan: real PostgreSQL/Redis and ZoneManager, a Unity Zone process killed after each durable phase and restarted, a Gateway killed between Advance and acknowledgement, an exact-digest retransmission to a replacement Gateway, and a same-owner reconnect during every retained phase. Until that acceptance passes, no slice here is described as completed live recovery.
