# C2 initial-admission cleanup completion

Status: Sol-approved C2 implementation evidence, 2026-09-12. This document does not claim production completion or change the compiled remote protocol gate.

## Bounded ownership

Reserve one cleanup slot before starting an admission. Pending admissions plus cleanup tombstones must never exceed 32. Cancellation or Ready failure converts the same slot into an immutable tombstone containing the originating full Join2 identity, placement UUID, Zone manager/name/generation, and admission attempt. Successful Ready remains an active Zone reservation until the later E2 committed-lifecycle handoff defines its release.

A cleanup proof is valid only after known CreateNew success, an event path that never opened, and successful local empty seal/close. Missing storage, an existing journal, uncertain writes, or uncertain cleanup cannot authorize Close(finalSequence 0).

## Proof, Close, and receipt

1. Zone retains each valid proof in bounded retry state and sends CleanupProof2 to the authenticated current Gateway. A one-shot dequeue must not discard an unacknowledged proof.
2. Gateway accepts a proof only from the current registered Zone peer/generation and only when every originating tuple field matches its tombstone. The originating consumer describes what was cleaned; it is not current HTTP authority.
3. On a same-authentication reconnect, complete normal registration and obtain the current owner/consumer. Keep that session invisible and staged. Use those fresh credentials to close the tombstone's original placement UUID with final sequence zero.
4. Busy, Unavailable, cancellation, and transport exceptions retain the same UUID and retry with bounded backoff. Each tombstone has at most one request in flight; completion permits remain held through callback cleanup. Owner loss defers work to the next valid consumer.
5. HTTP Close success changes the tombstone to `CloseSucceededAwaitReceipt`. Retain the slot and send CleanupAck2 containing a stable receipt UUID and the full originating tuple. Resend after same-generation peer reconnect. A queued send alone does not retire the tombstone.
6. Zone verifies the authenticated current Gateway and tuple, removes the matching proof, and returns CleanupAckReceipt2. If that proof was removed by an earlier valid Ack, Zone may answer the authenticated duplicate Ack again without retaining an unbounded completed history. The receipt UUID is only a correlation ID, not authorization.
7. Gateway retires the tombstone and slot only after the current registered Zone peer/generation returns the exact receipt UUID and tuple. Then resume the staged session's Zone query and new placement admission.

Wrong tuples, receipts, peers, generations, and false or uncertain proof flags neither close nor retire anything. Waiting for a receipt preserves the original bounded slot; 32 such records reject new admission rather than grow without limit.

## Bounded cleanup transport (Sol approved)

The in-memory cleanup record is already slot-bounded; its control delivery must also be bounded. Gateway Ack tombstones and Zone proof retries therefore keep a monotonic last-observed retry clock, a next-send time, and a capped 100 ms-to-2 s backoff. Clock rollback cannot create a per-tick retry loop. Before an Ack, proof, or receipt is serialized or enqueued, the connected target peer's ReliableOrdered control queue is read and compared to the fixed 64-packet cap. A full or disconnected peer receives no enqueue and is not forcibly disconnected; the existing tombstone/proof remains fail-closed for the next bounded retry.

The Zone checks each authenticated Gateway independently before constructing a proof packet. A full peer cannot starve an available peer, and when all peers are full the coordinator keeps the proof without repeatedly serializing it on every main-loop tick. A proof retry entry is created only for a coordinator-retained proof, is removed by its exact authenticated Ack, and is cleared during connector shutdown; together with the coordinator's proof capacity this keeps retry tracking finite. Same-generation registration, same-auth authenticated Hello, and reconnect make the next retry immediately eligible while preserving its proof tuple and receipt UUID. A known successful HTTP Close is never replayed merely because this control retry occurs.

## Recovery boundary and acceptance

Same-generation transport disconnect/reconnect must converge through Ack retry and receipt without repeating HTTP Close after a known success. Gateway/Zone process crashes and Zone generation changes require the later E2 durable recovery path. This slice must not infer cleanup from absent storage or retire uncertain records after a timeout.

Required evidence includes timeout → exact Cancel → local proof → Close(0) once → receipt → same-auth new-consumer admission; all proof/authority mismatch cases; Close uncertainty and owner loss; Ack loss before and after Zone proof deletion followed by reconnect; 32-slot exhaustion and exact release; and shutdown with no late effects.

## Current C2 evidence (Sol approved)

On 2026-09-12, the focused executable-host command `dotnet test backend/gateway/GatewayServer.Tests/GatewayServer.Tests.csproj --no-build --filter "FullyQualifiedName~C2" --logger "trx;LogFileName=C2QueueAll.trx"` passed 12 tests with Docker Redis. The result is `backend/gateway/GatewayServer.Tests/TestResults/C2QueueAll.trx`. Unity 6000.3.16f1 EditMode `GatewayConnectorRemoteOutboxPathTests` also passed 11 tests (`unity/TestResults/C2QueueGatewayConnector.xml`). This is focused C2 evidence, not a full Gateway-suite result.

The owner-loss/known-Close test uses a held fake HTTP Close and real Gateway UDP plus Redis ownership. It verifies the one Close request uses the old immutable placement UUID and the then-current consumer epoch/claim. If ownership is stolen before the delayed `Ok`, the known completion is retained for receipt but causes no Ack, retirement, new Join2, or client acceptance. A subsequent same-authentication registration must obtain a fresh full consumer and current Redis ownership before it can send the stable Ack. If ownership is stolen again immediately before receipt, the exact receipt still retires nothing; a later current owner resends the same receipt ID and only then resumes a new placement admission. The test also asserts Close remains exactly once.

The dispose test holds Close, disposes the executable host, then delivers `Ok`. It observes no old-host Ack, admission, or client effects and no HTTP effects on a replacement host. The bridge discards the late completion after disposal, releasing its in-flight completion path without carrying it into the new host generation.

The same-generation Ack-retry test now accepts repeated reliable control delivery while requiring every observed Ack to keep the same receipt ID and the full originating tuple; it continues to require exactly one Close request. The queue gate has a direct boundary test, and the Unity cleanup loopback fixes the retry clock to show that long tick sequences do not enqueue unbounded proof copies; it also verifies reconnect delivery, exact-Ack retry-state removal, and duplicate stable receipts. Storage-unknown proof rejection, timeout/receipt/new-consumer admission, and 32-slot retention through exact receipt remain part of the focused 12-test set.

Sol independently approved the C2 implementation, including keeping a known successful Close and sending a stable Ack after a fresh owner is authenticated, rather than repeating Close. E2 must add durable crash and Zone-generation recovery and the explicit full-tuple `AdmissionCommitted2` transfer from initial admission to a bounded lifecycle registry. A later G3 Native Unity Gateway Guild-pair integration currently has a V1 `ZoneRegister`/`ClientJoin` fixture; it must migrate to V2 registration and exact `ClientJoin2`/Ready behavior during that integration and is not C2 evidence.

The focused C2 evidence includes authenticated GatewayHello before Join2, a full-tuple Connector Cancel fence, an eight-second Ready deadline starting once at successful Join2 send, worker permits at TryBegin including Active credential refresh, and staged spawn that becomes visible to owner and observers only after Ready. These are implementation and test claims subject to the independent review above.

## Review clarification: Zone reservation and Gateway commit

The Sol reviewer clarified that successful Ready completion above means the end-to-end Gateway admission commit, not merely the Zone sending Ready. The Gateway may still fail projection or presence after receiving Ready and send an exact Cancel. The Zone must retain its original reservation so this late Cancel can convert that same slot into a cleanup proof.

In the current production coordinator its capacity equals the runtime's maximum active placements. Retaining an Active entry therefore reflects a still-owned runtime placement, not a completed-history leak. Normal leave and event-path retirement are E2 work. Releasing this Zone reservation on successful admission requires an explicit exact full-tuple Gateway commit signal, such as AdmissionCommitted2, followed by transfer of active ownership to a separately bounded lifecycle registry. Do not remove the reservation on Ready send alone or rely on obtaining a new proof slot after cancellation.

The Zone's proof retry must also converge when multiple authenticated Gateways are connected: disconnecting the original peer must not permanently pin its proof to another connected Gateway. Wrong-tuple ACKs must not change routing before validation. Gateway tombstone matching remains the authority for Close and final retirement; the receipt is only correlation.
