# Stage 5F Step3 — Pending-death admission evidence

This slice routes a lethal player hit through the existing zone outbox reservation before the damage filter. A rejected lookup never enters the filter. A nonlethal, zeroed, or throwing filter cancels its reservation and keeps the enemy reusable only after the exact `ReservationCanceled` completion drains on the main loop.

A lethal result enters `PendingDeath`: HP and public death state remain unchanged while the AI is stopped. The exact reservation may complete death only after `DurableEnqueued`, the frozen enemy entity/generation and killer session mapping still match, and the active or retained shutdown lifecycle tuple matches. Fenced, stale, or uncertain completion leaves the entity pending and blocks reuse.

The lifecycle lookup is internal, scans the bounded registry for exactly one active session, and returns an immutable full tuple copy. Shutdown retains unique immutable snapshots only until runtime shutdown completes, so a pre-fence ticket can finish without accepting a replacement lifecycle.

The V2 requirement is derived from configured outbox mode rather than host availability. V2 failures therefore reject new damage before its filter; legacy reporting is suppressed only for deaths latched from the durable admission path. V1 keeps its existing death report path.

Direct evidence covers the four player-to-enemy callers: authoritative combat and skill rejection stop before the enemy filter, rejected projectiles continue, and a committed lethal projectile hit is consumed while pending. Counter reflection also stops at the admission boundary. A synchronous completion is covered so the pending fence is established before a completion callback may finalise it.

The real loopback uses the server-side Gateway peer, an enrolled NPC and viewer visibility pair, then observes `EntityDiedPacket`, `DespawnEntityPacket`, and `QuestKillEventPacket` before a later reliable control marker. V2 has no QuestKill before the marker; V1 has exactly one. `EnemyBase.Configure` is also covered for V1 no-admission and V2 production-factory selection.

Final focused evidence: `C:\Temp\PendingDeathAdmission.enemy-focused.20260912.xml` (31/31), `C:\Temp\PendingDeathAdmission.skill-focused.20260912.xml` (23/23), and `C:\Temp\PendingDeathAdmission.loopback-focused.20260912.xml` (11/11). Final EditMode regression: `C:\Temp\PendingDeathAdmission.full3.20260912.xml` (707 total, 705 passed, 0 failed, 2 native skips).
