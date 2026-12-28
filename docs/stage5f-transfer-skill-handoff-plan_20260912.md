# Stage 5F Step 7A: skill drain and signed transfer handoff

This is the closed prerequisite contract supplied by the user-approved Sol planner substitute and reviewed by the integration lead. It is not implementation or acceptance evidence. Step 7B owns placement Switch, destination activation/visit, and source retirement. Same-Gateway normal transfer is the scope; Gateway process-loss cooldown recovery retains the previously documented nonpersistent boundary.

## Ownership and order

The current skill correlations belong to Gateway `SkillExecutionCoordinator._pendingBySession`; cooldown authority belongs to Gateway `SkillService._lastUsedByUserId`. A Zone-only snapshot cannot export those states. Gateway must close new source skill admission, consume every already-admitted execution result or the existing three-second timeout, and only then freeze the handoff. It must not drop pending correlations to make the drain appear complete.

The immutable handoff binds a new stable HandoffId, TransferId, the full source C2 and runtime generation, and the full Prepared destination C2 and admission attempt. Preparing or importing does not activate the destination, permit skill execution, or produce ZoneVisited. The destination imports only from the current authenticated Gateway into the exact matching Prepared lifecycle, then returns a stable exact acknowledgement.

A Transfer Ready is a retained application obligation. Control-channel saturation, an enqueue rejection, or an exception whose delivery result is unknown does not abort it. Keep one bounded retry state with the exact packet and authenticated peer, retry from 100 milliseconds with exponential backoff capped at two seconds, and serve multiple due obligations in persistent round-robin order so a shared peer's limited queue cannot starve later entries. Duplicate joins do not reset, amplify, or reorder that cadence. The Prepared capability cannot authorize handoff import until the first Ready frame has actually been accepted by the control queue. Only an exact explicit cancel, confirmed owner disconnect/replacement, or the later exact 7B transition may retire this obligation.

## Authentication and bounds

Use standard HMAC-SHA256 with a dedicated `ZONE_TRANSFER_HANDOFF_SECRET`. Require its configuration only when remote V2 Transfer is enabled; preserve unrelated normal startup, V1, and LegacyProof behavior. Generate 32 random bytes and encode them as canonical RFC 4648 standard Base64: exactly 44 ASCII characters, the first 43 in `[A-Za-z0-9+/]`, followed by one `=`. Strict decoding must yield exactly 32 bytes and re-encoding must equal the original input. Reject whitespace, URL-safe characters, missing/excess padding, all-zero decoded bytes, and explicitly enumerated known defaults/placeholders. Validation does not prove randomness. HMAC uses the decoded bytes, not the Base64 string's UTF-8 bytes.

Reject reuse of applicable authentication, Gateway server, Progress, connection, and lease secrets without exposing their values. Perform length-aware fixed-time equality checks between (1) the handoff and existing configuration strings' UTF-8 bytes, (2) the decoded handoff key and an existing secret's raw UTF-8 bytes, and (3) decoded keys when an existing secret also satisfies the same strict canonical Base64 format. This rejects equivalent raw/Base64 representations as well as an identical configured string. Do not log secret values in validation errors or tests.

The signed payload uses a versioned, length-prefixed, big-endian canonical binary format with the domain `zone-transfer-skill-handoff-v1`. It includes every identity above, the user/session/consumer binding, and an ordinally sorted list of unique skill IDs and remaining cooldown milliseconds. Bound the count and each duration by the catalog and the absolute limit of 3,600,000 milliseconds. Reject unknown, duplicate, malformed, oversized, or inconsistent entries. The MAC is exactly 64 lowercase hexadecimal characters; comparison must be fixed-time. Do not introduce a custom cryptographic primitive.

The import ledger and retained obligations are bounded by A. An exact HandoffId and payload hash duplicate returns the original ACK without importing again. A conflicting duplicate has no effect. Keep unresolved state until the explicit Switch or abort transition; elapsed time or a transport ACK cannot reclaim it. The application ACK echoes the exact full source/destination tuples, TransferId, HandoffId, and payload hash.

This MAC authenticates within the existing trusted-server boundary. All Zones sharing the key can create a valid MAC; it does not isolate a compromised Zone from other trusted servers.

## Cooldown time semantics

Immediately after skill drain, source Gateway freezes each current remaining cooldown, rounding up to milliseconds. On its first exact import, the destination sets a monotonic deadline to its current monotonic time plus that signed remaining duration. It never recalculates that deadline for duplicates. A source absolute UTC timestamp is not used to authorize destination execution.

After the recorded Switch and exact activation, skill execution must satisfy both the existing Gateway cooldown authority and the destination's imported monotonic deadline. Neither authority may be shortened. This prevents clock skew or rollback from releasing a transferred cooldown early. Transit delay can conservatively extend the destination wait; send immediately after freezing and measure that delay. Existing balance constants remain unchanged. Exact preservation without this conservative delay would require a separate trusted-clock design.

## Step 7B boundary

Step 7B resolves Gather, seals the source and durably acknowledges every saved event, then calls the single existing `SwitchPlacement(source, destination, finalSequence)` transaction. It must not call a separate source Close. Destination exact commit and imported handoff precede `ZoneVisited`, whose EventId equals TransferId. Source retirement with reason Switch follows destination commit and that visit's DurableEnqueued completion. Visible progress still waits for the acknowledged canonical projection.

## Required direct verification

Prove new skill admission is stopped while every preexisting correlation finishes or times out; the export uses actual Gateway cooldown state; Prepared import has no gameplay/visit effects; wrong peer, tuple, generation, MAC, bounds, or hash has no import or ACK effect; exact duplicates preserve the first deadline and ACK; A saturation retains unresolved state; explicit abort cleans only its own state; forward/backward wall-clock changes cannot cause early execution; and V1 behavior remains unchanged. Mirror and actual UDP tests must cover the same contract. These tests do not substitute for Step 7B, actual database, native Unity, or final Release acceptance.
