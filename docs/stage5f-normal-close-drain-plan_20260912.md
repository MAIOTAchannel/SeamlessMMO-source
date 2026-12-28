# Stage 5F Zone normal-close drain

Step 6B follows the reviewed source-retirement primitive. It supplies Zone-side Begin/Ready coordination only; Gateway replacement and recorded Close belong to Step 6C. Sol planner substitution approved for this task supplied this bounded contract. No Transfer, Recovery, protocol-gate promotion, or Gateway production sender is included here.

## Identity and admission fence

`ZoneNormalCloseBegin2Packet` contains protocol 2, the full frozen C2 tuple, and a canonical RetirementId. `ZoneNormalCloseReady2Packet` adds the frozen FinalEventSequence, which may be zero. Both use control channel 1 with strict mirrored validation. Event channel 3 and V1 layouts remain unchanged.

The current authenticated Gateway may begin only its exact Active lifecycle. A registry bounded by A entries uses PlacementId as its primary key and checks the complete tuple. Exact duplicates coalesce; conflicting requests and capacity overflow have no effect. Entries have no TTL or FIFO eviction. Disconnect alone never starts a close. An already-started close survives disconnect and can bind to the current authenticated connection through an exact replay.

Begin atomically closes new event and Gather production reservations with a dedicated runtime CloseDrain marker. It does not change the Active C2, lifecycle identity, placement state, or lease generation. Tickets admitted before Begin retain their normal Commit/Cancel and DurableEnqueued callback behavior, including PendingDeath completion. Existing exact Gather releases remain legal. Sender reads, transport-proof refresh, and terminal ACKs continue during draining. The later Step 6A physical-retirement fence is separate and stricter.

## Seal and readiness

Start Seal only after admitted event reservations and commit writes, and active or release-pending Gather permits, have resolved. Count these production obligations explicitly. Do not use a blanket outstanding-ticket test that also waits for sender reads, proof refresh, ACKs, or already-durable pending events; those must continue to make progress. A completion already queued for normal main-loop delivery must not be invalidated by Begin.

Seal is started once when admission allows it. The sender continues delivering saved events and recording their terminal ACKs. Ready becomes available only when the outbox is sealed and CloseEligible at the exact frozen final sequence. Failures, worker shutdown, and unknown outcomes retain the bounded close state and produce no fabricated Ready.

Ready occupies the same bounded registry entry and is sent fairly to the current exact peer, with coalesced exponential backoff from 100 milliseconds to two seconds and the existing queue threshold below 64. Enqueue success, a zero transport queue, and transport ACK do not release the obligation.

The next exact `ZoneSourceRetire2Packet` supplies the semantic transition: stop Ready retries only after Step 6A actually accepts the same C2, RetirementId, and final sequence with RetirementReason `Close`. A rejected, early, wrong-reason, or capacity-blocked retirement leaves Ready retrying. Accepted exact duplicate retirement is also sufficient. Step 6A then owns physical cleanup and its receipt-confirmation obligation; its fence and lifecycle retain admission safety. A source-retire request without a normal-close entry remains available to the separately planned Transfer path.

## Acceptance

Direct tests cover mirrored field order and every identity conflict; Begin versus reservation; pre-Begin Commit/Cancel and exact permit release; new reservations rejected; saved events sealed and ACKed before Ready; empty sequence zero; PendingDeath callback preservation; exact duplicates, A-boundary capacity and conflicting IDs; saturation, fairness and capped retries; disconnect, reauthentication, old-peer rejection; wrong or rejected source retirement retaining Ready; accepted exact retirement transferring ownership; and fault/shutdown paths without fake readiness or a second accepted Seal. Tests distinguish sender controls allowed during CloseDrain from controls rejected during final physical retirement.

Actual Gateway Close HTTP, successor admission, lost Gateway state, Transfer and Recovery remain required later acceptance and are not established by Step 6B tests.
