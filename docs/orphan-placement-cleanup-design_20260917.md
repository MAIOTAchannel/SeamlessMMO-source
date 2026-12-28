# Orphan placement cleanup on zone death (design)

Status: Approved for implementation, 2026-09-17 (decisions D1-D4 accepted as proposed,
with the implementation deltas noted in section 9). Member implementation in progress;
behavioral evidence will be recorded here on completion.

## 1. Incident

On 2026-09-17 (JST), a login for a fresh auth session reached the Gateway, passed
Progress admission (`outcome=Ok`), then timed out waiting for zone Ready
(`ZoneReadyTimeout`, 8 s budget, `backend/gateway/GatewayServer/GatewayServer.cs:4753-4757`).
The Progress placement row stayed `Active`. Every later fresh login was rejected with
`PlacementDrainRequired` (`backend/gateway/ProgressServer/NormalProgressService.cs:89`) and the
Gateway cut the peer, so clients only saw `RemoteConnectionClose`. Manual SQL was the
only way out. Fix A (shipped separately) makes the rejection reason visible; this
design removes the manual step when the zone is dead.

## 2. Verified mechanics (do not re-derive)

- A failed initial admission leaves one immutable cleanup tombstone in phase
  `AwaitProof` (`GatewayServer.cs:5168-5170`). It advances only on
  `ZoneInitialAdmissionCleanupProof2Packet` from the current registered zone
  (`GatewayServer.cs:4839-4858`), then Progress `Close(0)`, then zone ack receipt.
  A zone that never answers Ready never sends proof: the tombstone and the open
  placement row wait forever. There is no sweeper.
- Fresh logins mint a new auth session, so they always take the fresh branch and hit
  the line-89 block. Same-auth re-login can recover via `RecoveryPlacementHint`
  (`NormalProgressService.cs:80-86`), but clients re-authenticate per login attempt.
- Recovery pairing is auth-session keyed: `SameRecoverySession` requires the zone
  offer to carry the current consumer's auth and epoch
  (`GatewayGatherPermitRecoveryCoordinator.cs:427-430`). A zone that only knows the
  dead session cannot pair with a fresh session without zone-side changes (out of
  scope here).
- Transferring `session_registration` to a new auth is blocked by the immediate FK
  `fk_player_progress_consumer_registration`
  (`Shared/ProgressCanonicalSchema.cs:331-332`); the migration manifest is
  fingerprint-pinned, so no schema change is proposed.
- The Gateway already consumes ZoneManager liveness (`GetRuntimeZoneTopology`;
  `/api/zones` exposes per-server heartbeat expiry). No new ZoneManager dependency.

## 3. Requirements

- F1: An `AwaitProof` tombstone has a bounded lifetime (default proposed: 10 min;
  test-hookable like the Ready deadline).
- F2: An orphan row is closed only with zone-death attestation from the Gateway's
  ZoneManager view (zone unregistered, or heartbeat expired beyond a threshold;
  proposed: 5 min past expiry) plus a server-side 0-event check. No unilateral close.
- F3: Only 0-event rows close. Rows with events, or rows covered by an open
  lifecycle-recovery claim, go to the existing `RecoveryRequired` path. Never
  auto-seal event-bearing placements.
- F4: Idempotent and fenced: Gateway restarts, duplicate attempts, and concurrent
  fresh logins converge (last-writer-wins on closed rows is a no-op; open rows keep
  failing closed until exactly one close commits).
- F5: Every auto-close is auditable (`close_reason`, zone evidence, metric, log).
- NF1: No zone/Unity changes. NF2: No client changes. NF3: No schema migration
  (existing columns only). NF4: Trust boundary unchanged — the Gateway already
  drives prepare/activate/close over `X-Progress-Secret`.

## 4. Design

### C1 — Tombstone deadline (Gateway only)

- Add `ProofDeadlineUtc` to `RemoteInitialCleanupTombstone`, set at creation in
  `FailRemoteZoneAdmission` (`now + OrphanProofTtl`, default 10 min).
- `PumpRemoteInitialCleanupTombstones` moves expired `AwaitProof` entries to a new
  terminal evaluation each tick (bounded, one in-flight orphan-close per tombstone,
  same backoff idiom as the existing ack retry).

### C2 — Orphan close (Progress, one new endpoint)

`POST /api/progress/placements/orphan/close` (existing `X-Progress-Secret` auth):

```json
{
  "ProtocolVersion": 2,
  "UserId": "<user>",
  "PlacementId": "<uuid>",
  "ZoneId": "<zone manager id>",
  "ZoneName": "<name>",
  "ZoneHeartbeatExpiredForSec": 312,
  "GatewayInstanceId": "<gw>",
  "RoutingOwnerFencingToken": 27
}
```

Server-side guards, all in one user-locked transaction (existing `LockUserAsync`):

1. Row exists and is `Prepared`/`Active`; else `InvalidPlacement` (fail-closed).
2. Zero events: `SELECT count(*) FROM reward_event_result WHERE user_id, placement_id`
   must be 0 — same guard as `CancelPreparedAsync`. Else `RecoveryRequired`
   (the zone was alive enough to record; lifecycle recovery owns it).
3. No open row in `player_lifecycle_recovery_claim` for the user (mirror the
   existing line-61 check). Else `RecoveryRequired`.
4. Caller attests `ZoneHeartbeatExpiredForSec >= OrphanCloseMinHeartbeatExpiredSec`
   (proposed 300); the value is carried in the request and re-checked server-side.
   The row itself closes with the existing `PreparedCanceled` reason (a 0-event orphan
   close is observationally identical to a pre-open cancel, and the CHECK constraint
   `ck_player_zone_placement_closed_final_sequence_and_reason` enumerates the
   vocabulary, so no new reason string was introduced and no schema change was needed).
   The attested evidence is recorded in Gateway logs/metrics, not in the row.
   from its ZoneManager view; Progress trusts Gateway attestation exactly as it
   trusts prepare/activate/close today.
5. Transition to `Closed`, `final_event_sequence=0`, idempotent: already-Closed
   rows with an orphan/PreparedCanceled reason return `Ok`.

### C3 — Gateway driver (pump only)

- On tombstone expiry, the Gateway checks its own ZoneManager view: zone
  unregistered or heartbeat expired beyond the threshold. If the zone looks alive,
  keep waiting (no close) — a slow zone must never be punished.
- If dead, issue one orphan-close (bounded retries, existing cadence). On `Ok`,
  retire the tombstone without any zone receipt (there is no zone to ack). On
  `RecoveryRequired`, move the tombstone to the existing `RecoveryRequired` phase.
- If the zone re-registers mid-flight, cancel the orphan attempt (a live zone owns
  its proof path again).

### C4 — Restart recovery (phase 2, explicit scope cut)

Tombstones are in-memory, so a Gateway restart loses them. A restart-proof variant
lets a fresh-login drain failure trigger one bounded orphan-close for zones the
Gateway currently considers dead. This is NOT in v1: it needs the placement-identity
plumbing the tombstone currently provides. v1 covers the common case (same Gateway
process survives; it did in the incident).

### C5 — Observability

- Log: `OrphanClose user=<u> placement=<p> zone=<z> evidence=<s>s outcome=<o>`.
- Metric: `gateway_orphan_close_total{outcome}` alongside existing disconnect
  counters. No DBG-gated logging; permanent info-level lines.

## 5. Why this is safe

- The close is a strict subset of what `CancelPreparedAsync` already does
  (0-event verified server-side), extended to `Active` only when the zone is
  attested dead — an `Active` row with 0 events and a dead zone is observationally
  identical to a `Prepared` row.
- Split-brain event writes from a partitioned-but-alive zone remain fenced by the
  existing zone-outbox lease validation; a close does not authorize event writes.
- Every refusal mode (`InvalidPlacement`, `RecoveryRequired`) preserves today's
  fail-closed behavior; concurrent logins serialize on the user advisory lock and
  converge on the single closed row.

## 6. Test plan

- Progress (Postgres): 0-event Active closes; event-bearing refuses with
  `RecoveryRequired`; open-claim refuses; idempotent re-close; dead-zone threshold
  boundary; wrong-zone rows untouched.
- Gateway: tombstone expiry triggers exactly one close when the zone view is dead;
  no close while the zone view is alive; re-registration cancels the attempt;
  close-`Ok` retires the tombstone; close-refused moves to `RecoveryRequired`.
- Integration: flapping-zone scenario (Ready timeout → tombstone → zone stays
  dead → auto-close → fresh login admitted) with fake zone + Redis, mirroring the
  existing C2 harness style.

## 7. Implementation breakdown (member phase)

1. Progress endpoint + service + Postgres tests (largest slice; no Gateway touch).
2. Gateway tombstone deadline + pump driver + unit/integration tests.
3. Metrics/log lines + runbook paragraph in `docs/operations-runbook.md`.
4. Full related-suite regression (`GatewayServer.Tests`, `ProgressServer.Tests`),
   self-review, report.

## 8. Open decisions (resolved 2026-09-17; implementation follows)

- D1: `OrphanProofTtl` 10 min — accepted as implemented.
- D2: Heartbeat-expiry threshold 5 min (300 s, enforced on both sides) — accepted.
  ZoneManager expiry granularity is seconds; the margin covers deploys/restarts.
- D3: C4 (restart-proof drain trigger) stays phase 2 as proposed.
- D4: `close_reason` vocabulary — resolved to the existing `PreparedCanceled`
  (see section 4/C2 note); evidence lives in Gateway logs and
  `gateway_orphan_placement_closes_total{outcome}`.

## 9. Implementation notes (deltas from the draft)

- The evidence value sent is seconds since tombstone creation while the origin zone
  stays continuously non-current (re-evaluated each tick); with the 10 min TTL the
  effective close happens ~10 min after failure, satisfying the 300 s minimum.
- Zone-death rule: origin registration not current AND (no GhostTopology view OR
  ZoneManager view absent/expired OR generation superseded). A registered,
  heartbeating same-generation zone is never touched.
- `ConsumerSuperseded` retires the tombstone as stale (a newer owner governs the
  user); `RecoveryRequired`/`InvalidPlacement` move it to the existing
  `RecoveryRequired` phase; transport failures back off on a 30 s cadence.
