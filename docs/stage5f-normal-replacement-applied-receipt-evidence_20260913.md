# Stage 5F ordinary replacement Applied/Receipt evidence

This change closes the ordinary `Close` source-retirement delivery gap without changing the Step 7B `Switch` path. After applying an exact `ZoneSourceRetireConfirm2Packet`, Zone keeps the original bounded source-retirement obligation in `AppliedPending` and retries one stable `ZoneNormalRetirementApplied2Packet` with persistent round-robin scheduling and 100 ms exponential backoff capped at two seconds. Only the exact current-peer `ZoneNormalRetirementAppliedReceipt2Packet` releases that obligation; queue acceptance, transport acknowledgement, duplicate registration, timeout, and FIFO pressure do not release it.

Gateway tracks successor completion and source application independently. The global and per-zone replacement charge remains held until both conditions are true. A historical exact source receipt can requeue its own confirm while application remains unresolved without changing a later replacement for the same user. Once the tracked replacement is complete, a valid Applied packet from the current registered source Zone receives a stateless exact Receipt without recreating replacement, database, session, or gameplay authority. This stateless response confirms only an already-applied source confirm; it does not recover a confirm lost with Gateway process memory.

The backend and Unity packet mirrors bind the full original source C2 tuple, `RetirementId`, `Close`, final event sequence, source receipt id, and stable applied id. Direct tests cover full-field packet mutation, ordinary per-zone and global capacity, successor-before-Applied and Applied-before-successor ordering, immutable historical receipt replay, current-peer rebinding, same-peer cadence preservation, full control-queue round-robin progress, exact Receipt release, wrong and foreign peers, and unchanged transfer retirement behavior.

Verification artifacts for the frozen source candidate:

- `C:\Temp\ordinary-applied-backend-focused5\ordinary-applied-backend-focused5.trx`: 26 passed, 0 failed; SHA-256 `05DECA52ACE734FC9BB7EBACEC546B4108FAA30594334F8C3CBF9C678A2BFB1C`.
- `C:\Temp\ordinary-applied-unity-focused8.xml`: 100 passed, 0 failed; SHA-256 `757D5C1C56E4196F34093B20EB0815D1565D998EF3C91E834C78F8CD7D8668E0`.
- `C:\Temp\ordinary-applied-actual-udp-db2\ordinary-applied-actual-udp-db2.trx`: 1 passed, 0 failed; SHA-256 `E670AAD030DA8F5CAC90493DE89C303D4C3118CCD0FF398DE72DE35DDA704A90`. This runs PostgreSQL, the Progress child process, Gateway, and a real UDP Zone peer, and verifies the post-successor stateless exact Receipt and wrong-source no-effect boundary.
- `C:\Temp\ordinary-applied-unity-full2.xml`: 813 total, 811 passed, 0 failed, 2 native-platform skips; SHA-256 `BFFCCCCA862D15AA73131CCA333B554986805E1C67B56CEDBA812C9223BD141F`.
- `C:\Temp\ordinary-applied-gateway-matrix-fixed\matrix.trx`: 1 passed, 0 failed; SHA-256 `A16632A1156EEB78058321D2828C72DB7B2F9C245A25A483EDA889C7A828C5E0`.
- `C:\Temp\ordinary-applied-gateway-related-final\related.trx`: 34 passed, 0 failed; SHA-256 `389DB7E62A1FD04C16259375C888EE57178CDA1504958800953BA510E0A5C73C`.
- `C:\Temp\ordinary-applied-gateway-full-final\full.trx`: 1,110 total, 1,108 passed, 0 failed, 2 native Unity tests not executed; SHA-256 `13B48D0050AE3722B625D99CB6D2B874A30C601142880C0EC1083ED294451649`.

The first Gateway full run exposed that the Redis reconnect fixture emulated the legacy Close Confirm exchange but did not send the new ordinary Applied control or consume its Receipt. The fixture now follows the production protocol with a stable Applied id per retirement while preserving the explicit-drop hooks and the unchanged Switch path. The exact matrix, related tests, and final full suite above passed without weakening the runtime capacity or retention contract.

The final Unity full run left no Unity process owned by this worktree. `EditorBuildSettings.asset` and `ShaderGraphSettings.asset` have only line-ending differences and are excluded from the candidate.
