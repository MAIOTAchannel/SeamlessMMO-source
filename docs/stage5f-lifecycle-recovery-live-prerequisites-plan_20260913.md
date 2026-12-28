# Stage 5F live recovery prerequisites

This plan closes the remaining reachability gaps before the Zone transport and Gateway host glue are connected. It preserves the approved recovery state transitions, ten packet kinds, and packet schemas. It adds stable registration lineage and storage/runtime gates needed to make the existing packets valid after a cold Zone restart.

## L0: durable Zone registration lineage

`RuntimeZoneId` remains the configured integer channel identity. It is unique among concurrently running channels and is not a reusable per-request value. Zone registration adds a bounded lineage map, separate from the expiring live registry, keyed by `RuntimeZoneId` and containing a random canonical `ZoneId`, the exact `ZoneName`, and the last issued `ZoneGeneration`. There can be at most 255 lineage entries.

Registration allocates or advances the lineage and publishes the live entry in one store transaction:

- No lineage: create a random canonical `ZoneId`, bind the exact `ZoneName`, and issue generation 1.
- Existing lineage with the same name and no live registration: reuse the `ZoneId` and issue `LastGeneration + 1`.
- A live registration for the runtime id, a different name, or generation overflow: reject without changing the lineage or live entry.
- Concurrent registrations in either ordering commit at most one live incarnation.

Reusing a runtime id for a different Zone name is a configuration error. Changing that assignment requires an explicit administrative migration outside this recovery path. Expiry cleanup removes the live entry and runtime routing claim, but never the lineage map.

The Redis lineage map is durable state. Production recovery requires Redis persistence and restoration for this keyspace. An in-memory store does not claim survival across a ZoneManager process restart. If the lineage map is lost while lifecycle files remain, registration may create a new lineage, but the Zone must detect the mismatch and fail closed rather than silently treat the files as foreign. `ZoneLifecycleRecoveryDiscovery` returns no candidates and a lineage-unavailable/ambiguous status when a valid, same-name sidecar has another lineage id or a generation greater than the current lineage generation. It emits no Hello and leaves ordinary admission closed until the lineage is restored or explicitly migrated.

`UpdateStatus` carries both the exact `ZoneId` and the positive `ZoneGeneration` returned by registration. For an entry with a `RuntimeZoneId`, both values are mandatory: the server passes the caller-supplied generation to `Heartbeat`, rejects a missing or mismatched value, and never loads the current generation and substitutes it for the caller. It also never falls back from a missing or unknown Zone id to an IP match for a runtime-id entry. The existing IP fallback remains only for a legacy entry with no `RuntimeZoneId`; it cannot refresh, replace, or otherwise extend a stable-lineage live entry. A prior incarnation or a legacy caller on the same IP therefore cannot keep a newer incarnation alive. Exact-generation stale heartbeat, missing-generation rejection, same-IP prior/legacy heartbeat rejection, live duplicate registration, expiry then successor registration, concurrent registration, Redis lineage retention, empty-lineage fail-closed discovery, and different-name reuse are direct acceptance cases.

Discovery accepts an existing authority only when its `OriginalC2.ZoneId` and `ZoneName` match the stable current lineage and `0 < OriginalC2.ZoneGeneration <= current ZoneGeneration`. The original generation remains the immutable outbox and Recovery-lease incarnation fence. Source and destination servers recover only files under their own configured root and lineage. A valid foreign-lineage file never authorizes a Recovery lease, Redis owner, Progress call, or ordinary admission.

### L0 ownership

The ZoneManager subcommit owns only:

- `backend/Protos/ZoneManager/zone.proto`
- `backend/gateway/ZoneManagerServer/ZoneManagerServer.cs`
- `backend/gateway/ZoneManagerServer/IZoneRegistryStore.cs`
- `backend/gateway/ZoneManagerServer/RedisZoneRegistryStore.cs`
- `unity/Assets/_Server/Scripts/ZoneManagerRegistrar.cs`
- focused ZoneManager store/service tests and required project or deployment documentation

The D1 follow-up owns only `ZoneLifecycleRecoveryDiscovery.cs` and its direct tests. It changes the current exact-incarnation filter into the stable-lineage rule above; it does not open an outbox or acquire a lease. A decoded record with a different Zone name remains an ignorable foreign file. A decoded same-name record with a different lineage id or a future generation is instead reported as lineage unavailable, never as an ignorable foreign file.

## L0a: separate original evidence from current registration

The existing packet `ZoneId`, `ZoneName`, and `ZoneGeneration` are immutable original C2/outbox/Recovery-lease evidence. They are not the current Gateway registration. A cold successor has the same lineage id and name but a newer generation, so exact generation equality with the receiving peer is invalid.

The Gateway verifies a request in two independent steps. It decodes the packet fields against the original authority record, outbox, and Recovery lease. Separately, its private accepted-registration source proves the receiving peer's current `ZoneId`, `ZoneName`, `ZoneGeneration`, registration reference, connection attempt, and host generation. The original belongs to that current registration only when the stable Zone id and exact name match and `0 < original generation <= current generation`. Only the private current registration is used for live Progress transport authority.

`BootstrapHello` contains no previous owner or Gateway registration tuple. The first `OwnerBindingReply` supplies the current Gateway owner, registration reference, connection attempt, and host generation; C2 binds them atomically to the current peer capability. Later bound requests retain that accepted tuple as the previous binding. It remains covered by `RequestSha256` and is evaluated under the approved same-owner/strict-new matrix; it is never required to equal a replacement peer.

Validation follows this table:

| Data | Validation source | May change after cold restart |
|---|---|---|
| Original Zone id/name/generation | canonical current/previous authority record, outbox snapshot, Recovery lease | No |
| Previous accepted owner/reference/attempt/host | prior successful result retained by C2; empty for initial Hello | No within one owner-binding revision |
| Current transport Zone id/name/generation | Gateway private accepted-registration source and Zone private current peer capability | Yes; packet-external authority only |
| Result owner/reference/attempt/host | Gateway current accepted registration at result creation, then Zone current capability at receipt/apply | Yes, through the approved owner/registration rotation |

The canonical request digest is unchanged. An exact request can be retransmitted to a replacement peer without creating a conflicting digest. Gateway revalidates the new peer and current registration outside the packet on every receipt and await boundary. Replies keep the packet `ZoneId`, `ZoneName`, and `ZoneGeneration` as exact original evidence echoes; their existing owner/reference/attempt/host fields carry the current result binding. C2's opaque current capability proves the receiving peer and Registrar snapshot locally. No layer copies current registration generation into original evidence, derives one generation from the other, or accepts a reply after the current capability is revoked.

For an entry retained by the Gateway coordinator, a same-owner replacement registration is a transport-authority rebind rather than a new semantic request. The exact request digest, original record and outbox evidence, Recovery lease, frozen prior binding, owner, attempt, proof revision, and owner-binding revision must all remain unchanged; only the private current registration and peer capability may be replaced. The coordinator preserves a pending lease validation, in-flight Progress task, completed Progress result awaiting post-validation, post-validated result awaiting apply, or pending control across that rebind. It invalidates the old peer, validates the exact lease and new current registration again, applies a completed result without issuing the Progress operation again, and rebuilds the control reply with the current result registration. A strict-new routing owner does not use this registration-only path or reinterpret an old owner's result; it follows the approved Create/Located/Takeover/LocatedKnown/Checkpoint matrix.

L0a owns the B verified-authority lineage comparison, evidence-copy correction, `GatewayLifecycleRecoveryBootstrapCoordinator` registration-rebind handling, and focused factory/coordinator tests only. The shared packet shape, Gateway and Unity mirrors, request digest, and C2 DTOs do not change. Acceptance includes original generation less than current, future original generation rejection, foreign lineage/name rejection, exact-digest retransmission to a replacement peer, current registration replacement during pre-validation, an in-flight Progress call, completed-result retention, post-validation, apply, and control delivery, old-peer effects zero, no repeated Progress effect, original response echo preservation, current-result registration binding, and current Progress transport evidence.

## L1: refresh the Recovery lease proof in every retained phase

C1/C2 expose one opaque current-attempt proof-refresh capability. It may be captured for a recoverable Prepared handle before Hello, ClaimPending, Claimed clean, or CheckpointPending. It is bound to the placement, bootstrap attempt, proof revision, current authority checkpoint, outbox snapshot, Recovery lease identity/fence/holder/request, local claim state, and owner-binding revision.

Refresh rechecks the capability before enqueue, in the worker immediately before refreshing, and before applying the refreshed proof. The authoritative lease must remain current and return the same identity, mode, fencing token, holder, and request with a strictly later UTC expiry that satisfies the existing minimum remaining duration. The sidecar, outbox, claim, owner binding, and registration state must still equal the frozen state.

A successful refresh preserves the bootstrap attempt, RecoveryId, owner-binding revision, signed claim, sidecar/outbox state, A charge, locks, and all completed durable effects. It increments only `ProofRevision`, replaces the frozen lease expiry, and invalidates the prior draft, request snapshot, response, and in-flight completion. E rebuilds the same semantic request from the new draft and canonical digest. If a prior durable response was already applied, the next request is rebuilt from the resulting state; no Progress operation or sidecar mutation is repeated.

Unavailable, faulted, unknown, lease mismatch, state mismatch, or revision overflow produces no packet or ordinary effect and retains the same A obligation and locks for recovery/operator action. An accepted worker operation is never rolled back by a lost callback. Direct tests cover all four phases, refresh before send, refresh after a request was sent, an old reply after refresh, refresh after an applied claim/checkpoint effect, worker loss before/after refresh, mismatch, overflow, and exact duplicate behavior.

L1 owns only `ZoneLifecycleAuthorityRuntime.cs`, `ZonePlacementOutboxRuntime.cs`, and their direct tests. It does not edit Connector, Gateway, Redis, HTTP, D1, or the wire packet schema.

## L2: cold obligations reserve capacity before ordinary admission

The outbox runtime may be composed before the asynchronous Registrar has a valid identity, but ordinary initial or transfer admission starts fail closed. Discovery does not run from `GatewayConnector.Start` using empty identity fields. It waits until the Registrar has a valid current lineage id, name, and positive generation.

After one complete bounded D1 scan, E retains the complete candidate list and calls C1 Prepare for every recoverable and terminal-cleanup candidate. A `Complete` scan status alone is not permission to open ordinary admission. Every diagnostic must first be classified by evidence. Only a successfully decoded record whose Zone name is different may be ignored as foreign. A same-name lineage mismatch, a missing or unsafe outbox, or a canonical-looking entry whose ownership cannot be proved because its authority is corrupt, truncated, malformed, a directory, or a reparse point keeps the file retained and the barrier closed. `TryPrepareRecoveryBootstrap` reserves the placement in the runtime immediately when accepted. A transient queue/capacity rejection keeps that candidate in one bounded pending slot and retries with the normal bounded cadence; it is not dropped. A worker fault or an authoritative-open ambiguity likewise keeps the barrier closed and the file/evidence retained. Ordinary admission opens only after every candidate has become a runtime-owned Prepared or terminal-cleanup obligation and every non-foreign diagnostic has been resolved. Candidate count plus ordinary placements never exceeds A; duplicate candidates or retries never add a second charge.

Registrar loss or re-registration does not discard a Prepared obligation or release its lease. The stable lineage remains the same, while the newer registration capability replaces the old transport authority. Old peer, draft, packet, reply, and completion have no effect. If the lineage id or name changes, L0 reports lineage unavailable and the barrier stays closed; there is no per-handle cancellation fallback.

One Gateway connection carries at most one outstanding Zone registration request. The Connector freezes the exact Registrar id/name/generation sent on that peer. `ZoneRegisterAck` is accepted for P5 only when the peer is still current, the integer Zone id matches, the current Registrar tuple still equals the frozen request, and no other registration request has been sent on that connection. A Registrar clear or tuple change first revokes the P5 capability and disconnects that peer; the Connector never resends a different registration on the same connection. This prevents an old uncorrelated Ack from authorizing a new registration without changing the legacy Ack packet.

L2 is implemented with E in the new Zone transport coordinator, `GatewayConnector.cs`, and targeted tests. Direct cases require Hello, Redis-owner, Progress, gameplay, and ordinary-admission effects to remain zero for a missing or unsafe outbox, a same-name lineage mismatch, and every canonical corrupt, truncated, malformed, directory, or reparse entry until it is resolved. It does not change C1/C2 storage semantics, B, Gateway host, Redis, or HTTP.

## Integration order

1. L0 ZoneManager lineage and exact-generation heartbeat.
2. D1 lineage-filter and L0a Gateway lineage-validation follow-ups.
3. L1 all-phase proof refresh.
4. L2 plus E Zone discovery/transport glue.
5. F Gateway host glue after its independently reviewed B completion gate and ownership-renew prerequisites.

Each subcommit is frozen and reviewed independently. Combined acceptance requires cold restart, heartbeat re-registration, same-owner and strict-new Gateway replacement, source and destination sidecars from one auth session, Redis lineage loss fail-closed behavior, proof expiry in every retained phase, and ordinary admission pressure at A/A+1.
