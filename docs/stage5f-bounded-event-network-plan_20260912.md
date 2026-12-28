# Stage 5F: bounded event network plan

Status: **implemented and validated as a local candidate on 2026-09-12**. This document defines the raw-fragment/reassembly boundary for E2a events. The implementation does not change a packet layout or enable protocol gate 2.

## Scope and immutable transport split

Channel 3 is the E2a event-only QoS path and uses `ReliableOrdered`. It carries only `ZoneProgressEventRequest2Packet` from Zone to Gateway and `ZoneProgressEventTerminal2Packet` from Gateway to Zone. A separate `NetPacketProcessor` handles those two types. The existing C2 Commit/Receipt, Hello, Register, Ready, gameplay, and movement paths remain on their current channels.

Both Unity and Gateway mirrors will set `ChannelsCount` to four when the feature is implemented. Event packet types received on channels 0--2, or any other type received on channel 3, produce zero application effects; the implementation may fail-close the offending peer. The event packet layout and the existing saved-byte and serialized-message validations remain unchanged.

V1 is preserved as an explicit compatibility condition:

- channel 0 remains gameplay with its present wire bytes and delivery method;
- channel 1 remains the existing ReliableOrdered control path, including C2 and `TargetedPacket` traffic;
- channel 2 remains the present movement-snapshot path and delivery method.

This slice does not claim a general V1 socket DoS defence. It bounds only authenticated event traffic on channel 3. A global `MaxFragmentsCount` setting is not acceptable because LiteNetLib applies it to every reliable channel, including V1 traffic.

Raw assembly admission requires an application-published, current authenticated-peer capability before the first fragment can create a held assembly. On Gateway, that capability belongs only to the current registered Zone peer and is the population counted by `Z`. On Unity, it belongs only to the current Hello-bound Gateway context. A connection alone is never capability-bearing and never creates a channel-3 ledger entry.

The adapters publish the capability only after their existing current-identity authentication/registration boundary succeeds. They invalidate it before disconnect or reset processing and whenever the current identity is replaced. The native policy compares the incoming peer with that current capability before `IncomingFragments` allocation; an unregistered, pre-Hello, pre-Register, expired, or old peer's first fragment is recycled and fail-closed with held allocation and application effects both zero.

## Why a LiteNetLib patch is required

LiteNetLib 2.1.4's public receive callback occurs after reassembly. Its only relevant public manager setting, `MaxFragmentsCount`, is global and counts fragments rather than packet bytes. In the 2.1.4 implementation, `LiteNetPeer.AddReliablePacket` first applies that global count check, creates the `IncomingFragments` array, accumulates fragments, allocates the completed packet, and only then raises the receive event. The public callback therefore cannot identify the NetPacketProcessor type before the completed allocation.

The implementation will use a version-locked, minimal 2.1.4 fork/patch rather than a `PacketLayer` workaround. A packet layer can observe raw fragments but cannot atomically share LiteNetLib's private held-fragment completion and recycling lifecycle; using it would permit split ledgers, double release, or an incorrect rejection.

The receive patch has two channel-3-only points. `NetPeer.ProcessChanneled` verifies the current authenticated capability and `ReliableOrdered` delivery before it can create the channel and its reorder buffers. `LiteNetPeer.AddReliablePacket` then invokes the per-channel policy before `IncomingFragments` is created. The policy ledger stays synchronized with first admission, a unique fragment part, completed-buffer admission, replacement, peer disconnect, and monotonic expiry. One purge primitive recycles the channel-3 reorder and held-fragment buffers before releasing every reservation exactly once. Channels 0--2 continue through the upstream 2.1.4 behavior unchanged.

The Unity and backend builds must consume the same version-locked fork artifact and source hash, based on LiteNetLib 2.1.4. The fork's license notice and the small local patch are retained. This does not authorize an unrelated LiteNetLib update.

Official 2.1.4 source evidence:

- [`LiteNetPeer.AddReliablePacket`](https://github.com/RevenantX/LiteNetLib/blob/2.1.4/LiteNetLib/LiteNetPeer.cs#L721-L830) checks `MaxFragmentsCount`, creates the held-fragment array, and allocates the resulting packet before `CreateReceiveEvent`.
- [`LiteNetManager.MaxFragmentsCount`](https://github.com/RevenantX/LiteNetLib/blob/2.1.4/LiteNetLib/LiteNetManager.cs#L180-L187) is a manager-wide reliable-fragment count rather than a type or channel byte limit; its event delivery is after the reader is created at [`CreateEvent`/`ProcessEvent`](https://github.com/RevenantX/LiteNetLib/blob/2.1.4/LiteNetLib/LiteNetManager.cs#L325-L400).
- [`NetConstants`](https://github.com/RevenantX/LiteNetLib/blob/2.1.4/LiteNetLib/NetConstants.cs#L50-L99) defines the 4-byte channeled header, 6-byte fragment header, and initial 1024-byte MTU used by this packet budget.

## Bounded assembly policy

The existing request contract permits 1--32 KiB saved bytes and caps its serialized event message at 34 KiB (34,816 bytes). The dedicated path explicitly configures and validates `MtuDiscovery == false` and `MtuOverride == 0` for its 2.1.4 manager, then directly asserts every event peer's `Mtu == 1024` at startup and in native tests. With that fixed initial MTU and 10 bytes of channeled-plus-fragment headers, a legal maximum event uses at most 35 fragments. The source adapter rejects a serialized event message of 34,817 bytes or more before sending; the patched receiver rejects a channel-3 assembly declaring more than 35 fragments before allocating the held-fragment array.

Before retaining every unique fragment part, the patch checks that cumulative fragment payload bytes remain at or below 34,816. A part that would exceed that value is recycled and fail-closes the peer before it can be retained or copied into a completed packet. Thus 35 fragments are a structural ceiling, not permission to retain the 35,490 bytes that 35 full 1,014-byte fragment payloads could declare.

After current-capability admission and before `IncomingFragments` allocation, the receiver reserves a conservative assembly-memory budget `R` before accepting the first fragment. The byte ledger is not payload-only: `R` includes the worst-case retained fragment packet buffers, the fixed 35-entry held-fragment reference array, and the simultaneously allocated completed packet buffer. Fixed per-assembly metadata is accounted for by `R` or by a separately bounded metadata counter; the implementation must state which choice it makes and prove that the aggregate retained allocation cannot exceed its ledger. The 35 reference slots are also bounded by the assembly-count ledger and never grow with untrusted fragment metadata.

It maintains both a per-peer and an aggregate ledger for assembly count and this conservative reserved memory. The fixed 64-slot `ReliableOrdered` reorder window is a separate conservative per-authenticated-peer reservation `W`; it covers retained packet-pool buffers, array references, and ACK metadata and is included as `Z * W` in the Gateway startup aggregate (and in Unity's current-context aggregate). It admits a new assembly only when both assembly ledgers have capacity; overflow fail-closes the offending peer and releases that peer's channel-3 reorder and held-fragment reservations. It does not log event bytes, payload contents, IDs, or credentials. If a future transport configuration changes MTU discovery or override, the implementation must reject startup until it recalculates, with checked arithmetic, both `ceil(34,816 / (MTU - 10))` and the conservative assembly-memory reservation; it must not silently keep the 35-fragment rule.

The limits derive from required capacity configuration and are deliberately not given fallback defaults:

- `A` is the Zone's existing maximum active placement capacity. Before this slice, the implementation must make that existing placement-capacity setting the single source for the event network policy. Per peer, at most `A` current event assemblies are admitted because there is one current sender attempt per committed lifecycle entry. The per-peer byte budget is `A * R` using checked arithmetic.
- `Z` is the deployment-declared maximum current registered Zone-peer count at Gateway. It is required configuration, must be added to the deployment capacity plan, and is not inferred from transient connections. The aggregate assembly and byte budgets are `Z * A` and `Z * A * R`, also with checked arithmetic. Unity admits only its bounded current Hello-bound Gateway contexts through the same capability rule.
- Remote startup rejects missing, zero, overflowing, or inconsistent `A`/`Z` configuration. The UDP assembly ledger is separate from the existing 64-entry control queue, C2's 32 admission buffer, and bridge/worker capacity; those limits must not be silently added together.

The deadline is monotonic. An incomplete event assembly expires after the existing five-second event resend interval. The expiry sweep runs before admission of a new fragment ID. At the same attempt's five-second retry boundary it first releases an expired old assembly, so old and retry assemblies cannot temporarily exceed `A`. On expiry the patch recycles every held fragment and releases the exact per-peer and aggregate ledger reservation. Completion, disconnect, and replacement use the same release path. Metrics expose current and peak assembly count/bytes plus reject and expiry totals without user, event, payload, or credential labels.

## Implementation order

1. Complete the two adapter integrations without changing V1 channel behavior.
2. Run and retain a native positive event-transport baseline on the current path.
3. Implement this bounded network slice: mirrored channel-3 registration, version-locked native patch, configuration validation, ledger metrics, and direct boundary tests.
4. Re-run that same native fixture over the exact channel-3 contract with the shared Unity/backend artifact. Protocol gate 2 remains at 1 until the full final-candidate prerequisites and acceptance have passed, including the Stage 5F gameplay/lifecycle plan, placement and TLS remote-artifact flow; then the overall plan promotes the gate once and validates that exact Release candidate. See [Stage 5F gameplay and placement lifecycle wiring plan](stage5f-gameplay-lifecycle-plan_20260912.md).

This slice changes only event transport routing and admission. It does not change event application semantics, gameplay wiring, normal close, recovery behavior, or the protocol gate.

## Required acceptance evidence

- A 34,816-byte serialized event sends and reassembles through 35 fragments; a 34,817-byte event is rejected before send, a declared 36-fragment assembly is rejected before held-fragment allocation, and unique-fragment accumulation above 34,816 is rejected before retention.
- A pre-Hello/pre-Register peer's first channel-3 fragment and an old peer's first fragment after capability invalidation create zero held allocation, ledger reservation, and application effects. Gateway accepts only the current registered Zone capability; Unity accepts only the current Hello-bound Gateway capability.
- Fragment-ID churn, partial assemblies, duplicate and out-of-order parts, first-fragment type spoofing, and wrong channel/type combinations produce no event effect and release every reservation exactly once.
- A monotonic injected clock proves 4.999 seconds does not expire and 5.000 seconds does; expiry recycles held fragments and restores both ledgers. The sweep precedes new fragment-ID admission, so a same-attempt five-second retry never overlaps an expired old assembly beyond `A`.
- Per-peer exhaustion rejects only that peer while another eligible peer continues. Aggregate exhaustion, peer disconnect, and reconnect return assembly count and byte ledgers to the expected values.
- Unity and backend use the same pinned artifact/source hash. Native tests assert `MtuDiscovery == false`, `MtuOverride == 0`, and event-peer `Mtu == 1024`; any future MTU configuration recalculates fragment and memory reservations rather than retaining 35. A retained-allocation test proves the conservative byte ledger covers fragment buffers, reference-array/metadata accounting, and the completed buffer. The upstream 2.1.4 path for channels 0--2 is byte- and delivery-method-diff checked, including a V1 `TargetedPacket` larger than 34 KiB.
- Existing event bounds remain covered by the mirrored validators: 32 KiB saved bytes and 34 KiB serialized request bytes in [`GatewayControlPackets.cs`](../backend/gateway/GatewayServer/GatewayControlPackets.cs) and [`GatewayControlPackets.cs`](../unity/Assets/_Server/Scripts/Packets/GatewayControlPackets.cs). The existing common receive boundaries remain the baseline for comparison: [`NetworkManagerBase.cs`](../unity/Assets/_Shared/Scripts/NetworkManagerBase.cs) and [`GatewayExecutableRun.cs`](../backend/gateway/GatewayServer/GatewayExecutableRun.cs).

The capacity rationale follows the project's rule to budget both counts and bytes and to observe queue age/pressure; it does not turn provisional deployment capacity into a hidden runtime default. See [persistence capacity design](persistence-capacity-design_20260910.md) and the current adapter statement of the unresolved raw-reassembly requirement in [E2a Unity Gateway adapter](stage5f-e2a-unity-adapter_20260912.md).

## Candidate evidence (2026-09-12)

- Both runtimes consume `Seamless.LiteNetLib.Bounded` `2.1.4-bounded-event-network.2`. The deterministic package SHA-256 is `305F60D89DA78AB3800FBE08D1D8A2948CAD595785DF159FA805BF9E4489FBB1`; its `net8.0` DLL is `CED17BE6EA11CB31DD758CD21AB38ADC668E617A681BCDF6CD559F4A9842DF87`, and its `netstandard2.1`/Unity DLL is `77D7ABB04AD39D7193A7221634F59EFCF6981044580579A772248215151D33A0`. Five backend consumers restored from a new repository-owned empty cache, resolved that exact local identity and DLL hash, and built in Release. An empty local feed produced `NU1101` and confirmed that package source mapping did not consider NuGet.org for this exact package ID.
- The fork contract suite passed 27/27. It covers the 35-fragment and 34,816-byte limits, overflow, reorder, duplicate, expiry, invalidation, reader and pending-event ownership, application exceptions, V1 channels 0--2, three-channel stop, and three-channel inbound rejection before channel-array initialization.
- Gateway tests passed 958/960 with the two opt-in native tests skipped. Unity EditMode passed 711/713 with those same two native tests skipped. The native Zone event pair and native Guild compatibility pair each passed backend 1/1 and Unity 1/1 with no skip, using Unity 6000.3.16f1 and leaving no owned Editor process. The Zone pair also verifies that required `A` is shared by the production policy, runtime, lifecycle registry, sender, and admission coordinator.
- The remote artifact E2E suite passed 51/51. Stage 6 deployment validation and CI/backup alignment validation both passed. Compose and Kubernetes provide the required `ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS`; only Gateway receives the required `GATEWAY_MAX_REGISTERED_ZONES`.
- Protocol gate 2 remains disabled. Promotion still requires every final-candidate condition in the gameplay/lifecycle plan and the exact combined candidate after later slices are integrated.

### Combined integration evidence

The network slice was integrated with PendingDeath, the Zone Gather permit, and Gateway Gather client Slice A in `e75e4bfb`. The three overlapping files retain both the existing permit behavior and dedicated event-channel behavior. A saturation fixture now fills the reliable control queue with bounded 8 KiB packets until the actual queue reaches its threshold, rather than assuming a fixed send count creates saturation.

The combined Gateway run recorded 986 tests: 983 passed, one failed, and two opt-in native tests were skipped (`C:/Temp/bounded-event-aggregate/AggregateGatewayFull.trx`). The failure was `ExecutableHostRemoteCommandAcceptanceMatrix_UsesCanonicalHttpAndUdpPackets(dockerCase: True)`, which passed its isolated rerun (`AggregateHostMatrixRetry.trx`, 1/1); this is not reported as a clean full-suite pass. The old `.1` three-channel Stop exception and its subsequent host-start failure cascade did not recur. Network focused tests passed 7/7. Unity adapter tests passed 11/11, and the final combined Unity run passed 727 of 729 tests with zero failures and two opt-in native skips (`AggregateUnityFull3.xml`). Native pair evidence above remains a separate run.

The `.2` manifest hashes, fresh-cache restore, Gateway Release build, conflict-marker scan, and staged whitespace check passed. No owned Unity Editor remained. The two preexisting ProjectSettings changes were preserved without staging. Independent Sol review approved this integration; Gather Gateway state-machine wiring, canonical projection ordering, close, transfer, recovery, and final Release promotion remain outside this acceptance.
