# Stage 6 Gateway artifact separation

Status: Sol planner proposal recorded on 2026-09-12. The user authorized Sol as planner substitute for this work. Slice 1 implementation evidence is recorded below; the remaining proposal is not promotion evidence. Stage 5 gameplay, admission cleanup, event delivery and recovery acceptance remain prerequisites for promotion.

## Artifact boundary

- Keep `backend/gateway/GatewayServer/GatewayServer.csproj` as the remote production artifact. Remove Npgsql, Microsoft.Data.Sqlite and SQLitePCLRaw package references, Persistence sources and legacy-only partials from its compile/publish closure. ProgressDomain may remain for shared contracts, snapshots and catalog fingerprints.
- Add `backend/gateway/GatewayLegacyProofServer/GatewayLegacyProofServer.csproj` in a separate directory with its own obj/bin. Link common Gateway sources and include legacy persistence/runtime partials and database packages only here. Preserve Legacy and TradeProof behavior for migration and regression tests. Production manifests must not reference this artifact.
- Extract legacy DB initialization, completion/drain/dispose, write queue, rollback and guild startup restoration behind small artifact-selected partial/hook boundaries. Avoid scattering preprocessor branches across handlers. Preserve Stage 5 remote behavior rather than rewriting it in this stage.
- Remote startup accepts explicit remote mode only. Missing/legacy/trade-proof mode, or the presence of PROGRESS_STORE, PROGRESS_DB_PATH or PROGRESS_POSTGRES_CONNECTION_STRING, fails before listen with exit 78; never print values. Gateway guild state is a projection of Progress responses, not an independently persisted authority.

## Fixture and acceptance boundary

Use explicit GatewayRemoteServerDll and GatewayLegacyProofServerDll metadata rather than an ambiguous GatewayServerDll. Route existing SQLite/PostgreSQL persistence, legacy guild restoration and TradeProof tests to LegacyProof. Remote fixtures use ProgressServer, Redis, ZoneManager and the remote Gateway; pass database credentials only to ProgressServer.

Implementation must preserve existing legacy fixture coverage when adding remote multi-Gateway coverage. The proposal names MultiGatewayTestCluster for remote routing, but its existing legacy cases must first be classified: an explicit fixture mode or separate remote fixture is required wherever one shared default would silently change the behavior under test. Resolve this detail before editing fixture defaults. C2 v2 Zone admission and the compiled client protocol gate remain Stage 5 prerequisites, not assumptions this stage may bypass.

Read-only inventory confirmed that the current MultiGatewayTestCluster passes PostgreSQL settings directly to Gateway, TestCluster passes a local progress database path, GatewayProgressStartupE2ETests verifies legacy SQLite failure/in-memory startup, and TradeProofE2ETests launches the existing proof mode. Preserve these cases against the explicit LegacyProof artifact. Add remote acceptance separately; a passing renamed legacy fixture is not remote evidence.

Inspect the Release publish closure, not the test project's dependencies:

- No Npgsql, Microsoft.Data.Sqlite or SQLitePCLRaw package, assembly or AssemblyRef/TypeRef in the remote output.
- No IPlayerProgressStore, PlayerProgressCoordinator, ProgressWriteQueue, SqlitePlayerProgressStore, PostgresPlayerProgressStore or LoadGuildsAtStartup in the remote output.
- No calls to old mutation writers. Database configuration names may exist solely in the startup rejection guard; do not mistake a string search for dependency/call inspection.
- LegacyProof retains database dependencies and passes legacy persistence, guild startup and TradeProof regression tests.
- Each forbidden legacy environment variable independently produces exit 78 before listen and no database connection. Remote normal admission restores canonical snapshot before success packets.

## Slice 1 completion evidence (2026-09-12)

- Added `GatewayLegacyProofServer` with independent `obj`/`bin`, linked Gateway and Shared sources, matching legacy packages, protobuf generation and catalog content. Its 67 resolved Compile full paths exactly matched `GatewayServer`; it does not copy or fork Gateway source.
- E2E now embeds explicit `GatewayRemoteServerDll` and `GatewayLegacyProofServerDll` metadata. Existing TestCluster, MultiGatewayTestCluster, gateway persistence startup and TradeProof fixtures all launch LegacyProof, preserving their SQLite/PostgreSQL/proof behavior. No remote fixture was relabeled as evidence.
- Release build and publish of LegacyProof and Release build of GatewayServer succeeded. Docker 29.6.2 E2E completed 44/44; the result is retained outside the worktree at `C:\Temp\gateway-legacy-proof-e2e\GatewayLegacyProofE2E.trx`.
- The transfer-order E2E initially exposed a channel race: movement snapshots use channel 2 Sequenced while TransferReady uses channel 1 ReliableOrdered. The test now waits for the existing zone/channel-2 inbound metric after sending the snapshot before sending Ready, preserving its control-order and dropped-snapshot assertions without adding a delay.
- Independent review approved this slice. Sol review resume/spawn was unavailable because of the thread limit, so the highest available review stage performed the fallback review; this was reported to the user. GatewayServer still retains database packages and legacy sources: remote dependency removal, startup guards, publish-closure checks and deployment changes remain later slices.

## Slice 2 completion evidence (2026-09-12)

- Moved the remaining `ProgressJobContext`, legacy write enqueue/completion, guild database refresh, pending-invite completion and rollback implementation out of `GatewayServer.cs` into the `GatewayLegacyProgressPersistence` partial.  `GatewayServer.cs` retains one common control receive, dispatch, begin, commit and abort boundary; artifact hooks select the legacy persistence implementation or the remote no-database implementation.  `QueuePendingGuildInvite` remains shared with the DB-neutral guild realtime coordination.
- The remote project excludes all legacy persistence partials and database packages.  The LegacyProof project links the same source and keeps the legacy packages.  Release build and publish succeeded for both artifacts.  The final remote publish contains no Npgsql, Microsoft.Data.Sqlite or SQLitePCLRaw assemblies; LegacyProof retains the expected database dependencies.
- The remote closure E2E inspects the actual Release publish DLL and directory.  It verifies AssemblyRef, TypeRef, MemberRef, TypeDef and MethodDef metadata, including absence of legacy store/coordinator types and `LoadGuildsAtStartup`.  It passed with the remote startup-policy suite, 7/7: `C:\Temp\gateway-artifact-separation-e2e\GatewayRemoteArtifactE2E-final2.trx`.
- Each forbidden database environment variable is checked against the artifact-policy-specific rejection reason that names that variable.  Missing, `legacy`, and `tradeproof` progress modes each assert `GatewayServer requires GATEWAY_PROGRESS_MODE=remote.` before metrics or UDP listeners bind.  These are policy-path checks, not generic compiled-gate rejection checks.
- Legacy shutdown now uses nested `finally` cleanup so write-queue and store references are cleared when either drain or dispose throws.  The direct cleanup tests passed 2/2: `C:\Temp\gateway-artifact-separation-e2e\LegacyProgressShutdownTests-final.trx`.
- With the final built DLLs and no rebuild during the run, the full E2E suite passed 51/51: `C:\Temp\gateway-artifact-separation-e2e\GatewayArtifactSeparationE2E-final2.trx`.
- The final LegacyProof persistence subset passed 41/41: `C:\Temp\gateway-artifact-separation-e2e\GatewayLegacyProofPersistenceE2E-final.trx`.  The legacy V1 executable-host test uses the explicit LegacyProof artifact; Remote executable-host tests continue to target the remote artifact.  The final GatewayServer unit suite passed 916 with one native Unity opt-in test skipped: `C:\Temp\gateway-artifact-separation-e2e\GatewayArtifactAllFinal2.trx`.

This slice remains Gate 1 evidence only.  It proves the remote artifact boundary, startup rejection policy and LegacyProof regression coverage.  Normal remote Gateway admission is not promoted by these results: the compiled client protocol gate still prevents it, and no renamed LegacyProof fixture is treated as remote-admission evidence.  Do not change the gate, environment or CLI backdoors in this slice.

## Deployment configuration

Update the production Gateway Dockerfile to publish only the remote project and remove SQLite/data-directory assumptions. Keep any LegacyProof container explicitly local/proof-only. Add ProgressServer to the production compose topology, and pass only Progress HTTP configuration, Redis routing and validator credentials to Gateway.

Remove Gateway database PVC/mounts and database environment settings from both base and multi-Gateway Kubernetes manifests. Database credentials belong only to ProgressServer. The shared-registry ZoneManager manifest must reference three distinct secret keys for ZONE_OUTBOX_LEASE_ACTIVE_SECRET, ZONE_OUTBOX_LEASE_RECOVERY_SECRET and ZONE_OUTBOX_LEASE_VALIDATOR_SECRET. Gateway receives validator authority only. Document generation and rotation without committing real values.

ProgressServer terminates TLS directly in Kestrel; this stage adds no proxy, Ingress route, or public Progress service. Its :7080 Service is ClusterIP only. The Kestrel endpoint is `https://+:7080` with externally supplied read-only `tls.crt` / `tls.key`; certificate SANs must cover `DNS:progress` and the namespace service FQDN. Gateway uses `https://progress:7080/`, mounts only the Progress CA as `SSL_CERT_FILE`, and does not replace `SSL_CERT_DIR` or bypass hostname / chain validation. Health probes intentionally use TCP 7080 because HTTP health requires the service secret; they do not demonstrate database readiness.

The manifest and compose structural checks use synthetic child-process environment values only and do not emit resolved secrets. They prove configuration placement and syntax, not a TLS connection, normal remote admission, or a running production deployment. Those require final-candidate deployment evidence.

## Order and promotion

1. Preserve the current passing legacy baseline; introduce the LegacyProof project and explicit fixture targets first.
2. Extract legacy partials/hooks with regression checks, then remove persistence sources/packages from the remote project.
3. Add remote startup guards, publish-closure checks, forbidden-env tests and remote admission/multi-Gateway evidence.
4. Update Docker/compose/Kubernetes and inspect rendered configuration for absence of Gateway database credentials.
5. Run relevant Release builds, Gateway tests, legacy proof, remote multi-Gateway, Auth admission and TradeProof tests.
6. Promote only after all Stage 5/6 acceptance is complete. The existing maintenance-stop, backup/manifest, dry-run, write fence, Importing, full comparison and Ready procedure remains authoritative. This implementation task does not authorize a public deployment or actual production cutover.

No schema change is planned. Reuse existing migration, cutover state and fence mechanisms.
