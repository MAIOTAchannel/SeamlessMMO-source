# Gateway Gather Slice B evidence

Slice B owns the Gateway-side permit gate only. A Gather command is deep-frozen into one
`NormalProgressCommandEnvelope` UTF-8 HTTP body before its permit request. `FrozenRequestByteCount` is the
length of that body, excluding headers, and every permitted retry posts the private original bytes with the
same JSON serializer and `application/json` content type.

`GatewayGatherPermitCoordinator` holds one state per user and enforces both the injected per-zone A and checked
global Z*A limits. A matching epoch/sequence/hash coalesces; a different command is rejected. It sends no HTTP
until a full-tuple Grant arrives from the frozen current Zone peer. Unavailable results retain the permit and
body for bounded backoff. A recorded terminal or validated deterministic non-mutating terminal starts the exact
Release retry. A matching receipt changes the state to `CandidatePendingProjection`; it keeps the capacity slot,
frozen body, and exact external coordinator fence. Step 5A replaces the permit-id completion seam with an opaque
one-shot `CandidateLease`, which carries defensive copies of the original full command/hash, full C2 placement,
terminal outcome/response, and the exact current consumer. Only that lease's successful completion releases the
slot and fence. This slice does not publish a terminal, projection, cache mutation, UI frame, or ACK.

The normal coordinator owns the long-lived external Gather fence. It rejects regular command transport while
the Gather state exists, and reserve-before-worker refresh exclusion prevents a Busy refresh completion from
reaching the existing fail-closed drain. The fence remains across receipt/candidate state and only its exact
token can release it.

On a newer consumer C2, the old command is never rewritten or posted under that consumer. The coordinator issues
only the readonly recorded-command query with current and original authority. `Recorded` and `NotRecorded`
start old-permit release; every other valid query outcome retains the old frozen state and retries only that
readonly query.

`GatewayZoneEventRuntime` is the only store of active C2. Its main-thread snapshot returns deep-copied scalars
only after the active commit and current GatewaySession authority exactly match. Request sends revalidate that
same active C2 and current session before sending. Release sends resolve the current registered peer for the
frozen original zone identity, so a newer C2 cannot strand or rewrite the old permit. Incoming Grant and Release
Receipt are accepted only when the sending registered peer's manager id, name, and generation exactly match the
packet's frozen zone tuple, followed by the coordinator's complete tuple match.

The A/Z constructor seam uses the network-reviewed names `ZoneOutboxMaximumActivePlacements` and
`GatewayMaximumRegisteredZones`. This tree precedes the network configuration merge, so `0/0` creates no Gather
coordinator and Gather fails closed; it is not a production remote configuration. The later network merge supplies
the required positive environment values. The LegacyProof project adds only the existing shared hash compile-link,
which is required because it compiles GatewayServer's shared `NormalProgressClient.cs` source.

Slice B proves same-process owner replacement only. The private frozen HTTP body is intentionally not durable;
process-loss payload recovery, orphan release, and timed recovery claims remain Slice C/Recovery work.

Step 5A removes `TryPeekCandidate`/`CompleteCandidate(permitId)` from production use. `TryClaimCandidate`
atomically moves Pending to ProjectionInFlight only for the exact current consumer and returns the opaque lease.
Foreign, stale, and double tokens are effects-zero. Lease abort, loss of a newer owner, or a failed exact complete
returns the exact claimant to Pending while retaining the fence and slot; only exact successful completion frees
them. A lease can mint one canonical-refresh reservation, and `RefreshAsync` validates that live lease, fence,
and current consumer again after Read, Query, apply, and ACK boundaries. The candidate still has no caller in
this sub-slice: Step 5B must connect claim, canonical refresh, ACK, publish, and exact completion.

Validation after the final owner-replay guard and permit-control matrix:

- `dotnet build backend/gateway/GatewayServer/GatewayServer.csproj --no-restore`: passed, 0 warnings.
- focused Gateway tests (`GatewayGatherPermitCoordinatorTests`, `NormalProgressClientTests`,
  `RemoteProgressCoordinatorTests`, `RemoteProgressCommandBridgeTests`,
  `RemoteGatewayAdmissionBridgeTests`, `ProtocolV2WirePacketTests`): 165 passed, 0 failed; TRX
  `C:/Temp/gather-gateway-client/gather-permit-slice-b-unified-final.trx`.
- direct retry/receipt boundary: `RequestAndReleaseUseExactBackoffBoundariesAndOnlyExactReceiptCreatesCandidate`
  proves initial/99.999ms/100ms request timing, the 2-second cap, failed-release retry, and rejects
  PermitId/hash/C2-tuple receipt mismatches before the one exact receipt creates a candidate; TRX
  `C:/Temp/gather-gateway-client/gather-permit-backoff-final.trx` (1 passed).
- direct capacity/fairness/host binding: A=1/Z=2 keeps both per-zone and global candidate slots until
  their individual `CompleteCandidate` calls, a constrained one-send sink rotates two due states without
  starvation, and the production-shared zone binding predicate rejects another registered zone or generation
  while accepting a reauthenticated peer's identical registered zone tuple; TRX
  `C:/Temp/gather-gateway-client/gather-permit-final-checklist-a.trx` (3 passed).

The existing package `.1` host-full Stop `IndexOutOfRange` cascade is not rerun for this slice. The network `.2`
integration remains responsible for the aggregate host-full recovery.

## Aggregate `.2` network integration

The aggregate keeps the one `ZoneOutboxMaximumActivePlacements` / `GatewayMaximumRegisteredZones` pair for
both the bounded Channel 3 event policy and `GatewayGatherPermitCoordinator`. The required-positive remote
environment path, non-remote zero rule, checked capacity construction, Channel 3 reusable event subscription,
and permit Grant/Release-Receipt control subscriptions are all present after the three-way resolution.

- combined permit/network focused: 191 passed, 1 Native Unity environment test not executed; TRX
  `C:/Temp/gather-gateway-client/persistence-completion-slice-b-network-focused.trx`.
- Gateway build: passed, 0 warnings.
- aggregate Gateway full: 997 passed, 2 Native Unity environment tests not executed, and 1 expected Slice B
  boundary failure; TRX `C:/Temp/gather-gateway-client/persistence-completion-gateway-full.trx`.

The sole full failure is `RedisRealtimeIntegrationTests.ExecutableHostRemoteCommandAcceptanceMatrix_UsesCanonicalHttpAndUdpPackets`.
Its existing Gather step waits for the old normal-command HTTP response, state batch, and terminal. Slice B
correctly makes that path HTTP-zero before a Zone Grant and deliberately emits neither a terminal nor projection
before Step 5, so that old assertion times out. This is not the prior package `.1` Stop failure and is not hidden
by removing or skipping the test. Step 5 must connect the candidate claim/ACK/projection path, then rerun this
same matrix as a success criterion.

## Step 5A opaque candidate claim

- claim/fence focused: 37 passed, 0 failed; TRX
  `C:/Temp/canonical-progress-projection/step5a-claim-focused.trx`.
- Slice B regression set (`GatewayGatherPermitCoordinator`, normal client/coordinator/bridge, and protocol wire):
  170 passed, 0 failed; TRX `C:/Temp/canonical-progress-projection/step5a-canonical-claim-unified.trx`.

The direct cases cover defensive command/response/full-C2 copies, stale/foreign/double tokens, abort and
owner-loss return to Pending without freeing capacity, exact successful completion, normal refresh denial,
one candidate-derived reservation, and owner loss while canonical Query waits with apply/ACK both zero.
