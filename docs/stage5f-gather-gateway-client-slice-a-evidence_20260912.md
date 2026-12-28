# Stage 5F Gather Gateway Slice A evidence

Slice A centralizes the persisted normal-command idempotency hash in
`backend/Shared/NormalProgressCommandHash.cs`. Both ProgressServer and the production Gateway source-link that same
database-independent helper. Its `normal-progress-command-v1` binary layout remains UTF-8 with Int32BE byte lengths,
the existing field order, signed big-endian integers, null-to-empty text, and uppercase SHA-256 output.

`NormalProgressClient.ReplayRecordedAsync` sends only the read-only
`/api/progress/normal/recorded-command` request. It freezes both current and original authority tuples plus the Gather
command before serialization, requires a newer current consumer, and accepts `Recorded` only when the embedded normal
response is recorded and validates against the original frozen command. `NotRecorded` is never synthesized from HTTP,
timeout, malformed JSON, oversize responses, or authority failures.

Focused evidence is saved outside the worktree:

- `C:\Temp\gather-gateway-client\gateway-normal-progress-client-review-focused.trx` — 70 passed, including the
  Gateway-linked independent hash vector and all seven non-recorded outcome/inner-response combinations.
- `C:\Temp\gather-gateway-client\progress-normal-hash-recorded-focused.trx` — 18 passed, including PostgreSQL
  recorded-query/hash round trips.
- `C:\Temp\gather-gateway-client\progress-full-slice-a.trx` — 360 passed.

The Gateway full run is recorded at `C:\Temp\gather-gateway-client\gateway-full-slice-a.trx`: 928 passed, 35 failed,
and 2 skipped. It is not Slice A success evidence. The first failure is the known bounded network package `.1`
ChannelsCount3 shutdown regression (`LiteNetLib.NetPeer.PurgeChannelThreeFragments` `IndexOutOfRangeException`), after
which Docker host cases cascade with “Only one Gateway host may run at a time”. The package `.2` fix is integrated in a
separate network worktree; the aggregate Gateway full run remains required after that integration.

For the later permit slice, `FrozenRequestByteCount` means the UTF-8 byte length of the one immutable serialized
`NormalProgressCommandEnvelope` HTTP body. Headers are excluded; every retry uses those exact body bytes and the same
content type. It is unrelated to the binary idempotency-hash input length.
