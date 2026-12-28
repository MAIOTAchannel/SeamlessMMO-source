# Stage 5F E1d Unity lease/worker boundary plan

Recorded before implementation on 2026-09-12. Scope is Unity lease/local-worker boundary only; sender composition, journal codec/schema, and compiled protocol gate remain unchanged.

1. Keep `IZoneOutboxOwnershipLease.IsCurrent` as a cached local fence with no I/O. Remote leases use disposed/fenced state and monotonic `Stopwatch` deadlines.
2. Add optional authoritative refresh/capture capability returning an immutable exact lease-proof snapshot. The lease lock owns HTTP validation, cached expiry/deadline, and proof capture atomically.
3. Add Zone-mode credential-only `/internal/zone-outbox-leases/check`; it calls the existing exact store validator but neither renews TTL nor accepts the validator credential. `/validate` remains validator-only.
4. Worker renewal occurs only when proof remaining time is at most five seconds. Proof capture requires at least eleven seconds, exceeding queue+operation budget plus margin; checks never change a frozen proof expiry.
5. Main-thread admission remains cached-only. Worker I/O operations recheck optional authoritative ownership before/after durable I/O; post-flush uncertainty fails closed.
6. Add an outbox-locked runtime admission operation so reservation, byte/ticket reservation, and enqueue acceptance rollback atomically on failure.
7. Add worker oldest-pending read with authoritative pre/post check and frozen proof snapshot while retaining the fake-lease-compatible public path.

Validation completed on 2026-09-12: Unity EditMode passed 596/596 (`C:\Temp\zone-e1d-editmode-rerun.xml`), and ZoneManagerServer tests passed 46/46 (`C:\Temp\zone-e1d-zone-manager\zone-e1d-zone-manager.trx`). Sol independent review approved E1d with no blockers. The acceptance coverage includes same-tuple renewal invalidating the old proof while validating the refreshed proof, admission rollback for thrown and real worker enqueue rejection, and optional-authority pre-commit loss leaving journal bytes unchanged.
