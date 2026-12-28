# Stage 5F-E1: durable event transport

Status: Sol planner decision recorded on 2026-09-12; implementation and acceptance are pending. This document does not enable the remote protocol gate or claim gameplay durability.

## Scope

E1 covers the canonical decoder/parity vectors, a dedicated Progress event HTTP client, a bounded Gateway bridge with injected authority, an oldest-only Unity sender/durable ACK adapter, and read-only ZoneManager lease validation. Actual Gateway handlers/MainTick/UDP composition, combat, gathering, transfer, and recovery orchestration belong to E2 and later slices.

The existing `ZoneProgressEvent` journal bytes and database schema remain unchanged. A transport envelope carries a canonical sender attempt UUID, runtime generation, lease mode, holder/request IDs, lease fencing token, and an independent copy of 1–32768 saved bytes. The terminal envelope echoes the attempt, generation, token, placement/event IDs, sequence, kind, SHA-256 of saved bytes, recorded flag, and outcome.

## Authority and durability

Freeze the registered Zone peer/reference, connection attempt, registry generation, and decoded placement identity before dispatch. Active traffic requires the current logical Zone/runtime generation and exact Active lease. Recovery requires an explicit capability on the current connection and an exact Recovery lease for the old generation; it must never fall back to Active authority.

Add a validator-credential-only ZoneManager endpoint that reads the exact lease identity, holder, request, mode, token, and expiry with Redis TIME in one Lua evaluation. Active requires that generation to be live; Recovery requires the old generation not to be live. Validation does not renew TTL. Credentials are never logged.

Progress's existing event transaction validates placement history (Active, or Closed with sequence at most the final sequence). No Gateway durable history or separate placement query is introduced. Replaying the exact saved bytes after Gateway restart uses the existing recorded result.

The Unity sender reads only the oldest pending event from the runtime and freezes its bytes and lease proof. There is one in-flight event per placement. Only an exact, strictly validated recorded terminal creates `ZoneOutboxTerminalAck`. The next event is read after the durable ACK completion callback has drained. Timeout, disconnect, cancellation, unknown results, malformed responses, and stale authority never acknowledge or delete the event. No new UUID or reserialization is used for retry.

## Limits and completion

Reserve capacity before admission: 16 running HTTP requests and 32 waiting requests, with a one-second queue deadline and three-second request deadline. One placement identity may have one pending event; an exact duplicate coalesces, while another payload is Busy without HTTP. The reservation remains held through the main-loop callback's `finally`, including callback exceptions.

The dedicated HTTP client accesses only `/api/progress/events`, with redirects and automatic retry disabled. JSON requests are limited to 4096 bytes and responses to 1 MiB. The asserted Zone header comes from verified authority. Validate exact event ID, recorded status, kind-specific terminal outcome, revision, changed domains, and canonical player shape. Nonterminal conflicts, missing player, backpressure, and unknown outcomes do not produce ACKs.

Recheck the complete authority tuple before completion effects. An early stale request makes zero HTTP calls. Authority lost after HTTP may follow a committed mutation; preserve that uncertainty and emit no ACK. Shutdown stops admission, cancels queued/running work as unknown, drains/disposes completions, then closes clients and the runtime. Remove completed tracking entries; do not retain unbounded history.

## Required evidence

- Fixed Unity/backend canonical vectors, strict UTF-8/trailing-data rejection, and size limits.
- Two events remain oldest-only until ACK flush; response loss, ACK loss, and restart preserve exact bytes.
- Wrong tuple, hash, token, attempt, and non-recorded results produce no ACK; Recovery requires the exact old-generation lease.
- Real Redis expiry, registry changes, and tokens above 2^53 validate without TTL extension.
- HTTP request/response limits and redirect target zero calls. Test legal maximum event input separately from raw 4096/4097-byte transport limits.
- 16 running + 32 waiting; the 49th is Busy; exceptions and shutdown release exactly once after callbacks.
- Real PostgreSQL Active/Closed sequence bounds and COMMIT-response loss followed by recorded replay and durable ACK.

Actual UDP composition and gameplay guarantees remain unproven until E2 acceptance. Legacy v1 layouts and the compiled gate value 1 remain in place.

## E2a-1 mirrored wire contract (2026-09-12)

E2a-1 adds only four unregistered packet definitions on the Gateway and Unity sides: `ZoneAdmissionCommitted2Packet`, its receipt, `ZoneProgressEventRequest2Packet`, and `ZoneProgressEventTerminal2Packet`. The committed packets carry the complete C2 identity tuple with no vitals fields. The event request carries the frozen E1 lease tuple and 1–32768 raw journal bytes; its LiteNetLib serialization is bounded at 34 KiB and retains the existing `Active`/`Recovery` meanings. The terminal retains the existing kind-specific recorded outcomes (`EnemyKilled` excludes `NoChange`; `ZoneVisited` permits it).

Both mirrors have the same field order, types, strict UUID/text/bound helpers, and direct round-trip/layout tests. Canonical payload decoding, including malformed and trailing-byte rejection, remains at the existing E1 decoder/codec boundary. No packet is registered, sent, or handled in this slice: Gateway protocol startup remains compiled at client protocol 1, recovery admission is not implemented, and adapters/runtime wiring remain E2a-2 work.
