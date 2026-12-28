# Stage 5F lifecycle runtime integration slices

Status: implementation plan. This file is not completion evidence. It refines the approved lifecycle recovery contract in `stage5f-lifecycle-recovery-plan_20260912.md` after the Progress claim, lifecycle advance, recovered event/Gather services, and Zone runtime foundation were implemented.

The accepted Zone runtime foundation is commit `46ab9c7897aabced5d743cd970f3578f6d2be167`. It supplies dual-slot authority persistence, defensive previous-checkpoint proof, authorized and recovery outbox opens, per-generation recovery checkpoint gating, and one-shot metadata writer/OS lock/lease transfer. None of those APIs are yet connected to the live admission, transfer, close, retirement, or Gateway recovery flows.

## Invariants shared by every slice

- `OriginalC2`, including its admission `TransferId`, is immutable. Current Gateway, current Zone transport registration, current Recovery lease, and Redis owner are separate authority.
- A sidecar transition is durable before the effect that it authorizes. A successful network send is never used as durable state.
- Recovery opens an existing outbox and existing authority only. Missing or corrupt sidecar/outbox, unknown flush, lost lease, and an unverified database checkpoint are `RecoveryRequired`; none falls back to `CreateNew`.
- Recovery retains the newest valid sidecar. The previous slot is read-only evidence for a database checkpoint and cannot become Current or restore game/progress state.
- Every recovered authority write blocks the next generation until the exact database checkpoint acknowledgement. Ordinary writes do not require a recovery database checkpoint.
- Existing ordinary APIs, Step 8A permit capabilities, 4 KiB ordinary HTTP requests, and legacy gates remain unchanged. Dedicated lifecycle recovery code cannot be reached with an ordinary or Step 8A capability.
- Unresolved lifecycle and transfer obligations are bounded by the accepted A/ZA limits and have no TTL or FIFO eviction.
- No request, log, artifact, or test output exposes the Progress secret, claim HMAC, raw sidecar bytes, saved event bytes, or injected Unity license data.

## Slice P0: legal operation-correlation transitions

This is a prerequisite pure-model correction. Change only `unity/Assets/_Server/Scripts/Progress/ZoneLifecycleAuthorityRecord.cs` and its focused pure/Progress checkpoint tests.

The current descendant validator fixes `Handoff`, `TransferId`, `HandoffId`, and handoff hash forever. That prevents both a newly active Initial placement from starting its first outgoing Switch and a Transfer destination from clearing its completed incoming operation before a later outgoing transfer.

Permit only these additional transitions:

1. `TransferPrepared/ReadyAuthorized` to `Main/CommitIntent` retains the exact incoming signed handoff and its operation-correlation triple.
2. `Main/CommitIntent` to `Main/Active` may clear that incoming handoff and operation-correlation triple only when the handoff destination equals immutable `OriginalC2`. The production call site is the exact current-owner activation commit described in P2. No `Active` to `Active` clear is legal.
3. A clean `Main/Active`, with `OperationIntent=None`, `RecoveryAction=None`, no `RecoveryId`, no `RetirementId`, no receipt, no operation transfer correlation and no handoff, may move directly to `Main/DrainIntent` with `OperationIntent=Switch`, one new stable `RetirementId`, and one signed handoff whose source equals `OriginalC2`. This prevents a cleanup claim or recovered authority from creating an ordinary outgoing transfer. The production call site is `ZoneTransferDrainCoordinator.TryBegin`, before its current runtime drain fence. An existing `Granted` or `ReleaseIntent` permit is retained exactly across this transition; no new permit may be issued after `DrainIntent`, and the permit must reach `Released` before `DrainReady`.

Once outgoing Switch intent exists, its retirement and transfer correlations and handoff remain immutable through `Confirmed`. Reject arbitrary clear, incoming-to-outgoing replacement, a second outgoing introduction, a recovery-owned introduction, a destination-mismatched clear, a source-mismatched outgoing handoff, permit replacement or rollback, same-generation changes, and phase skips. Direct tests also cover `Granted`/`ReleaseIntent` preservation through Switch intent, subsequent `Released`, and only then `DrainReady`. `OriginalC2.TransferId` is never cleared or replaced and continues to identify how the placement entered the Zone.

## Slice P1: cold recovery bootstrap before a database claim is known

Extend `ZoneLifecycleAuthorityRuntime.cs`, `ZonePlacementOutboxRuntime.cs`, and direct runtime tests. The shared Original-authority key calculation may be added to `ZoneLifecycleAuthorityRecord.cs`, with the existing backend `LifecycleRecoveryOriginalAuthorityKey` API delegating to it; do not change the P0 validator or persisted encoding for that extraction. Do not weaken `TryOpenRecovery`, which continues to require an exact database checkpoint generation/hash matching the current or previous retained slot.

Add an explicit bootstrap state that:

1. Acquires the exact Recovery lease and sidecar OS writer lock, opens the existing outbox and authority, verifies immutable `OriginalC2`, and returns canonical current and optional previous bytes/generation/hash.
2. If Current has no `RecoveryId` and is not terminal, permits exactly one legal generation increment that introduces a freshly generated stable `RecoveryId` while every other field remains unchanged. Flush it before any offer. If Current already has a `RecoveryId`, reuse it and write nothing.
3. Enters `ClaimPending`. In this state event, permit, seal, phase, retirement, metadata handoff, a second authority write, and deletion all fail closed.
4. Exposes a bounded recovery offer containing the current and optional previous proof plus the exact Recovery lease identity. It confers no database mutation authority.
5. Leaves `ClaimPending` only when the returned claim exactly binds `OriginalC2`'s deterministic authority key, the same `RecoveryId`, current generation/hash, and the verified current owner. Later writes use the ordinary recovery persist/checkpoint gate.

The offer freezes the expected current Gateway and routing fence supplied by P5's verified-authority factory. P1 compares the acknowledgement against that frozen owner; it does not independently verify Redis or a Gateway peer. Offer refresh and claim acknowledgement run on the storage worker, rechecking the exact Recovery lease identity, holder, request, fence and expiry. A refreshed offer must retain the same sidecar checkpoint and RecoveryId; refresh changes only the lease proof, with at least 11 seconds remaining. An expired offer cannot authorize an acknowledgement.

Gateway validates live Zone registration, Recovery lease, and Redis ownership before using the offer. If the ordinary consumer remains, it tries Create with the exact current ordinary tuple. If a claim may already exist, it uses locator Takeover: current/current proves an ownership-only takeover, while previous/current proves one uncheckpointed sidecar generation. A database checkpoint outside the retained two slots is held for manual recovery.

Terminal branches stay distinct:

- `Confirmed` without `RecoveryId` is an ordinary completed lifecycle and is immutable. Bootstrap does not add an ID or create an 8B claim. Local deletion requires exact database Closed/normal Close or Step 7B receipt history, the current cleanup lease, and resolution of the Gateway's ordinary retirement obligation. Until that proof exists, retain it.
- `Confirmed` with `RecoveryId` first performs the exact completion query. `Completed` permits terminal local cleanup under the current lease. `NotFound` may try `TerminalCleanupTakeover` only for an existing exact claim; if the claim is absent, retain the sidecar. Absence alone never proves completion.
- Nonterminal `RecoveryId` with no returned claim may be the window before Create committed or an existing claim owned elsewhere. Create/Takeover results, rather than local inference, distinguish the cases.

Direct tests cover first-ID persist followed by process loss and same-ID resume; claim response loss; current/current and previous/current takeover; corrupt or missing sidecar/outbox; foreign or lost Recovery lease; flush unknown; two writes before claim rejection; mismatched claim acknowledgement; normal terminal no-ID preservation; recovery terminal completion found/not found; and no partial mutation.

## Slice P2: durable admission and activation hooks

After P0 and the accepted foundation are integrated, update `ZoneOutboxAdmissionCoordinator.cs`, `ZoneTransferSkillHandoffImportCoordinator.cs`, `GatewayConnector.cs`, and focused admission/transfer tests. P2 may be implemented in a separate worktree while P1 is in progress: it uses the existing authorized-open and authority-persist APIs, not cold-bootstrap APIs, and does not edit either runtime file owned by P1. Run combined direct tests after both slices are integrated.

Initial admission converts the exact accepted join through `ZoneLifecycleAuthorityAdapters` and calls `TryOpenAuthorized`. `ReadyAuthorized` and the newly created outbox must both be durable before `ZoneInitialAdmissionResult2Packet(Ready)` can enter the transport queue.

Transfer admission must change its current ordering. Today the Zone opens and publishes Ready before accepting the signed handoff, but `TransferPrepared/ReadyAuthorized` requires that handoff. Retain the Transfer join in a bounded pre-open state, bind a verified signed handoff to that exact pending destination and current authenticated peer, and then call `TryOpenAuthorized` with role `TransferPrepared`. Only a successful authority/outbox flush makes Ready publishable. The handoff import and acknowledgement have no gameplay, skill-import, placement, or outbox effect.

The existing Gateway can produce and send the handoff while the destination remains pending; it does not require destination Ready to freeze the source payload. Tests cover join-first and handoff-first delivery, exact duplicates, foreign/replaced peer, conflicting C2/handoff, timeout, bounded capacity, flush failure, and process loss. None creates a second journal or releases an unresolved slot.

Activation uses existing owner-fenced packets as the database result proof visible to the Zone. The Zone does not query PostgreSQL directly:

- For Initial, accept only the exact `ZoneAdmissionCommitted2Packet` from the current trusted peer and matching pending C2.
- For Transfer, accept only the exact `ZoneTransferCommit2Packet` produced by the current Gateway transfer orchestration and matching pending source/destination/handoff.

After accepting that proof, persist `CommitIntent`; after its flush, persist `Active`. Revalidate the current peer and exact pending admission at each asynchronous completion before advancing or publishing. Transfer activation uses P0's exact incoming-correlation clear in the `CommitIntent` to `Active` transition. Gameplay spawn, activation, `ZoneVisited`, event publication, and success ACK occur only after the `Active` flush. Any owner/peer change while work is pending produces no effect and retains recovery evidence. Once authorized creation succeeds, cancellation or the admission watchdog retains the durable lifecycle obligation for cleanup/recovery; it must not fall back to the legacy empty-close proof.

## Slice P2.5: durable ordinary Gather permit hooks

This completes the existing persist-before-effect contract; it adds no economy feature or sidecar schema. Begin after P2 is frozen to avoid overlapping admission work. Update `ZoneGatherPermitRegistry`, the runtime facade, control retry handling and direct tests in a separate worktree.

Under the exact Active authority and current peer, reserve the operation ticket, persist `GrantIntent`, revalidate authority, then persist `Granted`. Only the successful Granted flush permits the first Grant send. Release persists `ReleaseIntent` before releasing the operation, then persists `Released` before its receipt or tombstone is published. Use the existing `FromPermit` adapter to retain the exact permit identity, command hash and frozen byte count; do not store or reconstruct the business command body.

The durable `Granted` flush is the permit authorization boundary. An exact already Granted permit may be delivered, redelivered or offered for recovery during ordinary `DrainIntent`/`Draining`; these sends convey the existing authorization and cannot allocate or replace a permit. No persisted publication marker exists, so correctness must not depend on distinguishing its first network send from a retry after a restart. Defer a new drain while `GrantIntent` has not reached `Granted`. Revalidate the current owner before every deferred write/effect retry. A bounded Connector queue must acknowledge that it retained the Grant before the Registry relinquishes its pending delivery; a full queue retains the same obligation for retry.

After persistence is accepted, including an unknown flush, retain the bounded obligation: no permit replacement, phase rollback, slot release or success response. Exact duplicates resume the same phase. Peer loss and persistence faults retain recovery evidence. Direct tests cover every flush/effect boundary and duplicate, plus combined P2 activation and P3 drain with an outstanding permit. P5 recovered Gather requires this live persistence path.

For peer loss alone, retain an explicit known-success marker only after an exact successful lifecycle-persist callback or successful operation-permit-release callback, bound to the retained record/ticket. The same ordinary C2/current owner, or the same recovery consumer with a refreshed current proof, may resume that known durable step only after revalidating the unchanged runtime lease/fence, checkpoint and permit identity. A proof refresh cannot replace the consumer or confer a new lease's authority. Do not repeat an already completed effect. Faulted, stopped, unknown or mismatched completions have no such marker and remain RecoveryRequired for P5/8B; an apparent current record never substitutes for a successful callback. Connector-retained notification retries remain separate from mutation resumption.

## Slice P3a: drain through durable lifecycle intent

After P1 is integrated, this work proceeds in three separately reviewed changes: Close coordinator and runtime phase hooks; the bounded Transfer Begin evidence protocol; then Transfer coordinator and runtime phase hooks. The Close change may proceed in parallel with P2 in its own worktree. It updates `ZoneNormalCloseCoordinator.cs`, the runtime facade and direct phase tests while retaining the existing Begin/drain/dequeue contract. It does not edit P2's admission, handoff-import or `GatewayConnector.cs` files.

The existing Transfer Begin identity contains only IDs and a handoff hash, so it cannot create P0's durable Switch record. Before the Transfer phase hook, extend only `ZoneTransferDrainBegin2Packet` with the Gateway's already frozen `RetirementId`, canonical handoff payload and original handoff MAC. The Gateway must copy these values from its bounded pending transfer; the Source must not allocate or reconstruct them. The outer orchestration MAC binds all three added fields, while the inner handoff MAC remains independently verified in its existing domain. The Source accepts the evidence only when decoded handoff ID, transfer ID, payload hash, full source and destination exactly match the outer identity, then retains an immutable copy for the one-time P0 transition. An identity-only old Begin, any field mutation, invalid inner MAC, conflicting duplicate or oversized payload is rejected without state change. Exact retry sends and accepts the same bytes and `RetirementId`. Keep `ZoneTransferOrchestrationProtocol.cs` as the single shared source and verify the backend source-link/build closure; do not create a second packet or canonical codec.

The final Transfer change updates `ZoneTransferDrainCoordinator.cs`, the runtime facade and direct phase tests, consuming only that verified frozen Begin evidence. After P2 is integrated, verify both Close and Transfer transitions against an authority activated by P2 and the actual Connector send path. These isolated coordinator stages are not completed live integration.

For an exact current Close or Switch Begin:

1. Persist `DrainIntent` with the stable operation intent and correlations. Switch uses P0's one-time outgoing handoff introduction.
2. After that flush, apply the existing runtime production fence.
3. Persist `Draining`; only after its flush request outbox Seal.
4. When the outbox is exactly sealed and issued equals acknowledged equals final, persist `DrainReady`.
5. Persist `LifecycleIntent` and only after that flush send `ZoneNormalCloseReady2Packet` or `ZoneTransferDrainReady2Packet`.

Thus an ordinary Close/Switch HTTP mutation and a recovery Advance always start after durable intent. Exact duplicate Begin returns the same pending/result state and does not allocate IDs or advance twice. Checkpoint-pending recovery, a failed flush, unresolved permit, outstanding event, lost peer, or conflicting operation produces no Ready and no later effect.

Once persistence of `DrainIntent` starts, including an unknown flush result, an ordinary Transfer abort must not acknowledge success or restore Active. Only a definitely unaccepted operation may use the earlier abort path. No durable phase rollback or new cancellation transition is introduced. Combined Gateway tests must verify that a rejected abort retains the bounded obligation for recovery.

## Slice P3b: recorded lifecycle, retirement, receipt, and confirmation

Update `ZoneSourceRetirementCoordinator.cs`, its `GatewayConnector.cs` handlers, the runtime metadata handoff, and direct ordinary/recovery tests. This slice builds on the already integrated ordinary Applied/Receipt behavior; it does not alter Switch or the existing normal-retirement retention contract.

An exact owner-fenced source-retirement/commit command received after the Gateway's database success authorizes `LifecycleRecorded`. Flush it before accepting the existing source-retirement operation. Allocate the stable receipt identifier in the bounded obligation, persist `RetirementAccepted`, and only then perform the one-shot metadata writer/OS lock/authority lease handoff and physical/local leave. Once cleanup is exact, persist `ReceiptReady` containing that already allocated receipt. Send the receipt only from the successful flush callback.

On an exact receipt confirmation, persist `Confirmed` first. Only its successful flush may produce the existing normal Applied/transfer Applied response or enter recovery completion. A send never precedes the durable phase it reports.

For a recovery obligation, retain the metadata owner and sidecar through the exact database completion receipt and a current-authority recheck. Completion cannot delete one half of the state. The later 8B ownership handoff atomically acquires the exact Original, Step 8A Target, `RecoveryId`, and current authority before releasing the Step 8A A/ZA charge; failure of either half retains the existing charged obligation. Exact old Offer/Target duplicates do not mutate. The accepted same-auth/session new-consumer target recanonicalization behavior remains unchanged.

## Slice P4: Gateway lifecycle recovery HTTP client

This slice is independent of Zone phase wiring and is the preferred next implementation candidate.

Add one shared source file, `backend/Shared/LifecycleRecoveryRequestLimits.cs`, and source-link it into ProgressServer and GatewayServer. Move the existing exact maximum calculation from `ProgressOptions.CalculateMaxLifecycleRecoveryRequestBytes` into that shared file. It remains the maximum of the checkpoint envelope with two maximum canonical sidecars and the recovered-event submission envelope with one maximum sidecar plus `ZoneProgressEventSavedBytesCodec.MaxSavedBytes`, including worst-case accepted escaped metadata. GatewayServer additionally source-links `LifecycleRecoveryContracts.cs`; it already references ProgressDomain and links the saved-bytes codec.

The move must preserve the current numeric value and derivation. Progress middleware/Kestrel and the Gateway's pre-HTTP check read the same shared value. The shared calculation depends only on ProgressDomain's `ZoneLifecycleAuthorityCodec`, the shared `ZoneProgressEventSavedBytesCodec` and recovery DTOs, and `System.Text.Json`. Update the repo-root Gateway/Progress Docker explicit COPY inputs and `.dockerignore` allowlist for the two required shared files, then prove the linked-source closure with both Docker builds.

Add `backend/gateway/GatewayServer/LifecycleRecoveryProgressClient.cs` and focused Gateway tests. It provides strongly typed internal methods for exactly the 14 service-authenticated lifecycle recovery routes: six claim/completion operations, four inspect/advance operations, two recovered-event operations, and two recovered-Gather operations.

The constructor accepts only a strict absolute `http`/`https` Progress origin with no user information, query, fragment, or non-root path, and a bounded nonblank service secret. Production keeps the existing `GatewaySecurityOptions` HTTPS-or-loopback policy. Its default `HttpClientHandler` has `AllowAutoRedirect=false`, so a redirect is an application failure rather than a followed request.

The client bounds 16 in-flight calls plus 32 waiting calls, for 48 retained calls total, and applies separate queue and request deadlines. To keep maximum-shaped deep copies and serialization inside that bound, it first performs allocation-free shape/length prechecks, then atomically retains one of the 48 call slots. Only while holding that slot may it deep-freeze every nested DTO and byte array, serialize, and strictly revalidate. It then waits for one of the 16 HTTP slots. A full retained set or queue expiry returns `Busy` without HTTP. Local invalid input, queue expiry, cancellation and every failure path release the retained slot exactly once. Request expiry, non-success status, I/O failure and bounded parse failure return `Unavailable`; caller cancellation remains distinguishable. It sets only the Progress service credential, performs no automatic semantic retry, and leaves the owning coordinator holding the same frozen request for exact retry. `InvalidLease` means reissue the exact lease after Progress restart and is never converted to database conflict or `RecoveryRequired`.

Parse an exact route-specific JSON property set, rejecting unknown, extra and duplicate properties rather than relying on System.Text.Json's default extra-property behavior. Validate a route-specific outcome state machine. Successful `Ok`, `Completed`, lease, `Recorded` and `NotRecorded` responses must echo every applicable request user, `RecoveryId`, authority key, claim version, generation/hash, event/permit identity and transport tuple. A failure outcome cannot carry an authority, receipt or lease from a success shape.

Use the shared derived request maximum directly. Do not reuse the ordinary 4 KiB limit and do not add an arbitrary margin. Derive `MaxLifecycleRecoveryResponseBytes` from the four accepted response DTO shapes and their validated field bounds; enforce it both when `Content-Length` is present and while streaming a chunked/lengthless body. The existing `NormalProgressClient` and Progress non-recovery middleware remain at 4 KiB. No method is exposed to ordinary progress or Step 8A coordinators, and this slice constructs no trusted authority booleans.

Tests exercise all 14 exact paths, headers and request types; each success and route-specific failure; mutation of every nested caller-owned object/array after invocation; every echoed field changed one at a time; unknown, extra, duplicate, null, oversized, chunked and truncated JSON; redirect, request timeout and distinct caller cancellation; 16 running plus 32 waiting calls, the 49th request returning `Busy` before deep-copy/serialization/HTTP, fairness, disposal, and exact retained-slot release on local invalid/timeout/cancel paths; an exact maximum request and one byte over with HTTP request count zero; the unchanged ordinary 4 KiB cap; and the Progress middleware boundary. Run Gateway and Progress builds, the affected Progress HTTP limit regression tests, Gateway client focused/full tests, and linux/amd64 Gateway and Progress Docker builds because the shared linked-source closure changes both production artifacts.

## Slice P4.5: recovered Gather query from retained identity

Before P5-3, correct the dedicated C2 query contract: the current full `Command` requirement cannot be satisfied after both Zone and Gateway lose memory because the approved sidecar retains only permit identity/hash/byte count. Remove `Command` from that query DTO and bind the read to the exact claimed sidecar permit, lease, command epoch/sequence/hash and frozen count. Keep claim, transport, user-lock and read-only checks. Validate stored payload shape using the minimal Gather identity, as the existing Step 8A read does, without changing Step 8A or fabricating a business body.

Update the dedicated Progress query, shared DTO and Gateway client preflight/deep-freeze/strict JSON/derived limits together. Actual PostgreSQL and HTTP tests cover Recorded, NotRecorded and Conflict using only retained sidecar evidence, plus rejection of an extra Command property. This corrects an existing recovery contract mismatch and does not add a new recovery capability.

## Prerequisite: cold recovery current-consumer lookup

Implementation d59db2dd was independently approved and integrated as 0a0b4dae in the permanent aggregate; retained acceptance evidence is in stage5f-integration-status_20260912.md. Cold Gateway loss after Step 8A advanced the ordinary consumer but before an 8B claim was created leaves the Zone with immutable Original C2 only. Redis ownership does not contain the current consumer epoch and claim ID. Create requires that exact current tuple; an Original-only Create can return ConsumerSuperseded, while Takeover cannot acquire an absent claim. Requiring a new Register would violate the recovery contract.

Add a service-authenticated, read-only lifecycle recovery current-consumer lookup, separate from Register and ordinary/8A capabilities. Its request binds the canonical current authority, UserId, RecoveryId, Original authority key and verified current Recovery authority. Under the existing runtime gate and per-user transaction lock, validate the Original placement and same authentication session/epoch lineage, the current consumer descendant, and the current Recovery owner's fencing token. An exact existing claim or completion returns its distinct outcome without a consumer tuple; conflicting identities return no authority data. Only an authorized match returns the current consumer tuple with exact user/recovery/key/generation/hash echoes. Do not add a schema, reserve or delete the consumer, create a claim, or perform gameplay effects in this lookup.

The subsequent Create retains its exact consumer compare-and-swap. A Register between lookup and Create must make Create fail without mutation; a committed Create discovered after response loss routes through the existing claim/takeover rules. The Gateway revalidates the live Zone registration, Recovery lease and Redis owner after the lookup and before Create or any Zone acknowledgement. Only the internal verified-authority factory may construct its authority evidence.

Update the dedicated shared contract, ClaimService/HTTP route, typed Gateway client and derived request/response limits together, retaining the existing bounded HTTP queue and strict response parsing. Verify real PostgreSQL read-only behavior, same-session higher consumer epochs, foreign lineage and weaker ownership rejection, exact existing claim/completion outcomes, and both orders of lookup/Register/Create races. Verify maximum canonical input, one byte over, strict JSON and every echoed identity mismatch. This is a separately reviewed prerequisite to P5-1; it is not permission to omit simultaneous Gateway-loss recovery.

## Slice P5: recovery wire and Gateway orchestration

Do not combine this into P4. Add bounded recovery Offer/command/ACK packets to both Gateway packet copies, an opaque current-authority proof builder, and a bounded Gateway recovery coordinator. Wire it through `GatewayServer.cs`, `GatewayExecutableRun.cs`, and the Zone `GatewayConnector.cs` only after the lower slices are independently approved.

Cold Zone discovery uses an independently reviewed two-stage bootstrap. Scan only the configured storage root's direct children with bounded file counts and bytes; detect overflow without silently discarding obligations, reject reparse/path escapes, and treat discovery as an untrusted hint. A new owner-free PrepareRequest reuses the existing worker's strict Recovery lease, authority, outbox header/identity/bounds and sidecar-versus-outbox validation. Retain the validated handles and OS locks in `BootstrapPrepared`; mere outbox existence is insufficient. This state blocks event, permit, seal, drain, authority writes, retirement, claim/checkpoint acknowledgements and deletion even when the retained record is Active with no RecoveryId. Only a bounded read-only Hello is allowed.

The Gateway validates that Hello's current Zone registration and exact Recovery lease before acquiring the matching Redis routing owner. Its verified owner response is checked at enqueue and immediately before worker execution against the same peer, lease, generation/hash and outbox snapshot. Freeze Gateway/token once before beginning the RecoveryId write, then enter the existing ClaimPending path on that same handle. Foreign or replacement owner responses have no effect; unknown persistence retains the frozen owner and recovery obligation and cannot authorize normal effects. Preserve the owner-known bootstrap API by composing Prepare and Enter internally; never substitute a placeholder owner. Ordinary Confirmed records without RecoveryId remain separate bounded, non-evicting terminal cleanup obligations until the existing exact database/history and current cleanup-lease proof is available.

The Zone offer carries canonical current and optional previous authority bytes/hash plus the exact Recovery lease tuple. Only an internal proof builder may create `LifecycleRecoveryCurrentAuthority` or `LifecycleRecoveryTransportEvidence`. Before creation, and again after every await, it checks the live peer; Zone registration reference, name, generation, connection attempt and Gateway host generation; the exact Recovery lease holder/request/identity/mode/fencing/expiry; and the Redis current routing owner. Public callers cannot supply bare `true` validation fields.

Keep the coordinator bounded by the accepted A/ZA obligations, without TTL/FIFO eviction. It persists the Zone checkpoint before a dependent Progress mutation or terminal ACK. It treats Progress `InvalidLease` as an exact lease-reissue path. It never uses an ordinary or Step 8A API as lifecycle authority.

Implement P5 as four reviewable commits rather than one orchestration change:

1. cold bootstrap, Create/Takeover, exact claim checkpoint and restart;
2. Inspect plus Close/Switch/PreparedCancel and drain/retirement coordination;
3. recovered event and Gather lease/reissue/submission with authority revalidation;
4. `Confirmed`, terminal takeover, completion lost-response query, sidecar deletion, and final bounded obligation release.

Each commit has direct packet/HTTP tests and owned process-loss tests. The final acceptance adds real PostgreSQL/Redis, owned Zone and Gateway process kills, exact event ACK/Seal/Close, Switch receipt with destination later Closed, missing partner authority, transfer uncertainty, completion response loss, and native/TLS/Release gates. Earlier slices must not be described as completed live recovery.
