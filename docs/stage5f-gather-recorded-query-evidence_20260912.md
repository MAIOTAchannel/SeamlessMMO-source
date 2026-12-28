# Step 4 Gather recorded-query evidence

This slice adds `POST /api/progress/normal/recorded-command` for a fenced owner to read the result of one frozen `Gather` command. It accepts a flat current authority, a flat original authority, and the original command; it cannot invoke the normal mutating endpoint.

The service takes the runtime gate, generation, per-user advisory lock, current root and consumer lock, then reads `normal_command_result` with `FOR UPDATE`. It returns `Recorded` only for the exact stored Gather hash and a validated canonical response. `NotRecorded` is available only after the current consumer is exact, has a strictly newer consumer epoch, and has a session epoch at least the original epoch. Any fence, gate, schema, hash, or input failure returns a non-`NotRecorded` outcome and leaves command, cooldown, revision, outbox, and result rows unchanged.

Evidence: real Postgres tests cover the old-post user-lock ordering, newer-consumer rejection of a late old POST, exact replay, mismatch and missing keys, same-session replacement, and cutover failure. The dedicated HTTP route test verifies authenticated canonical route binding.