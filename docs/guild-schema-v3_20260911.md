# Guild schema version 3

Schema version 3 is an explicit, one-way upgrade from exact version 2. The migration tool keeps its existing no-argument version 1 behavior; version 3 requires `apply --to-version 3` after the existing progress cutover is Ready, Completed, batch-matched, and has no Prepared or Active placement.

The upgrade creates the canonical guild state, member, command-result, cutover-state, and import-marker tables. It creates the single `guild_cutover_state` row as exact `Pending` within the same transaction that changes the schema pin and service generation. A Ready guild cutover cannot return to an earlier state.

Guild names remain available after disbanding, so duplicate names and tombstones are retained. Guild membership limits and master succession are API responsibilities and are not enforced by this schema migration.
