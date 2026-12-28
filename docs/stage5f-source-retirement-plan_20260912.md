# Stage 5F Zone source retirement

Step 6A supplies the Zone primitive for retiring a source placement after a recorded Close, or a future recorded Switch. Gateway normal-close orchestration, Transfer, and Recovery are separate slices. Sol planner and independent Sol review approved this refinement of the gameplay/lifecycle plan.

## Wire and authority

The previous request/receipt pair is refined to three mirrored control packets. A reliable transport ACK does not prove that the receiving application processed a receipt.

- `ZoneSourceRetire2Packet`: protocol 2, the entire existing C2 placement tuple including purpose/TransferId, a canonical RetirementId, RetirementReason, and FinalEventSequence greater than or equal to zero.
- `ZoneSourceRetireReceipt2Packet`: the same fields and a stable, once-generated ReceiptId.
- `ZoneSourceRetireConfirm2Packet`: an exact echo of the receipt.

All identifiers and tuple fields use the existing strict validators and backend/Unity field-order parity. They remain on control channel 1; the bounded event channel 3 is unchanged. RetirementId is a correlation value, not proof of a database result. Gateway production emission requires a strictly validated recorded Close/ Switch for the exact frozen source and final sequence. That production sender is implemented in later orchestration work.

RetirementReason follows RetirementId and precedes FinalEventSequence in all three packet mirrors. Its only values are ordinal-exact `Close` and `Switch`, copied and compared through request, receipt, confirmation, and retries. Gateway derives it from the recorded operation. It is independent of C2 AdmissionPurpose, which describes how the source was entered. Local leave uses transfer semantics only for Switch, preserving normal Close ID recycling and avoiding delayed self-despawn or premature ID recycling during Switch. Direct tests cover all four Initial/Transfer admission and Close/Switch retirement combinations, malformed reasons, and conflicting confirmation reasons.

Zone independently requires the current authenticated Gateway capability, exact local C2/lifecycle, sealed and close-eligible storage, the same final sequence, and no unresolved admitted ticket or active Gather permit. Disconnect by itself initiates no retirement.

## Bounded state and completion

Reserve an unconfirmed receipt obligation before starting physical retirement. This ledger has capacity A and is keyed primarily by PlacementId with exact lifecycle validation. At most one obligation exists per placement. Only an exact duplicate tuple/RetirementId/final sequence coalesces. A conflicting request cannot allocate another slot or start another physical close. A full obligation ledger rejects admission before physical effects.

Physical retirement succeeds once. Sender and permit cleanup must succeed before lifecycle admission capacity is returned. Each cleanup step has explicit progress: exact or already-absent state can complete, a foreign state cannot, and an exception retains the unfinished step for a later main-loop drain. The runtime close is never repeated after its successful completion.

Local player cleanup retains its frozen entity identity and bounded progress even after removing its session-map entry. An opaque one-shot claim completes only after the remaining entity cleanup succeeds; abort or exception returns unfinished work for retry. Dequeueing a request is not completion. ReceiptReady is reached only after all mandatory local cleanup. Exact duplicate notifications are coalesced, and queued cleanup remains charged to its bounded obligation.

Physical active capacity and the small receipt obligation are separate ledgers. Unconfirmed obligations have no TTL or FIFO eviction. Current authenticated exact Confirm is the only acknowledgement that releases an obligation. Confirmed receipts may occupy a separate cache bounded by A, and only confirmed entries may be evicted. Late duplicates cannot start a second physical retirement. New legitimate session/consumer admissions use their fresh C2 identity and are not blocked by old receipt cache entries; routing fence tokens are never numerically ordered across identities.

Retry uses the frozen source binding and the current authenticated transport, independent of session maps removed during player cleanup. The control queue threshold remains below 64, retries are coalesced and fair, and backoff grows from 100 milliseconds to a two-second cap while semantic confirmation is pending. A transport queue reaching zero cannot release the obligation. Old peers and wrong tuples have no effect; reauthentication can replay the frozen old tuple without rewriting its history.

## Required verification

Direct tests cover unsealed/pending-event/active-permit rejection, each tuple/final-sequence conflict, atomic duplicate reservation, A-boundary backpressure, physical completion exactly once across retries, sender/permit refusal and repair, and exceptions after session-map removal. Real Connector/NetPeer tests cover saturation, semantic Confirm loss, disconnect and reauthentication, old/wrong peer rejection, stable receipt replay and bounded queues. Confirmed-cache eviction, a new SessionEpoch, same-session newer ConsumerEpoch with fresh claim/attempt/placement, and shutdown/disposal without synthetic confirmation are also required. Final backend parity and the affected Unity regression suites follow the last code changes.

These tests accept only the Zone primitive. They do not claim Gateway Close/Confirm orchestration, process-loss recovery, or final Release readiness.
