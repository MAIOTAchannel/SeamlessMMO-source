# Stage 5F Zone durable outbox — bounded implementation plan

## Scope and guarantee boundary

This slice implements only the placement-scoped durable outbox primitive used by a Unity Zone Server. It does not connect the outbox to `GatewayConnector`, combat, gathering, transfer, Redis, or Progress HTTP. It does not change scenes, prefabs, packets, backend schema, or runtime defaults.

The aggregate at this slice's base does not yet contain the approved 5D2 Gateway wiring, so this document makes no claim that remote Gateway mode or the end-to-end Zone event path is operational.

The slice guarantees that an accepted Zone progress event is represented by one immutable, durable byte sequence until a validated terminal result is durably acknowledged. It also guarantees fail-closed admission before configured count, payload-byte, oldest-age, or physical-journal bounds are crossed. The full player-visible guarantee begins in the next wiring slice, when lethal damage and transfer completion wait for this primitive's durable result.

Production capacity values remain required configuration. This plan does not invent defaults before workload sizing. The exact limits used to create an outbox are persisted in its header and must match on reopen.

## Files

- `unity/Assets/_Server/Scripts/Progress/ZoneProgressEvent.cs`
- `unity/Assets/_Server/Scripts/Progress/ZoneProgressEvent.cs.meta`
- `unity/Assets/_Server/Scripts/Progress/ZoneDurableOutbox.cs`
- `unity/Assets/_Server/Scripts/Progress/ZoneDurableOutbox.cs.meta`
- `unity/Assets/Tests/EditMode/ZoneDurableOutboxTests.cs`
- `unity/Assets/Tests/EditMode/ZoneDurableOutboxTests.cs.meta`

The production classes use the `Seamless.ZoneProgress` namespace and only APIs available to the Unity 6000.3 server assembly: `System.IO`, `System.Text`, `System.Security.Cryptography`, collections, and synchronization primitives. They do not depend on `UnityEngine`, `JsonUtility`, `System.Text.Json`, or a new package. Use ordinary sealed classes with constructor validation and defensive copies rather than runtime-dependent record features.

## Immutable contracts

`ZoneOutboxIdentity` binds one file to:

- storage protocol version 1;
- `ZoneId`;
- positive `RuntimeGeneration`;
- `UserId`;
- positive `SessionEpoch`;
- canonical lower-case `PlacementId` UUID.

`ZoneOutboxLimits` is mandatory and contains positive `MaxPendingEvents`, `MaxPendingPayloadBytes`, `MaxOldestAge`, and `MaxJournalBytes`. These values are part of the header identity. Reopening with different values is rejected instead of silently weakening or tightening an active placement's contract.

`ZoneProgressEvent` is immutable and contains the exact future transport fields:

- `ProtocolVersion = 2`;
- canonical lower-case `EventId` UUID;
- `EventKind` equal to `EnemyKilled` or `ZoneVisited`;
- `UserId`, positive `SessionEpoch`, canonical `PlacementId`, positive `long EventSequence`, and `ZoneId`, all equal to the outbox identity;
- `EnemyKilled`: non-empty bounded `EnemyId`, empty `TransferId`;
- `ZoneVisited`: empty `EnemyId`, canonical `TransferId`, and `EventId == TransferId`.

`ZoneProgressEventCodec` produces a canonical binary payload using a fixed magic/version, big-endian integers, and UTF-8 byte-length-prefixed strings. It strictly rejects missing, trailing, non-canonical, oversized, and type-invalid values. The absolute encoded transport payload limit is 32 KiB. The exact encoded bytes are copied into the journal and returned through defensive copies; reopening never reconstructs them by reserializing mutable DTOs.

`ZoneEventDraft` has no sequence. An enemy draft contains `EnemyId`; a visit draft contains the already stable `TransferId`. UUID generation is injected for deterministic tests. `ZoneVisited` uses the transfer UUID as its event UUID. An enemy UUID and the next placement sequence are assigned exactly once when its reserved append is committed.

## Storage API and state

`ZoneDurableOutbox.CreateNew(...)` uses `FileMode.CreateNew`; it never overwrites an existing or partial file. `OpenExisting(...)` requires the exact identity, limits, ownership lease, and an existing file. Missing or unreachable storage is an error and never causes automatic placement close, session advancement, or creation of a replacement outbox.

The core exposes these operations:

- `TryReserve(ZoneEventDraft, utcNow, out ZoneOutboxReservation)`: under one gate, reserves pending count, encoded payload bytes, and the physical room required for its enqueue frame, its future maximum ACK frame, and the final Seal frame. It rejects before changing disk or gameplay state if any bound would be crossed.
- `CancelReservation(...)`: releases a same-instance, unused reservation. A reservation is one-shot; stale, foreign, committed, canceled, or double-used reservations are rejected. The wiring slice must cancel a reservation in `finally` when an attempted action does not produce its event.
- `CommitReserved(...)`: on the dedicated persistence worker, assigns the event UUID/sequence, appends and flushes the Enqueue frame, and returns the immutable event only after durability. It never calls `Task.Run` and is never invoked from Unity's frame thread by this slice.
- `ReadOldestPending()`: returns the oldest pending event and an independent copy of its exact saved transport bytes. Only this event may be sent; later events do not overtake it.
- `AcknowledgeTerminal(ZoneOutboxTerminalAck)`: accepts only the exact oldest event ID/sequence and an opaque terminal token produced after strict Gateway response validation. A non-recorded, unknown, unavailable, canceled, timed-out, or transport-failed response cannot construct this token. It appends and flushes an ACK frame before removing the event from the in-memory pending set.
- `Seal()`: appends and flushes one irreversible Seal frame containing the last issued event sequence. It rejects further reservations and appends.
- `CloseEligible`: true only when the durable Seal exists and the pending set is empty. The primitive does not call the remote `ClosePlacement` operation or delete the journal.

Events start at sequence 1 and increase by exactly one for each durable Enqueue. Overflow is rejected before writing. ACKs are oldest-first. No event is removed by elapsed time. When the persisted oldest event reaches `MaxOldestAge`, new reservations stop, while read, resend, terminal ACK, and Seal remain available. A wall clock earlier than the last persisted timestamp is treated as an admission failure so a clock rollback cannot bypass the age bound.

The journal stays append-only for the placement lifetime. Durable ACK means logical deletion across restart; acknowledged payload bytes can remain physically present. There is no compaction in this slice. `MaxJournalBytes` therefore remains a real admission bound. After `ClosePlacement` is durably committed, a later lifecycle slice may archive or delete the whole sealed journal.

## Frame and recovery rules

The header is frame sequence 0 and binds the identity, limits, format version, and zero previous hash. Enqueue, ACK, and Seal frames contain a bounded payload length, monotonically increasing frame sequence, prior frame hash, and SHA-256 frame hash. The core frame prefix (`kind`, version, sequence, length, and prior hash) has its own SHA-256 before the payload. This makes a corrupted middle length a verified corruption rather than an apparent incomplete tail. Enqueue contains persisted UTC ticks plus the exact event payload bytes and their hash. ACK contains the exact event ID/sequence and terminal disposition. Seal contains the last issued sequence.

Every header, Enqueue, ACK, and Seal write ends with `FileStream.Flush(true)`. Parsing is streaming and checks the file length against the header-bound journal limit; it does not allocate from an untrusted declared length.

Recovery distinguishes these cases:

- an incomplete final Enqueue, ACK, or Seal frame is a partial tail. Only `OpenExisting` while holding both ownership and OS locks may truncate it to the last completely verified frame and call `Flush(true)`;
- a partial header is rejected and never repaired;
- invalid length, unknown kind/version, invalid UTF-8, sequence gap, owner or limit mismatch, duplicate/conflicting event or ACK, hash mismatch, trailing bytes inside a frame, a frame after Seal, or corruption before the final incomplete frame is corruption and is rejected without truncation.

If an append loses its ownership lease or throws after bytes may have reached storage, the instance becomes faulted and performs no compensating delete or second append. A fully flushed Enqueue remains pending; a partial Enqueue is removed only by the next exclusive reopen. Gameplay completion waits until reopen resolves that state. For ACK uncertainty, a fully flushed ACK remains acknowledged, while a partial ACK leaves the identical event pending for idempotent replay. Lease loss never discards a fully flushed event.

## Exclusive ownership

`IZoneOutboxOwnershipLease` exposes the exact `ZoneOutboxIdentity`, `Active` or `Recovery` mode, its fencing token, and a current/lost check. A real lease provider is deferred to the wiring slice.

Acquisition order is external ownership lease, then a placement lock file opened with `FileShare.None`, then data-file header validation. Both handles remain held for the complete outbox lifetime. Disposal closes the data/OS lock before releasing the external lease. All mutating operations check the lease under the local operation gate.

The provider may issue a Recovery lease only after it has fenced the identity's old `RuntimeGeneration`. A Recovery worker opens the existing file, may Seal it, resends saved events, records terminal ACKs, and reaches `CloseEligible`. Active and Recovery opens must conflict at both the external lease seam and OS lock. Deployment storage must preserve exclusive file-lock behavior; storage that cannot provide it is unsupported and must fail closed.

## Direct acceptance tests

EditMode tests use temporary directories, a fake clock and UUID source, fake Active/Recovery leases, and deterministic write-failure hooks. They cover:

- strict identity/limits/header round trip, `CreateNew` non-overwrite, every byte cut of the header remaining rejected as an unrepaired partial header, and wrong identity or limits rejection;
- exact canonical EnemyKilled and ZoneVisited payloads, including `EventId == TransferId`, long sequence bounds, defensive copies, and byte-for-byte equality after reopen;
- sequence and oldest-first resend order across multiple events and restarts;
- every byte cut of the final Enqueue frame: incomplete cuts truncate to the prior frame, while the complete frame remains exactly once;
- every byte cut of the final ACK frame: incomplete cuts replay the same saved bytes, while the complete ACK suppresses replay;
- every byte cut of the final Seal frame: incomplete cuts reopen at the preceding unsealed frame, while the complete Seal remains irreversible;
- failures immediately before write, before flush, and after successful flush for Enqueue, ACK, and Seal;
- middle-frame/hash/length/kind/version/UTF-8/sequence/duplicate/conflicting-ACK/frame-after-Seal corruption, all rejected without mutation;
- count, pending payload, oldest age, physical journal, 32 KiB event, and `long` sequence overflow boundaries, with rejected admission leaving the file unchanged;
- reservation accounting, cancel, stale/double/foreign use, and concurrent reservations under one gate;
- proof that admission reserves enough physical space for every pending event's maximum ACK and one Seal, so reaching the append threshold cannot prevent drain;
- durable Seal, reopen, no later append, and `CloseEligible` only after every pending event is durably acknowledged;
- current/lost lease behavior, Active versus Recovery conflicts, a second `FileShare.None` opener, and cleanup after failure;
- full-frame versus partial-frame outcomes after simulated abrupt process termination, including retention of a flushed event after lease loss.
- core-prefix length-bit corruption with later complete frames is rejected without truncation; only a final frame with a verified prefix and incomplete payload or hash is repaired.

## Next wiring boundary

The next slice adds placement/session/Zone/runtime-generation identity to the authenticated Gateway-to-Zone join contract and opens the outbox before gameplay admission. The existing integer transfer display sequence in `GatewayConnector` is not reused as the progress event sequence.

All player-to-enemy lethal paths in `ServerCombatSystem`, `ServerSkillCombatSystem`, and `ProjectileMovement` must enter one shared pre-damage reservation gate. Gathering uses the same admission gate. Blocking disk work runs on one finite dedicated persistence worker; only its completion is returned to Unity's main loop.

`EnemyBase.OnHealthDied` must become a pending-death transition. Before durable Enqueue completion it must not set the final Dead state, disable colliders, broadcast `EntityDiedPacket`, notify `IEnemyDeathListener`, despawn, schedule replacement, or show reward/progress success. After the worker reports a verified durable event on the main loop, it performs those existing actions in their current relative order. Storage failure or uncertain append keeps the entity pending and closes new progress-producing gameplay admission; it does not present death or reward success.

The sender repeatedly transmits `ReadOldestPending()`'s saved bytes. Gateway/Progress success or durable rejection creates the terminal ACK token only after strict response validation. Unknown results are queried or retried with the same bytes and never ACKed. `ZoneVisited` is appended only for a committed transfer, never prewarm, and its progress/UI update waits for the ACKed canonical snapshot.

## Acceptance test mapping

The durable primitive's EditMode acceptance coverage is mapped to
`ZoneDurableOutboxTests` as follows:

- Header identity, limits, non-overwrite, and incomplete-header handling:
  `HeaderContractAndMiddleCorruption_AreRejectedWithoutRepair`,
  `IncompleteFinalEnqueue_IsTruncatedButCompleteFrameRemains`, and
  `HeaderWriteFailure_NeverCreatesAReplacementJournal`.
- Exact immutable payload bytes, `ZoneVisited` transfer identity, resend order, and
  restart behavior: `CommitReopenAndAcknowledge_PreservesExactCanonicalBytes`,
  `ZoneVisited_UsesTransferUuidAsEventUuid`, and
  `MultipleEventsRestart_ResendsInOriginalOldestFirstOrder` and
  `SealThenTerminalAck_ReopensAsCloseEligible`.
- Enqueue, ACK, and Seal failures before write, before flush, and after flush:
  `EnqueueWriteFailure_FaultsReaderAndReopenConvergesToExactPending`,
  `AcknowledgeWriteFailure_FaultsReaderAndReopenConvergesToExactAck`, and
  `SealWriteFailure_FaultsReaderAndReopenConvergesToExactSeal`.
- Count, payload, age, clock rollback, physical journal room, and future ACK/Seal
  reservation: `ReservationAndOldestAge_FailClosedWithoutAppending`,
  `CountPayloadAgeClockAndCreateNonoverwrite_RejectWithoutChangingJournal`, and
  `ExactCountPayloadAndPhysicalReservation_AllowDrainButRejectOneMore`.
- Duplicate issued IDs and transfer IDs, plus strict terminal-response validation:
  `IssuedEventIdAndNonterminalAck_AreRejectedWithoutAppending` and
  `TransferDuplicateAndInvalidTerminalResponses_DoNotAppend`.
- Frame chain, prefix/length, recovery bounds, type/version/UTF-8/sequence/after-Seal
  corruption, and no-repair behavior: `HeaderContractAndMiddleCorruption_AreRejectedWithoutRepair`
  and `RehashedHeaderBoundsAndFrameShapes_AreRejectedWithoutRepair`.
- Lease loss before tail repair or successful recovery return:
  `PostFlushFailureAndLeaseLoss_FailClosedAndReopenTheDurableBytes` and
  `LostLeaseBeforeTailRepairOrRecoveryReturn_LeavesFileUnchanged`.
- Lease snapshots preserve the acquired identity, mode, and fencing token; every later
  mutation, repair, and successful open checks the same full tuple:
  `LeaseSnapshot_RejectsIdentityModeAndTokenChangesWithoutWriting` and
  `IdentityChangeDuringRecovery_BlocksRepairAndReturnWithoutChangingFile`.
- Terminal ACK tokens are constructed only after strict response validation. Recovery
  decodes a non-token frame value and validates it against the current oldest event:
  `TerminalAckFactory_IsOnlyConstructionPathAndSinkRevalidatesKind` and
  `RecoveryRejectsCrossKindAcknowledgementWithoutRepair`.
- UTF-8 encoding rejects unpaired UTF-16 surrogates before admission while preserving
  canonical bytes for valid multibyte text:
  `InvalidSurrogateIsRejectedBeforeAppend_AndValidMultibyteBytesReopenExactly`.
