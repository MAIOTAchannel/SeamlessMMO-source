# Stage 5F normal-close drain evidence

Step 6B adds the Zone-side Begin/Ready runtime path. `ZoneNormalCloseBegin2Packet` freezes the full active C2 tuple and RetirementId. `ZoneNormalCloseReady2Packet` adds the sealed final event sequence. Gateway replacement, recorded Close, Transfer, Recovery, UI, and protocol-gate promotion remain outside this slice.

The runtime sets a CloseDrain marker before admitting the bounded normal-close entry. It rejects new event and Gather reservations while preserving Commit/Cancel and their callbacks for pre-Begin event reservations, exact release of existing Gather permits, and sender read, proof-refresh, and terminal-ACK controls. Only event reservation/commit work and Reserved or ReleasePending permits delay Seal. The coordinator requests Seal after those production obligations resolve and publishes Ready only after all saved events are terminally acknowledged and the outbox is CloseEligible.

Ready entries are bounded by A without TTL eviction. The connector retries one due Ready per drain with a persistent round-robin cursor, 100 ms exponential backoff capped at two seconds, and the existing control-queue threshold below 64. Same-peer duplicates preserve cadence; disconnect removes only the peer binding; an exact replay from the newly committed current session owner resets delivery. Begin, each Ready retry, and the initial Ready-owned Close recheck that current session owner, so a connected former owner cannot rebind, receive, or consume the transition. Transport enqueue and an empty queue do not release the entry.

An initial `Close` source-retirement request requires the exact Ready tuple. The Ready entry is released only after Step 6A `TryRequest` accepts that tuple. Later pending or confirmed exact Close replays are routed by Step 6A's own bounded active/confirmed ledger through `IsKnownExactRequest`; eviction removes that routing authority. A source-retirement request without a normal-close entry reaches Step 6A only for `Switch`.

Focused verification used Unity 6000.3.16f1 through the required Unity CLI and completed with no Editor process owned by this worktree:

- `focused-final-r6.xml`: 138 passed, 0 failed. This includes all changed runtime, coordinator, production connector, production pending-death, and actual transport fixtures, plus the real UDP reconnect fixture.
- `normal-close-saturation-r3.xml`: 1 passed, 0 failed. This isolates actual control-queue saturation, retained retry cadence, round-robin progress, and capacity retention.
- `live-former-owner-r3.xml`: 1 passed, 0 failed. This isolates a connected former peer after exact owner replay and proves that only the current owner can rebind Ready or submit the initial Close.
- `worker-fatal-cleanup.xml`: 1 passed, 0 failed. This isolates worker-fatal behavior while guaranteeing the blocked worker is released during assertion cleanup.

After independent review of the focused candidate, the same code candidate completed the one permitted full EditMode run:

- `full-editmode-final.xml`: 768 total, 766 passed, 0 failed, 2 skipped. The worktree owned zero Unity, testhost, or dotnet processes before and after the run.
