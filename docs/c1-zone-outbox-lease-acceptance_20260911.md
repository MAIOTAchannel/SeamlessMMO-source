# C1 zone outbox lease acceptance matrix

## Status

C1 is awaiting Sol re-review. Groups A and B are implemented and directly validated in this worktree.

## Group A complete

| Requirement | Direct coverage |
|---|---|
| Recovery preserves an unexpired same holder/request lease as Replay, rejects a foreign Recovery tuple, and fences only a non-live Active lease | `RecoveryReplaysItsOwnTupleConflictsForForeignHolderAndOnlyFencesNonLiveActive` |
| Renew checks the registry in the same Redis Lua transaction: Active requires its live generation and Recovery requires that generation not be live | `RenewRequiresItsModeSpecificRegistryStateAtTheRedisTimeOfCas` |
| Identity Redis fields cannot collide through delimiters, and Zone/User values use strict UTF-8 with a 128-byte bound | `IdentityFieldIsUnambiguousAndValidatesStrictUtf8ByteBounds` |
| A volume root remains fully qualified and is retained as the parent of the generated journal path | `StorageLocator_IsExplicitDeterministicDistinctAndLeavesNoFallbackOrLockGap` |

## Group B complete

| Requirement | Direct coverage |
|---|---|
| Every `IsCurrent` check renews its full tuple with the authority; immediate Recovery fencing and a local UTC rollback fail closed | `ActualLeaseClient_ContactsAuthorityAfterImmediateRecoveryFenceAndUtcRollback` |
| Positive-but-past and unrepresentable expiry values fail closed | `ActualLeaseClient_RejectsPastAndUnrepresentableExpiryAndRedirectOrOversizedResponses` |
| The client rejects redirects without contacting their target and bounds both declared and chunked response bodies at 1024 bytes | `ActualLeaseClient_RejectsPastAndUnrepresentableExpiryAndRedirectOrOversizedResponses` |

## Validation recorded

- `dotnet test backend/gateway/ZoneManagerServer/Tests/ZoneManagerServer.Tests.csproj --no-restore --filter FullyQualifiedName~RedisZoneOutboxLeaseStoreTests`: 6 passed.
- `dotnet test backend/gateway/ZoneManagerServer/Tests/ZoneManagerServer.Tests.csproj --no-restore`: 37 passed.
- Unity 6000.3.16f1 EditMode direct run for `ZoneOutboxLeaseClientAndStorageTests`: 6 passed, with no C# diagnostics.
- Unity 6000.3.16f1 full EditMode suite: 535 passed, with no C# diagnostics.
