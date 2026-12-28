# Stage 5F gameplay and placement lifecycle wiring plan

## Scope and fixed prerequisites

This plan connects the approved Zone durable outbox, lifecycle registry, sender, and Gateway event bridge to progress-producing gameplay. It covers enemy death, Gather admission, initial-versus-transfer placement identity, normal close, transfer switch, and explicit recovery. It does not change combat balance, gathering rewards, transfer presentation, protocol gate 1, or the Stage 6 publication boundary.

Step 1 wire changes and step 3 onward gameplay wiring start only after both E2a adapters are integrated. Step 2 runtime/worker-only tickets may proceed after the Unity adapter is integrated, in a separate worktree with no backend adapter, sender, host, coordinator, lifecycle, gameplay, or packet changes. The existing E2a packet files stay frozen until the first wire slice below updates the backend and Unity mirrors together. Protocol gate 1 remains while the implementation slices are reviewed. After all slice acceptance passes, the final-candidate step changes it once to 2 and validates that exact Release artifact; no runtime bypass is added, and overall approval waits for those final results.

The invariant is: no gameplay action may expose success or destroy its source state before the operation that can produce progress has obtained bounded admission and reached its specified durable boundary. Timeout, disconnect, storage uncertainty, ownership loss, and shutdown retain the operation or fail closed; they do not infer success and do not free authority early.

## 1. Add explicit placement purpose to the mirrored wire

Update the backend and Unity packet mirrors, layout tests, validators, tuple copies, hashes, cleanup packets, commit/receipt handling, and native fixture in one slice. Every full C2 placement tuple gains:

- `AdmissionPurpose`, exactly `Initial` or `Transfer`;
- `TransferId`, empty for `Initial` and a canonical lower-case UUID for `Transfer`.

Do not reuse `AdmissionAttemptId`, the existing integer transfer display sequence, or another UUID. A prewarm may prepare storage and routing, but it does not become an Active lifecycle and cannot emit `ZoneVisited`. Destination activation and `ZoneVisited` use the same frozen `TransferId`; the event requires `EventId == TransferId`.

The native Gateway/Unity pair fixture is maintained in its own worktree and is not edited during this wire slice. After its integration, update that fixture with the explicit Initial purpose and empty transfer ID, then rerun the native pair and mirror-parity checks before Step 1 can be accepted.

Unknown enum/text values, an Initial tuple with a transfer ID, a Transfer tuple without one, a differing duplicate, and trailing or malformed wire data are rejected with no lifecycle, HTTP, store, UDP success, or event effect. Existing V1 layouts and gate 1 behavior remain byte-for-byte compatible.

## 2. Split gameplay admission into a one-shot ticket

Extend `ZonePlacementOutboxRuntime` and its worker with a one-shot reservation ticket. The reservation is acquired under the runtime gate before gameplay side effects and charges all resources needed by one event: pending count, encoded payload bytes, physical Enqueue plus future maximum ACK and Seal room, one runtime data job, and one worker queue slot.

The worker reservation and runtime reservation are one atomic admission decision. A ticket belongs to one runtime, lifecycle identity, placement, and draft. It has exactly three terminal states: committed, canceled, or shutdown-faulted. Foreign, stale, double, or conflicting use is rejected.

`RequestShutdown` stops new reservations and freezes a shutdown ordinal, but a ticket reserved before that fence must still be accepted by exactly one `Commit` or `Cancel`. Commit transfers the reservation into the existing worker job without a second capacity race. Cancel releases every charged count and byte exactly once. Shutdown becomes ready only after all pre-fence tickets and their worker completions have resolved. Synchronous callers always keep the ticket in `try/finally` and cancel it unless commit has consumed it.

No public constructor or mutable reservation handle may bypass the runtime and lifecycle checks. Fatal worker or uncertain append outcomes retain the existing fail-closed runtime state; they do not synthesize a cancel after bytes may have been written.

## 3. Enemy damage and pending death

Configure one internal server-only admission seam on enemy `EntityHealth` so every player-to-enemy path using `ApplyDamage` is covered, including `ServerCombatSystem`, `ServerSkillCombatSystem`, `ProjectileMovement`, and reflected damage from `PlayerCombatState`. The seam resolves the attacker entity to the killer player's exact committed Active placement; the enemy contributes only its definition and an entity-instance/generation fence. An enemy never supplies the outbox lifecycle identity.

After the existing basic source/target, hostility, and dodge checks, but before `DamageFilter`, acquire an `EnemyKilled` ticket from the killer player's exact current committed Active lifecycle. Admission failure returns without invoking the filter, changing HP, emitting combat/death packets, or applying reflection/shield side effects. Invoke the filter once after admission:

- filter exception, zero damage, or nonlethal damage cancels the ticket in `finally` and preserves the current return/damage semantics;
- lethal damage commits the already reserved ticket before changing the entity to a death transition;
- a shutdown race cannot reject that commit merely because reservation admission already succeeded.

Add an explicit `PendingDeath` state or equivalent generation-fenced transition. A lethal hit records its final damage only in this private pending transition; it does not set public `currentHealth` to zero or fire `Damaged`/`Died` yet, because either can drive existing client death presentation. Before the main-loop `DurableEnqueued` completion for the exact enemy instance/generation, killer session, placement, and ticket, do not set final `Dead`, disable colliders, broadcast death, call `ReportEnemyDefeated`, notify `IEnemyDeathListener`, despawn, schedule replacement, or show reward/progress success. Further damage and AI actions treat PendingDeath as unavailable without producing another event.

After exact durable completion, apply the held lethal damage on the main thread, set public HP to zero, and preserve `EntityHealth`'s existing `Damaged` then `Died` event order. The existing death handler then runs once in its current relative order: final Dead state and local stop, collider changes, death broadcast, listener/despawn flow. In remote V2, do not call the legacy `ReportEnemyDefeated` reward path, because the durable `EnemyKilled` event is the sole progress mutation. V1 retains its existing behavior. A stale callback, `PersistedButFenced`, storage failure, worker fatal, or unknown durability leaves the entity pending and closes new progress-producing gameplay admission.

## 4. Gather uses an exact one-operation permit

The client continues to send Gather to Gateway, but a remote V2 Gateway may not call the mutating normal-command endpoint until the current committed Zone grants a permit. An advisory open/closed flag is insufficient because capacity can change between the check and HTTP dispatch.

Add mirrored bounded control packets for permit request, grant, release, and release receipt. They bind:

- the full current committed placement tuple;
- the existing normal command identity: user, session and consumer fences, command epoch, sequence, operation `Gather`, and canonical input hash;
- one canonical stable `PermitId` generated once for that command attempt.

The Zone grants only from the exact current authenticated Gateway and exact Active lifecycle. Grant admission uses the same bounded runtime ledger as event admission and reserves one worker/data operation with configured worst-case bytes and journal headroom. It does not append an `EnemyKilled` or `ZoneVisited` event and does not consume a placement event sequence.

For an ordinary first attempt under the unchanged current consumer, Gateway freezes one Gather request, retains one in-flight state per command identity, and starts dispatch only after the exact grant. At most one HTTP attempt is active; timeout or unavailable/unknown completion retries that same frozen request under bounded backoff while its original consumer/session fence remains current. Exact duplicate client requests coalesce; a different hash for the same epoch/sequence rejects. The permit remains held across timeout, unavailable/unknown result, peer disconnect, and owner reconnect. A recorded terminal or a validated deterministic non-mutating rejection starts exact release; the Zone frees capacity only after matching release and Gateway retires its retry only after matching release receipt.

Reliable control sends use the existing per-peer queue threshold below 64, 100 ms to 2 s capped retry, current-peer checks, and fair round-robin work. State is bounded by configured permit capacity, one frozen payload and one current-peer reference per permit, with no peer or retry history. Old-peer grants/releases/receipts have no effect. A newly authenticated current owner may continue an obligation only by replaying the original frozen placement and command tuple; it does not rewrite the old tuple to its new peer identity.

Owner replacement while an old Gather is unknown uses a separate read-only normal-command replay endpoint. Before `NotRecorded` can authorize reclamation, Progress must have committed a newer consumer/session fence that makes the former HTTP authority unusable. The endpoint authenticates that current fence separately from the frozen old command key, then locks the same user, recomputes the exact canonical hash, and reads the old result. If an old POST already holds the user lock, the fence/query waits and observes its commit; if the new fence wins, the delayed old POST is rejected before mutation. A recorded result completes canonically. Absence returns `NotRecorded` without changing state, sequence, cooldown, result, revision, or outbox; Gateway then releases the old permit and completes that old attempt as retryable owner loss. It never rewrites or posts the old frozen envelope under the new consumer. A later Gather is admitted as a new permit attempt using the current consumer/session and the command epoch/next sequence returned by canonical session state, with a new PermitId and recomputed hash. Without the database fence, NotRecorded cannot release the old permit. An ordinary mutating POST is never used as a replay probe.

Unknown results remain bounded because each unresolved command retains one permit and one frozen request; capacity then rejects new progress-producing actions. Close or recovery may reclaim an orphan permit only after the same command has converged to a recorded result or a verified NotRecorded result under the replacement authority.

## 5. Preserve the canonical event projection

The current event bridge's terminal token is not itself a player projection. The gameplay slice must not drop the validated `ProgressServerEventResponse` and then claim that XP, kill, or visit UI is complete. Use one of two explicit paths: carry the exact validated Player/revision/changed-domain response through the main-loop completion, or trigger the existing current-consumer canonical read/invalidation path for that revision. Do not reconstruct progress from the Zone event or terminal outcome.

Before publishing a player batch, recheck the current session, consumer claim, routing owner, source event identity, and monotonic revision. Apply the canonical snapshot through the same projection ordering used by normal progress, and durably acknowledge its Progress outbox revision through the current consumer. A late old-owner response has no client or cache effect. `EnemyKilled` and `ZoneVisited` success UI appears only from this acknowledged canonical projection; a recorded event in the database or a terminal packet alone is not visible success.

## 6. Placement close, transfer, and recovery order

Normal session replacement uses this order: stop new gameplay reservations and Gather permits, resolve or retain all admitted tickets, durable Seal, terminal ACK of every saved event, recorded `ClosePlacement(final_event_sequence)`, exact close result, then exact source-retire control/receipt, local lifecycle/slot retirement, and new session creation. Disconnect alone does not close or free a placement.

Transfer preserves the existing Progress `SwitchPlacement` transaction. Prepare the destination with purpose Transfer and its frozen `TransferId`. Stop new source progress-producing operations and new skill executions; wait at most the existing three-second bound for every in-flight skill execution to reach success, failure, or timeout instead of dropping its pending correlation. Freeze the per-skill cooldown deadlines with source runtime generation and source placement in the signed handoff. The Prepared destination verifies and imports that handoff and returns an exact ACK before Switch. Resolve Gather permits, Seal the source, and drain terminal ACKs. Then call `SwitchPlacement(source, destination, sourceFinalSequence)`, which atomically records the source as Closed and destination as Active. Do not issue an independent source `ClosePlacement` before or after a successful Switch.

Only after the recorded Switch, exact current destination commit, and matching imported handoff may the destination execute skills or append `ZoneVisited(TransferId)`. It accepts execution only for its new runtime generation and Active placement; the source rejects the old generation after Switch. Cooldowns remain intentionally nonpersistent across process loss, but a normal transfer preserves them through the signed handoff. Prewarm, Ready, or an unrecorded Switch emits no visit. Source lifecycle/slot retirement uses the same exact source-retire control/receipt only after destination commit and `ZoneVisited` reaches `DurableEnqueued`; it is not another Progress close. Client progress presentation waits for the ACKed canonical snapshot produced by the visit result.

The lifecycle slice adds a full-tuple idempotent source-retire request, receipt, and application-level confirmation, as refined in [the source retirement plan](stage5f-source-retirement-plan_20260912.md). Gateway may issue the request only from a recorded exact Close or Switch result. Zone accepts it only from the current authenticated Gateway when the matching local outbox is sealed and close-eligible at the exact final sequence. An old peer, wrong tuple, early request, or changed result has no effect. Zone returns physical admission capacity only after exact retirement and mandatory cleanup, retaining a separately bounded receipt obligation until current authenticated confirmation. Gateway retains bounded state and confirms only after accepting the receipt and committing its local retirement state. A reliable transport ACK cannot substitute for that confirmation. A new current owner may replay the frozen old retirement tuple after authentication. Duplicate exact requests return the same receipt without a second close or slot release.

Recovery is a separate explicit capability. It starts only after the old generation is fenced, opens existing storage only, and never falls back to `CreateNew` for missing or unknown storage. The recovery owner replays saved bytes, records terminal ACKs, Seals, and then performs the required recorded Close or Switch. Missing, corrupt, or unreachable storage retains the old lifecycle/session and blocks advancement pending an explicit disaster-recovery decision.

## Implementation order and ownership

1. Mirrored purpose/TransferId packets, strict validators, packet parity, and native fixture.
2. Runtime/worker one-shot reservation ticket and shutdown fence tests, without gameplay callers.
3. Enemy `ApplyDamage` gate, PendingDeath, exact main-loop completion, and remote/V1 death-path separation.
4. Gather permit packets, Zone permit registry, Gateway state machine, and read-only Progress replay endpoint.
5. Canonical event response/read projection through current-consumer invalidation and acknowledgement.
6. Source-retire request/receipt/confirmation, normal close orchestration, and bounded permit cleanup.
7. Transfer Switch orchestration, destination visit append, source retirement, and client projection ordering.
8. Explicit Recovery wiring with OpenExisting only.
9. Cross-process actual-host acceptance, then final gate promotion and Release candidate validation.

Each slice has one writer per file set and a separate Sol review. Backend and Unity packet mirrors are changed in the same slice. E2a sender/adapter files are not reopened by gameplay work unless their public internal contract is proven insufficient first.

## Direct acceptance

The required direct tests are:

- reservation at every exact count/byte/worker boundary; enqueue competition after reservation; commit versus shutdown; cancel in zero/nonlethal/filter-throw paths; double/stale/foreign use; shutdown waits for every pre-fence ticket without an unbounded wait;
- all four player-to-enemy caller groups reject before `DamageFilter` when full; lethal damage has no death/collider/broadcast/listener/despawn/reward effect before exact DurableEnqueued; one completion produces one event and one death; stale and uncertain completions produce no success; V1 remains unchanged;
- real Gateway/Zone/Progress Gather flow with HTTP/store/pubsub/client effects zero before grant, exact recorded success after grant, wrong tuple/hash/peer effects zero, Unknown retaining its permit, exact release receipt, queue saturation fairness, owner reconnect, and recorded replay through the read-only endpoint without an historical permit;
- recorded event responses reach the client only as an exact monotonic canonical snapshot through the current consumer, with old-owner/old-revision effects zero and the Progress outbox revision acknowledged; terminal-only and database-only states produce no UI success;
- Initial and prewarm produce zero visits; exact Transfer produces one visit with `EventId == TransferId`; wrong and duplicate tuples do not duplicate it; skill pending drains within the existing bound, signed cooldown handoff is imported and ACKed while Prepared, tampering/duplicate ACK/old runtime are rejected, source Seal/ACK precede Switch, source retirement waits for destination commit plus visit DurableEnqueued, old-peer retirement has no effect, lost receipts replay exactly after reauthentication, and no extra Close is issued;
- normal close and recovery across disconnect, process restart, late old completions, storage unavailable/corrupt/missing, and new-owner fencing, with no CreateNew fallback and no early session or slot release;
- backend/Unity packet field-order parity, V1 gate compatibility, full Unity and backend regressions, native Unity pair, actual TLS remote artifact flow, and multi-Gateway owner-loss/reconnect before gate promotion.

Passing unit or fake-host tests does not claim normal remote admission, durable gameplay completion, 30,000 CCU, recovery from lost storage, or deployability. Those claims require the final Release artifact and the actual-host evidence listed above.
