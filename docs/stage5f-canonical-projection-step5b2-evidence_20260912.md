# Step 5B2 canonical Gather and Zone event projection evidence

This slice connects the existing Gather candidate and Zone event completion paths to the fenced canonical refresh pipeline. Gather sends a full Kind 3 batch and its historical command terminal as one prepared, one-shot artifact. Zone events retain a strict response and producer source; an online client receives the canonical refresh, while an exact current producer can receive its durable terminal when no client target exists. No DTO, Unity client, Progress database, runtime gate, or placement-close orchestration is changed.

The Zone admission runtime now separates two bounded ledgers. Unacknowledged C2 resend obligations retain the existing 32-entry bound and are released by an exact receipt. Confirmed active admissions remain available as event/Gather producer proof and are bounded by the configured per-Zone `A` and global `Z * A` limits. A receipt does not retire that proof. An exact close integration can call the active-retirement seam in Step 6C; until then, a new C2 cannot overwrite the same active PlacementId.

Final focused evidence:

- `C:\Temp\canonical-progress-projection\step5b2-focused-final-r2.trx`: 127 passed, 0 failed.
- `C:\Temp\canonical-progress-projection\step5b2-ledger-owner-final.trx`: 30 passed, 0 failed. This covers the independent C2/active limits, receipt release with the 33rd C2 obligation admitted, per-Zone/global active bounds, exact retirement, same-Placement different-C2 rejection, and Gather owner replay with original/current metadata kept separate.
- `C:\Temp\canonical-progress-projection\step5b2-actual-gather-focused-r2.trx`: 1 passed, 0 failed. The executable host uses real Request/Grant/Release/Receipt control, performs forced Read/Query/ACK after the C2 receipt, and publishes Kind 3 before the Gather terminal.
- `C:\Temp\canonical-progress-projection\step5b2-event-online-offline-actual-final.trx`: 1 passed, 0 failed. The executable host projects the online event and later drains the same durable producer source after the client disconnects.
- `dotnet build backend/gateway/GatewayServer/GatewayServer.csproj --no-restore`: 0 warnings, 0 errors.

The full Gateway run `C:\Temp\canonical-progress-projection\step5b2-gateway-full-final-r1.trx` completed with 1,022 passed, 7 failed, and 2 existing native skips. All seven failures retain their original success assertions and reach an existing re-Hello/re-admission step without first completing placement close. `RemoteZonePlacementAdmissionBridge` deliberately reuses the active PlacementId for those retries. Step 5B2 now rejects the different C2 instead of overwriting the durable old producer source. Step 6C must close and exactly retire that source before these tests return to green.

The retained failures and their first reported source positions in that run are:

- `ExecutableRemoteHostMalformedControlAbortsWithoutCallingLegacyRollbackAndAcceptsNextHello`: line 866, second same-auth SessionHello does not install a second session.
- `ExecutableHostDeferredExhaustedDisconnectBoundariesKeepPeersAndHostGenerationsIsolated`: line 2795, re-admission waits without an accepted outcome.
- `ExecutableHostRemoteAcceptInviteUnknownDeletedRedisClaimRestartsWithRecordedLookup`: line 2744, third re-admission waits without an accepted outcome.
- `ExecutableHostRemoteAcceptInviteCleanupFailureRetainsClaimWithoutPublishing(cleanupThrows: false, staleFence: "")`: line 2408, retry admission waits without an accepted outcome.
- `ExecutableHostRemoteCommandAcceptanceMatrix_UsesCanonicalHttpAndUdpPackets`: line 1808, Gather has already completed; the later Bob re-Hello is rejected as `ProgressUnavailable`.
- `ExecutableHostRemoteAcceptInviteUnknownRetainsExactRedisClaimUntilRestartReplay`: line 2568, second re-admission waits without an accepted outcome.
- `ExecutableHostRemoteAcceptInviteCleanupFailureRetainsClaimWithoutPublishing(cleanupThrows: true, staleFence: "")`: line 2408, retry admission waits without an accepted outcome.

The matrix-specific reproduction is `C:\Temp\canonical-progress-projection\step5b2-actual-matrix-known-6c-boundary.trx`: the test reaches its later re-Hello and fails its unchanged success condition there. It is not disabled, skipped, or converted to an expected failure.
