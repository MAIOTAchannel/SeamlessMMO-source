# Stage 5F lifecycle recovery wire and orchestration plan

Status: independently approved implementation plan. This file records the bounded P5 wire and Gateway coordinator contract. It is not completion evidence and does not claim that live recovery is connected.

This plan builds on the accepted cold-bootstrap runtime, current-consumer lookup, typed Progress recovery client, and lifecycle sidecar codec. It adds no ordinary Progress authority, Step 8A authority, schema, outbox kind, or gameplay effect.

## Packet contract

P5 uses ten typed ReliableOrdered packets in the existing Unity and Gateway packet mirrors:

| Direction | Packet | Purpose |
|---|---|---|
| Zone to Gateway | `BootstrapHello` | Announces a storage-only prepared authority/outbox proof before a Recovery owner is bound. |
| Gateway to Zone | `OwnerBindingReply` | Binds initial ownership, an authorized pre-claim owner change, or an exact known-claim same-owner registration replacement. |
| Zone to Gateway | `RecoveryOffer` | Carries the exact ClaimPending RecoveryId, current and optional previous canonical records, live Recovery lease, owner binding and proof revision for Create or pre-claim recovery. |
| Zone to Gateway | `ClaimRecoveryOffer` | Carries an existing claim plus current and optional previous proof after the bound owner is lost, including the clean current/current case with no checkpoint pending. |
| Gateway to Zone | `CreateClaimAck` | Reports only a typed successful Create result and its exact claim, owner binding, request digest, record, lease and attempt echoes. |
| Gateway to Zone | `TakeoverClaimAck` | Reports only a typed successful Takeover result and its exact old/result owner revisions, claim versions, epochs and checkpoint proof echoes. |
| Zone to Gateway | `CheckpointRequest` | Supplies the exact old and new canonical records after each recovered authority persist. |
| Gateway to Zone | `CheckpointAck` | Reports only a typed successful same-owner Checkpoint result and exact request/result echoes. |
| Gateway to Zone | `LocatedClaimAck` | Lets an exact ClaimPending Zone with no adopted claim first adopt the current database-signed claim after a lost response, without reconstructing a previous claim. |
| Gateway to Zone | `LocatedKnownClaimAck` | Advances an exact locally known claim to the signed current claim after multiple lost acknowledgements, retaining the exact local previous proof without reconstructing intermediate claims. |

The three OwnerBindingReply shapes have strict discriminators. InitialHello contains no RecoveryId or consumer and binds only an unbound Prepared handle. PreClaimRebind requires the exact ClaimPending RecoveryOffer, an Authorized claim-absent current-consumer lookup and a strict-new Redis owner; it retains the attempt, RecoveryId, files, locks and A charge. ClaimedSameOwnerRebind requires a locally known clean claim and an exact database claim replay, carries no consumer, keeps the owner revision and changes only the current registration binding. ClaimPending has no same-owner registration-only reply: a claim-absent lookup proceeds to CreateClaimAck, while ClaimExists proceeds to LocatedClaimAck.

Post-owner requests carry the old frozen owner and registration that the Zone actually knows. ClaimRecoveryOffer and CheckpointRequest carry the same owner as their local claim. The current accepted peer and current Gateway registration are separate authority inputs, and the Gateway obtains the current Redis owner independently. No request requires the Zone to invent a new owner's tuple.
## Canonical validation and bounds

The outer packet-shape validator has one shared source in the existing shared protocol closure. Because `Seamless.Shared` cannot reference the Server authority codec, it accepts the caller-supplied existing derived authority-record limit and does not semantically decode a record. Unity Server and backend Gateway pass the same `ZoneLifecycleAuthorityCodec.MaximumEncodedAuthorityRecordBytes`; semantic canonical decoding remains in the existing Server/ProgressDomain codec. Do not duplicate that codec or its limit.

These packets use the existing mutually authenticated Gateway/Zone ReliableOrdered control channel and its accepted peer capability. They add no packet HMAC, do not reuse the P3 transfer key, and do not treat any packet field as a public authority boolean. Exact kind, direction, attempt, request digest, both revisions, Recovery lease, canonical record bytes/hashes, and every applicable claim/current-consumer/registration field remain part of strict shape and echo validation. The existing Zone registration ACK wire is unchanged.

Before deep decode or enqueue, enforce the derived size for one or two canonical records and every bounded text/byte field. Direct tests send each maximum-shaped packet through the actual ReliableOrdered queue and packet reader, including the combined current/previous shape, and reject one byte over without allocation of coordinator state or semantic decoding.

## Peer, lease and revision authority

A successful ZoneRegisterAck creates a current opaque peer capability, but its Gateway registration tuple is initially unknown. The first successful reply or acknowledgement binds that tuple inside the private runtime issuer, only for the exact peer to which the frozen request was sent. Disconnect or re-registration revokes the old capability; conflicting tuple binding has no effect. The connected _gatewayPeers set is not recovery authority, and no public boolean or delegate substitutes for this capability.

RequestSha256 binds the old frozen request, including owner and registration. Reply and acknowledgement owner/registration fields describe the current verified result, rather than echoing that old binding. The Zone compares the digest with the retained request and separately validates the result against its current opaque peer capability. It rechecks that capability, lease, snapshots and revisions at enqueue, worker execution and immediately before mutation. The Gateway repeats accepted registration, Recovery lease and Redis checks around every Progress await.

ProofRevision changes only for an otherwise identical request with a strictly later lease expiry. OwnerBindingRevision changes once for initial binding or a strict-new owner adoption; same-owner registration replacement and Checkpoint preserve it. The runtime owns a one-time BootstrapAttemptId and retains one bounded last request/result for stable exact duplicate acknowledgements. Old, conflicting and revoked capabilities cannot update the claim or storage state.

The runtime first freezes one packet-independent immutable draft containing its generated attempt, revisions, records, outbox proof and lease. The Zone transport builds the actual typed packet from that draft and computes its digest with the shared canonical helper, then binds that digest exactly once to obtain the immutable request snapshot. An unbound draft cannot be sent, enter bootstrap or authorize an acknowledgement. Exact bind replay returns the same snapshot; a conflicting digest or draft has no effect. Proof refresh invalidates the previous draft and snapshot. Immediately before sending, the transport recomputes the packet digest and requires equality with the bound snapshot; the Gateway independently recomputes it from the received packet. This prevents an API dependency cycle in which the caller must provide a digest before the runtime exposes the fields needed to compute it.

## State transitions and Progress calls

Prepared retains the Recovery lease, authority/outbox locks, proof and A charge with all gameplay and lifecycle mutation blocked. An exact InitialHello reply permits worker-only Enter, freezing the owner before the one-time RecoveryId write. Unknown persistence retains that owner and obligation.

| Local state and request | Verified database/current-owner condition | Action and result |
|---|---|---|
| ClaimPending, RecoveryOffer | Locator Authorized, same Redis owner | Create using current transport; CreateClaimAck adopts the claim and current registration with unchanged owner revision. |
| ClaimPending, RecoveryOffer | Locator Authorized, strict-new owner | PreClaimRebind advances owner revision once, then the exact rebound offer may Create. |
| ClaimPending, RecoveryOffer | Locator ClaimExists, same or strict-new owner | Current/current Takeover returns the signed current claim; LocatedClaimAck first adopts it. Same owner preserves the revision, strict-new advances it once. |
| Known clean claim, ClaimRecoveryOffer | Same Redis owner | Current/current Takeover stable replay must exactly match the local claim, then ClaimedSameOwnerRebind replaces only registration. |
| Known clean claim, ClaimRecoveryOffer | Strict-new owner | Current/current Takeover, followed by the exact successful takeover acknowledgement described below. |
| Checkpoint pending, CheckpointRequest | Same Redis owner | Checkpoint with exact previous/current proof; CheckpointAck covers both fresh success and stable replay. |
| Checkpoint pending, CheckpointRequest | Strict-new owner | Try current/current Takeover first. Only an exact StaleClaim permits previous/current fallback; all other failure or unknown outcomes retain the obligation. |

A known-claim Takeover result exactly one epoch and one claim version ahead uses TakeoverClaimAck. If both result values are strictly ahead and at least one skips more than one generation because intermediate acknowledgements were lost, LocatedKnownClaimAck carries the complete database-signed current claim plus the exact frozen local previous proof. It advances OwnerBindingRevision once for the observed owner replacement. No intermediate epoch/version is reconstructed by subtraction.

LocatedClaimAck is limited to ClaimPending with no adopted claim and has zero previous-claim fields. LocatedKnownClaimAck requires an exact already known previous claim. Neither can substitute for the other, an ordinary authority, or a same-owner Checkpoint. Every result must match its typed request, full canonical records, signed claim, digest, attempt, proof, old/result owner revision and current capability/lease checks. Failure results never produce authority-granting acknowledgements.

Every recovered sidecar persist freezes an exact previous/current CheckpointRequest and blocks the next dependent effect until a matching successful typed acknowledgement is applied. Sending a packet does not resolve this checkpoint or release its retained obligation.
## Bounded coordinator and delivery

The Gateway coordinator retains at most the approved per-Zone A and global Z*A recovery obligations, with no TTL or FIFO eviction. The 16-running plus 32-waiting Progress HTTP bound is separate; a 49th HTTP call returning `Busy` retains the existing coordinator entry and frozen request for round-robin retry. Only A+1 or Z*A+1 coordinator admission is rejected before deep copy or enqueue.

The control queue keeps the existing less-than-64 bound and persistent 100 ms to 2 s retry cadence. It sends at most one control per entry per tick with round-robin progress. Queue acceptance, packet send and HTTP completion do not release the A charge or semantic stage. Exact duplicates coalesce; a conflicting attempt, record, owner, proof or claim cannot replace an entry.

## Ownership and acceptance

The wire-only change owns the two packet mirrors, one shared outer-shape validator source, backend source-link/Docker closure, and packet parity/max-shape tests. It does not add coordinator state or claim that wrong-peer behavior is connected. The coordinator change owns only new internal verified-authority factory/coordinator files and their direct state-machine tests. Changes to the existing Gateway host, Zone `GatewayConnector`, runtime facade, accepted-registration dispatch capability and prepared Zone discovery remain later, separately reviewed integration slices. Those slices must be present before a live `BootstrapHello` can be sent.

Acceptance includes exact duplicate and every one-field mutation; old peer, owner and both revision replays; strict proof refresh; initial and pre-claim owner binding; Create response loss; owner loss before Create commit, after claim ACK, after checkpoint database commit but before ACK, and with clean current/current state; same-owner Checkpoint versus strict-new Takeover; Progress `Busy`, `Unavailable`, `InvalidLease` and definitive conflict; A+1, Z*A+1, queue-full and 49th HTTP behavior; actual ReliableOrdered maximum roundtrips; process restart; and zero gameplay, Register, ordinary Progress or Step 8A mutation before the exact durable acknowledgements.
