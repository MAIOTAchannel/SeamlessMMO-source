namespace Seamless.Progress;

/// <summary>明示 migration が検査する不変の schema 定義。</summary>
internal sealed record ProgressSchemaDescriptor(
    int Version,
    string ExpectedFingerprint,
    string ExpectedObjectManifest,
    string FullSql,
    string? UpgradeFromPreviousSql);

/// <summary>明示schema migrationと隔離実証で使用するcanonical schema定義。</summary>
internal static class ProgressCanonicalSchema
{
    // Keep these V1 aliases until every existing runtime and proof caller is deliberately moved.
    internal const int Version = 1;
    internal const string ExpectedFingerprint = "c0f69ebeb9a6d008024299e96189401d68333b81c9c12e4736f9d694755f404b";
    internal const string ExpectedObjectManifest = """
        function|trade_proof\x1fensure_stack_identity_is_exclusive|
        function|trade_proof\x1flock_stack_identity|
        index|trade_proof\x1fasset_ledger_pkey|
        index|trade_proof\x1fcommand_epoch_pkey|
        index|trade_proof\x1fcommand_result_pkey|
        index|trade_proof\x1fenemy_kill_count_pkey|
        index|trade_proof\x1finventory_stack_pkey|
        index|trade_proof\x1finventory_stack_user_id_slot_no_key|
        index|trade_proof\x1fix_player_progress_outbox_delivered|
        index|trade_proof\x1fix_player_progress_outbox_pending|
        index|trade_proof\x1fix_reward_event_result_user_created|
        index|trade_proof\x1fix_trade_open_expiry|
        index|trade_proof\x1flegacy_player_import_pkey|
        index|trade_proof\x1fnormal_command_result_pkey|
        index|trade_proof\x1fone_active_zone_placement_per_user|
        index|trade_proof\x1fplayer_discovered_item_pkey|
        index|trade_proof\x1fplayer_equipment_pkey|
        index|trade_proof\x1fplayer_equipment_stack_id_key|
        index|trade_proof\x1fplayer_gather_cooldown_pkey|
        index|trade_proof\x1fplayer_learned_skill_pkey|
        index|trade_proof\x1fplayer_progress_outbox_event_sequence_key|
        index|trade_proof\x1fplayer_progress_outbox_pkey|
        index|trade_proof\x1fplayer_progress_outbox_user_id_progress_revision_key|
        index|trade_proof\x1fplayer_quest_objective_pkey|
        index|trade_proof\x1fplayer_quest_pkey|
        index|trade_proof\x1fplayer_quest_summary_pkey|
        index|trade_proof\x1fplayer_root_pkey|
        index|trade_proof\x1fplayer_skill_loadout_pkey|
        index|trade_proof\x1fplayer_status_pkey|
        index|trade_proof\x1fplayer_zone_placement_pkey|
        index|trade_proof\x1fprogress_cutover_operation_pkey|
        index|trade_proof\x1fprogress_cutover_state_pkey|
        index|trade_proof\x1fprogress_outbox_event_sequence_key|
        index|trade_proof\x1fprogress_outbox_pkey|
        index|trade_proof\x1fprogress_outbox_trade_id_recipient_user_id_trade_revision_e_key|
        index|trade_proof\x1fprogress_schema_state_pkey|
        index|trade_proof\x1freward_event_result_pkey|
        index|trade_proof\x1fservice_state_pkey|
        index|trade_proof\x1fsession_registration_pkey|
        index|trade_proof\x1ftrade_offer_pkey|
        index|trade_proof\x1ftrade_offer_trade_id_side_source_stack_id_key|
        index|trade_proof\x1ftrade_pkey|
        index|trade_proof\x1ftrade_result_pkey|
        index|trade_proof\x1fux_progress_outbox_event_sequence|
        index|trade_proof\x1fux_reward_event_result_placement_sequence|
        index|trade_proof\x1fwallet_pkey|
        sequence|trade_proof\x1fplayer_progress_outbox_event_sequence_seq|
        sequence|trade_proof\x1fprogress_outbox_event_sequence_seq|
        table constraint|trade_proof\x1fasset_ledger\x1fasset_ledger_pkey|
        table constraint|trade_proof\x1fasset_ledger\x1fasset_ledger_trade_id_fkey|
        table constraint|trade_proof\x1fcommand_epoch\x1fcommand_epoch_epoch_check|
        table constraint|trade_proof\x1fcommand_epoch\x1fcommand_epoch_last_sequence_check|
        table constraint|trade_proof\x1fcommand_epoch\x1fcommand_epoch_pkey|
        table constraint|trade_proof\x1fcommand_epoch\x1fcommand_epoch_user_id_fkey|
        table constraint|trade_proof\x1fcommand_result\x1fcommand_result_pkey|
        table constraint|trade_proof\x1fcommand_result\x1fcommand_result_sequence_check|
        table constraint|trade_proof\x1fcommand_result\x1fcommand_result_user_id_epoch_fkey|
        table constraint|trade_proof\x1fenemy_kill_count\x1fenemy_kill_count_kill_count_check|
        table constraint|trade_proof\x1fenemy_kill_count\x1fenemy_kill_count_pkey|
        table constraint|trade_proof\x1fenemy_kill_count\x1fenemy_kill_count_user_id_fkey|
        table constraint|trade_proof\x1finventory_stack\x1fensure_inventory_stack_identity_is_exclusive|
        table constraint|trade_proof\x1finventory_stack\x1finventory_stack_pkey|
        table constraint|trade_proof\x1finventory_stack\x1finventory_stack_quantity_check|
        table constraint|trade_proof\x1finventory_stack\x1finventory_stack_slot_no_check|
        table constraint|trade_proof\x1finventory_stack\x1finventory_stack_user_id_fkey|
        table constraint|trade_proof\x1finventory_stack\x1finventory_stack_user_id_slot_no_key|
        table constraint|trade_proof\x1flegacy_player_import\x1flegacy_player_import_check|
        table constraint|trade_proof\x1flegacy_player_import\x1flegacy_player_import_pkey|
        table constraint|trade_proof\x1flegacy_player_import\x1flegacy_player_import_source_identity_sha256_check|
        table constraint|trade_proof\x1flegacy_player_import\x1flegacy_player_import_source_payload_sha256_check|
        table constraint|trade_proof\x1flegacy_player_import\x1flegacy_player_import_source_revision_check|
        table constraint|trade_proof\x1flegacy_player_import\x1flegacy_player_import_user_id_fkey|
        table constraint|trade_proof\x1fnormal_command_result\x1fnormal_command_result_pkey|
        table constraint|trade_proof\x1fnormal_command_result\x1fnormal_command_result_sequence_check|
        table constraint|trade_proof\x1fnormal_command_result\x1fnormal_command_result_user_id_epoch_fkey|
        table constraint|trade_proof\x1fplayer_discovered_item\x1fplayer_discovered_item_pkey|
        table constraint|trade_proof\x1fplayer_discovered_item\x1fplayer_discovered_item_user_id_fkey|
        table constraint|trade_proof\x1fplayer_equipment\x1fensure_equipment_stack_identity_is_exclusive|
        table constraint|trade_proof\x1fplayer_equipment\x1fplayer_equipment_equipment_slot_check|
        table constraint|trade_proof\x1fplayer_equipment\x1fplayer_equipment_pkey|
        table constraint|trade_proof\x1fplayer_equipment\x1fplayer_equipment_stack_id_key|
        table constraint|trade_proof\x1fplayer_equipment\x1fplayer_equipment_user_id_fkey|
        table constraint|trade_proof\x1fplayer_gather_cooldown\x1fplayer_gather_cooldown_pkey|
        table constraint|trade_proof\x1fplayer_gather_cooldown\x1fplayer_gather_cooldown_user_id_fkey|
        table constraint|trade_proof\x1fplayer_learned_skill\x1fplayer_learned_skill_pkey|
        table constraint|trade_proof\x1fplayer_learned_skill\x1fplayer_learned_skill_user_id_fkey|
        table constraint|trade_proof\x1fplayer_progress_outbox\x1fplayer_progress_outbox_event_kind_check|
        table constraint|trade_proof\x1fplayer_progress_outbox\x1fplayer_progress_outbox_event_sequence_key|
        table constraint|trade_proof\x1fplayer_progress_outbox\x1fplayer_progress_outbox_pkey|
        table constraint|trade_proof\x1fplayer_progress_outbox\x1fplayer_progress_outbox_progress_revision_check|
        table constraint|trade_proof\x1fplayer_progress_outbox\x1fplayer_progress_outbox_user_id_fkey|
        table constraint|trade_proof\x1fplayer_progress_outbox\x1fplayer_progress_outbox_user_id_progress_revision_key|
        table constraint|trade_proof\x1fplayer_quest\x1fplayer_quest_pkey|
        table constraint|trade_proof\x1fplayer_quest\x1fplayer_quest_user_id_fkey|
        table constraint|trade_proof\x1fplayer_quest_objective\x1fplayer_quest_objective_objective_count_check|
        table constraint|trade_proof\x1fplayer_quest_objective\x1fplayer_quest_objective_pkey|
        table constraint|trade_proof\x1fplayer_quest_objective\x1fplayer_quest_objective_user_id_quest_id_fkey|
        table constraint|trade_proof\x1fplayer_quest_summary\x1fplayer_quest_summary_claimed_experience_check|
        table constraint|trade_proof\x1fplayer_quest_summary\x1fplayer_quest_summary_pkey|
        table constraint|trade_proof\x1fplayer_quest_summary\x1fplayer_quest_summary_user_id_fkey|
        table constraint|trade_proof\x1fplayer_root\x1ffk_player_active_trade|
        table constraint|trade_proof\x1fplayer_root\x1ffk_player_current_command_epoch|
        table constraint|trade_proof\x1fplayer_root\x1fplayer_root_last_issued_command_epoch_check|
        table constraint|trade_proof\x1fplayer_root\x1fplayer_root_pkey|
        table constraint|trade_proof\x1fplayer_root\x1fplayer_root_progress_revision_check|
        table constraint|trade_proof\x1fplayer_root\x1fplayer_root_session_epoch_check|
        table constraint|trade_proof\x1fplayer_skill_loadout\x1fplayer_skill_loadout_pkey|
        table constraint|trade_proof\x1fplayer_skill_loadout\x1fplayer_skill_loadout_slot_no_check|
        table constraint|trade_proof\x1fplayer_skill_loadout\x1fplayer_skill_loadout_user_id_fkey|
        table constraint|trade_proof\x1fplayer_status\x1fplayer_status_character_class_check|
        table constraint|trade_proof\x1fplayer_status\x1fplayer_status_experience_check|
        table constraint|trade_proof\x1fplayer_status\x1fplayer_status_level_check|
        table constraint|trade_proof\x1fplayer_status\x1fplayer_status_pkey|
        table constraint|trade_proof\x1fplayer_status\x1fplayer_status_unspent_skill_points_check|
        table constraint|trade_proof\x1fplayer_status\x1fplayer_status_user_id_fkey|
        table constraint|trade_proof\x1fplayer_zone_placement\x1fck_player_zone_placement_closed_final_sequence|
        table constraint|trade_proof\x1fplayer_zone_placement\x1fck_player_zone_placement_positive_session_epoch|
        table constraint|trade_proof\x1fplayer_zone_placement\x1fplayer_zone_placement_check|
        table constraint|trade_proof\x1fplayer_zone_placement\x1fplayer_zone_placement_final_event_sequence_check|
        table constraint|trade_proof\x1fplayer_zone_placement\x1fplayer_zone_placement_pkey|
        table constraint|trade_proof\x1fplayer_zone_placement\x1fplayer_zone_placement_session_epoch_check|
        table constraint|trade_proof\x1fplayer_zone_placement\x1fplayer_zone_placement_state_check|
        table constraint|trade_proof\x1fplayer_zone_placement\x1fplayer_zone_placement_user_id_fkey|
        table constraint|trade_proof\x1fprogress_cutover_operation\x1fprogress_cutover_operation_batch_manifest_sha256_check|
        table constraint|trade_proof\x1fprogress_cutover_operation\x1fprogress_cutover_operation_cutover_plan_sha256_check|
        table constraint|trade_proof\x1fprogress_cutover_operation\x1fprogress_cutover_operation_id_check|
        table constraint|trade_proof\x1fprogress_cutover_operation\x1fprogress_cutover_operation_phase_check|
        table constraint|trade_proof\x1fprogress_cutover_operation\x1fprogress_cutover_operation_pkey|
        table constraint|trade_proof\x1fprogress_cutover_operation\x1fprogress_cutover_operation_target_identity_sha256_check|
        table constraint|trade_proof\x1fprogress_cutover_state\x1fprogress_cutover_state_check|
        table constraint|trade_proof\x1fprogress_cutover_state\x1fprogress_cutover_state_id_check|
        table constraint|trade_proof\x1fprogress_cutover_state\x1fprogress_cutover_state_pkey|
        table constraint|trade_proof\x1fprogress_cutover_state\x1fprogress_cutover_state_state_check|
        table constraint|trade_proof\x1fprogress_outbox\x1fprogress_outbox_event_sequence_key|
        table constraint|trade_proof\x1fprogress_outbox\x1fprogress_outbox_pkey|
        table constraint|trade_proof\x1fprogress_outbox\x1fprogress_outbox_trade_id_fkey|
        table constraint|trade_proof\x1fprogress_outbox\x1fprogress_outbox_trade_id_recipient_user_id_trade_revision_e_key|
        table constraint|trade_proof\x1fprogress_schema_state\x1fprogress_schema_state_id_check|
        table constraint|trade_proof\x1fprogress_schema_state\x1fprogress_schema_state_pkey|
        table constraint|trade_proof\x1fprogress_schema_state\x1fprogress_schema_state_postgres_major_check|
        table constraint|trade_proof\x1fprogress_schema_state\x1fprogress_schema_state_schema_fingerprint_check|
        table constraint|trade_proof\x1fprogress_schema_state\x1fprogress_schema_state_schema_version_check|
        table constraint|trade_proof\x1freward_event_result\x1fck_reward_event_result_placement_sequence_pair|
        table constraint|trade_proof\x1freward_event_result\x1fck_reward_event_result_positive_event_sequence|
        table constraint|trade_proof\x1freward_event_result\x1fck_reward_event_result_typed_replay|
        table constraint|trade_proof\x1freward_event_result\x1freward_event_result_pkey|
        table constraint|trade_proof\x1freward_event_result\x1freward_event_result_user_id_fkey|
        table constraint|trade_proof\x1fservice_state\x1fservice_state_generation_check|
        table constraint|trade_proof\x1fservice_state\x1fservice_state_id_check|
        table constraint|trade_proof\x1fservice_state\x1fservice_state_pkey|
        table constraint|trade_proof\x1fsession_registration\x1fsession_registration_pkey|
        table constraint|trade_proof\x1fsession_registration\x1fsession_registration_user_id_fkey|
        table constraint|trade_proof\x1ftrade\x1ftrade_check|
        table constraint|trade_proof\x1ftrade\x1ftrade_gold_a_check|
        table constraint|trade_proof\x1ftrade\x1ftrade_gold_b_check|
        table constraint|trade_proof\x1ftrade\x1ftrade_offer_version_check|
        table constraint|trade_proof\x1ftrade\x1ftrade_pkey|
        table constraint|trade_proof\x1ftrade\x1ftrade_state_check|
        table constraint|trade_proof\x1ftrade\x1ftrade_trade_revision_check|
        table constraint|trade_proof\x1ftrade\x1ftrade_user_a_fkey|
        table constraint|trade_proof\x1ftrade\x1ftrade_user_b_fkey|
        table constraint|trade_proof\x1ftrade_offer\x1ftrade_offer_line_no_check|
        table constraint|trade_proof\x1ftrade_offer\x1ftrade_offer_pkey|
        table constraint|trade_proof\x1ftrade_offer\x1ftrade_offer_quantity_check|
        table constraint|trade_proof\x1ftrade_offer\x1ftrade_offer_side_check|
        table constraint|trade_proof\x1ftrade_offer\x1ftrade_offer_trade_id_fkey|
        table constraint|trade_proof\x1ftrade_offer\x1ftrade_offer_trade_id_side_source_stack_id_key|
        table constraint|trade_proof\x1ftrade_result\x1ftrade_result_pkey|
        table constraint|trade_proof\x1ftrade_result\x1ftrade_result_trade_id_fkey|
        table constraint|trade_proof\x1fwallet\x1fwallet_balance_check|
        table constraint|trade_proof\x1fwallet\x1fwallet_pkey|
        table constraint|trade_proof\x1fwallet\x1fwallet_user_id_fkey|
        table|trade_proof\x1fasset_ledger|
        table|trade_proof\x1fcommand_epoch|
        table|trade_proof\x1fcommand_result|
        table|trade_proof\x1fenemy_kill_count|
        table|trade_proof\x1finventory_stack|
        table|trade_proof\x1flegacy_player_import|
        table|trade_proof\x1fnormal_command_result|
        table|trade_proof\x1fplayer_discovered_item|
        table|trade_proof\x1fplayer_equipment|
        table|trade_proof\x1fplayer_gather_cooldown|
        table|trade_proof\x1fplayer_learned_skill|
        table|trade_proof\x1fplayer_progress_outbox|
        table|trade_proof\x1fplayer_quest_objective|
        table|trade_proof\x1fplayer_quest_summary|
        table|trade_proof\x1fplayer_quest|
        table|trade_proof\x1fplayer_root|
        table|trade_proof\x1fplayer_skill_loadout|
        table|trade_proof\x1fplayer_status|
        table|trade_proof\x1fplayer_zone_placement|
        table|trade_proof\x1fprogress_cutover_operation|
        table|trade_proof\x1fprogress_cutover_state|
        table|trade_proof\x1fprogress_outbox|
        table|trade_proof\x1fprogress_schema_state|
        table|trade_proof\x1freward_event_result|
        table|trade_proof\x1fservice_state|
        table|trade_proof\x1fsession_registration|
        table|trade_proof\x1ftrade_offer|
        table|trade_proof\x1ftrade_result|
        table|trade_proof\x1ftrade|
        table|trade_proof\x1fwallet|
        trigger|trade_proof\x1finventory_stack\x1fensure_inventory_stack_identity_is_exclusive|
        trigger|trade_proof\x1finventory_stack\x1flock_inventory_stack_identity|
        trigger|trade_proof\x1fplayer_equipment\x1fensure_equipment_stack_identity_is_exclusive|
        trigger|trade_proof\x1fplayer_equipment\x1flock_equipment_stack_identity|
        type|trade_proof.asset_ledger[]|
        type|trade_proof.asset_ledger|
        type|trade_proof.command_epoch[]|
        type|trade_proof.command_epoch|
        type|trade_proof.command_result[]|
        type|trade_proof.command_result|
        type|trade_proof.enemy_kill_count[]|
        type|trade_proof.enemy_kill_count|
        type|trade_proof.inventory_stack[]|
        type|trade_proof.inventory_stack|
        type|trade_proof.legacy_player_import[]|
        type|trade_proof.legacy_player_import|
        type|trade_proof.normal_command_result[]|
        type|trade_proof.normal_command_result|
        type|trade_proof.player_discovered_item[]|
        type|trade_proof.player_discovered_item|
        type|trade_proof.player_equipment[]|
        type|trade_proof.player_equipment|
        type|trade_proof.player_gather_cooldown[]|
        type|trade_proof.player_gather_cooldown|
        type|trade_proof.player_learned_skill[]|
        type|trade_proof.player_learned_skill|
        type|trade_proof.player_progress_outbox[]|
        type|trade_proof.player_progress_outbox|
        type|trade_proof.player_quest[]|
        type|trade_proof.player_quest_objective[]|
        type|trade_proof.player_quest_objective|
        type|trade_proof.player_quest_summary[]|
        type|trade_proof.player_quest_summary|
        type|trade_proof.player_quest|
        type|trade_proof.player_root[]|
        type|trade_proof.player_root|
        type|trade_proof.player_skill_loadout[]|
        type|trade_proof.player_skill_loadout|
        type|trade_proof.player_status[]|
        type|trade_proof.player_status|
        type|trade_proof.player_zone_placement[]|
        type|trade_proof.player_zone_placement|
        type|trade_proof.progress_cutover_operation[]|
        type|trade_proof.progress_cutover_operation|
        type|trade_proof.progress_cutover_state[]|
        type|trade_proof.progress_cutover_state|
        type|trade_proof.progress_outbox[]|
        type|trade_proof.progress_outbox|
        type|trade_proof.progress_schema_state[]|
        type|trade_proof.progress_schema_state|
        type|trade_proof.reward_event_result[]|
        type|trade_proof.reward_event_result|
        type|trade_proof.service_state[]|
        type|trade_proof.service_state|
        type|trade_proof.session_registration[]|
        type|trade_proof.session_registration|
        type|trade_proof.trade[]|
        type|trade_proof.trade_offer[]|
        type|trade_proof.trade_offer|
        type|trade_proof.trade_result[]|
        type|trade_proof.trade_result|
        type|trade_proof.trade|
        type|trade_proof.wallet[]|
        type|trade_proof.wallet|
        """;
    internal static string Sql => NormalizeDdlForExecution(BaseSqlRaw + ProgressCutoverSchema.Sql + """
        CREATE TABLE trade_proof.progress_schema_state (
          id smallint PRIMARY KEY CHECK(id=1),
          schema_version integer NOT NULL CHECK(schema_version > 0),
          schema_fingerprint text NOT NULL CHECK(schema_fingerprint ~ '^[0-9a-f]{64}$'),
          postgres_major integer NOT NULL CHECK(postgres_major=16),
          applied_at timestamptz NOT NULL DEFAULT clock_timestamp());
        """);
    internal static readonly ProgressSchemaDescriptor V1 = new(
        Version,
        ExpectedFingerprint,
        ExpectedObjectManifest,
        Sql,
        UpgradeFromPreviousSql: null);

    // The V2 expectations are generated from a fresh PostgreSQL 16 database after the additive DDL below.
    // The manifest composes the frozen V1 entries with this fixed additive object set; the catalog pin remains fixed.
    internal const string V2ExpectedFingerprint = "dcc1bdfb7a4a02961c6b7a9f17a3e9bc5950b143ad9e95de6dbf3b5d4cf0f0d6";
    internal static readonly string V2ExpectedObjectManifest = BuildV2ObjectManifest();
    internal static readonly string V2UpgradeFromV1Sql = NormalizeDdlForExecution("""
        ALTER TABLE trade_proof.session_registration
          ADD COLUMN auth_session_id uuid NULL;
        ALTER TABLE trade_proof.session_registration
          ADD CONSTRAINT ck_session_registration_auth_session_id CHECK (
            auth_session_id IS NULL OR (
              auth_session_id <> '00000000-0000-0000-0000-000000000000'::uuid AND
              session_id = ('auth-v3:' || auth_session_id::text)));
        ALTER TABLE trade_proof.session_registration
          ADD CONSTRAINT ck_session_registration_positive_session_epoch CHECK (session_epoch > 0);
        ALTER TABLE trade_proof.session_registration
          ADD CONSTRAINT uq_session_registration_user_auth_session UNIQUE (user_id, auth_session_id);
        ALTER TABLE trade_proof.session_registration
          ADD CONSTRAINT uq_session_registration_user_session_epoch UNIQUE (user_id, session_epoch);
        ALTER TABLE trade_proof.session_registration
          ADD CONSTRAINT uq_session_registration_user_auth_session_epoch UNIQUE (user_id, auth_session_id, session_epoch);

        CREATE TABLE trade_proof.player_progress_consumer (
          user_id text PRIMARY KEY REFERENCES trade_proof.player_root(user_id),
          session_epoch bigint NOT NULL CHECK (session_epoch > 0),
          auth_session_id uuid NOT NULL CHECK (auth_session_id <> '00000000-0000-0000-0000-000000000000'::uuid),
          consumer_epoch bigint NOT NULL CHECK (consumer_epoch > 0),
          consumer_claim_id uuid NOT NULL CHECK (consumer_claim_id <> '00000000-0000-0000-0000-000000000000'::uuid),
          gateway_instance_id text NOT NULL CHECK (
            char_length(gateway_instance_id) BETWEEN 1 AND 128 AND octet_length(gateway_instance_id) <= 512),
          routing_owner_fencing_token bigint NOT NULL CHECK (routing_owner_fencing_token > 0),
          claimed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          CONSTRAINT fk_player_progress_consumer_registration FOREIGN KEY (user_id, auth_session_id, session_epoch)
            REFERENCES trade_proof.session_registration(user_id, auth_session_id, session_epoch));

        ALTER TABLE trade_proof.player_zone_placement
          ADD COLUMN close_reason text NULL;
        UPDATE trade_proof.player_zone_placement
          SET close_reason = 'Sealed'
          WHERE state = 'Closed';
        ALTER TABLE trade_proof.player_zone_placement
          DROP CONSTRAINT player_zone_placement_check,
          DROP CONSTRAINT ck_player_zone_placement_closed_final_sequence;
        ALTER TABLE trade_proof.player_zone_placement
          ADD CONSTRAINT ck_player_zone_placement_closed_final_sequence_and_reason CHECK (
            (state IN ('Prepared','Active') AND final_event_sequence IS NULL AND close_reason IS NULL) OR
            (state = 'Closed' AND (
              (close_reason = 'Sealed' AND final_event_sequence >= 0) OR
              (close_reason = 'PreparedCanceled' AND final_event_sequence = 0))));
        """);
    internal static readonly ProgressSchemaDescriptor V2 = new(
        2,
        V2ExpectedFingerprint,
        V2ExpectedObjectManifest,
        Sql + V2UpgradeFromV1Sql,
        V2UpgradeFromV1Sql);

    // V3 is deliberately an explicit V2-only upgrade. Its full descriptor is used by
    // schema fixtures; the operational migration tool never creates an empty V3 target.
    internal const string V3ExpectedFingerprint = "ddae988c394f39ada7d369948d833280d110e768c59aeb3d94c08e81c0f51c6f";
    internal static readonly string V3ExpectedObjectManifest = BuildV3ObjectManifest();
    internal static readonly string V3UpgradeFromV2Sql = NormalizeDdlForExecution("""
        CREATE TABLE trade_proof.guild_state (
          guild_id text PRIMARY KEY CHECK (
            char_length(guild_id) BETWEEN 1 AND 128 AND octet_length(guild_id) <= 512 AND btrim(guild_id) = guild_id),
          state text NOT NULL CHECK (state IN ('Active','Disbanded')),
          name text NOT NULL CHECK (char_length(name) BETWEEN 1 AND 24 AND btrim(name) = name),
          master_user_id text NULL CHECK (
            master_user_id IS NULL OR (char_length(master_user_id) BETWEEN 1 AND 128 AND octet_length(master_user_id) <= 512 AND btrim(master_user_id) = master_user_id)),
          revision bigint NOT NULL CHECK (revision > 0),
          next_join_order bigint NOT NULL CHECK (next_join_order > 0),
          created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          CONSTRAINT ck_guild_state_master_by_state CHECK (
            (state = 'Active' AND master_user_id IS NOT NULL) OR
            (state = 'Disbanded' AND master_user_id IS NULL)),
          CONSTRAINT uq_guild_state_guild_master UNIQUE (guild_id, master_user_id));

        CREATE TABLE trade_proof.guild_member (
          user_id text PRIMARY KEY CHECK (
            char_length(user_id) BETWEEN 1 AND 128 AND octet_length(user_id) <= 512 AND btrim(user_id) = user_id),
          guild_id text NOT NULL REFERENCES trade_proof.guild_state(guild_id),
          join_order bigint NOT NULL CHECK (join_order > 0),
          joined_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          CONSTRAINT uq_guild_member_guild_user UNIQUE (guild_id, user_id),
          CONSTRAINT uq_guild_member_guild_join_order UNIQUE (guild_id, join_order));
        ALTER TABLE trade_proof.guild_state
          ADD CONSTRAINT fk_guild_state_master_member FOREIGN KEY (guild_id, master_user_id)
          REFERENCES trade_proof.guild_member(guild_id, user_id) DEFERRABLE INITIALLY DEFERRED;

        CREATE TABLE trade_proof.guild_command_result (
          actor_user_id text NOT NULL CHECK (
            char_length(actor_user_id) BETWEEN 1 AND 128 AND octet_length(actor_user_id) <= 512 AND btrim(actor_user_id) = actor_user_id),
          session_epoch bigint NOT NULL CHECK (session_epoch > 0),
          operation_id uuid NOT NULL CHECK (operation_id <> '00000000-0000-0000-0000-000000000000'::uuid),
          request_sha256 bytea NOT NULL CHECK (octet_length(request_sha256) = 32),
          operation text NOT NULL CHECK (char_length(operation) BETWEEN 1 AND 128 AND octet_length(operation) <= 512 AND btrim(operation) = operation),
          outcome text NOT NULL CHECK (char_length(outcome) BETWEEN 1 AND 128 AND octet_length(outcome) <= 512 AND btrim(outcome) = outcome),
          payload jsonb NOT NULL CHECK (jsonb_typeof(payload) = 'object'),
          created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          PRIMARY KEY (actor_user_id, session_epoch, operation_id));

        CREATE TABLE trade_proof.guild_cutover_state (
          id smallint PRIMARY KEY CHECK (id = 1),
          state text NOT NULL CHECK (state IN ('Pending','Importing','Ready')),
          operation_id uuid NULL CHECK (operation_id IS NULL OR operation_id <> '00000000-0000-0000-0000-000000000000'::uuid),
          source_manifest_sha256 text NULL CHECK (source_manifest_sha256 ~ '^[0-9a-f]{64}$'),
          batch_manifest_sha256 text NULL CHECK (batch_manifest_sha256 ~ '^[0-9a-f]{64}$'),
          started_at timestamptz NULL,
          ready_at timestamptz NULL,
          updated_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          CONSTRAINT ck_guild_cutover_state_shape CHECK (
            (state = 'Pending' AND operation_id IS NULL AND source_manifest_sha256 IS NULL AND batch_manifest_sha256 IS NULL AND started_at IS NULL AND ready_at IS NULL) OR
            (state = 'Importing' AND operation_id IS NOT NULL AND source_manifest_sha256 IS NOT NULL AND batch_manifest_sha256 IS NOT NULL AND started_at IS NOT NULL AND ready_at IS NULL) OR
            (state = 'Ready' AND operation_id IS NOT NULL AND source_manifest_sha256 IS NOT NULL AND batch_manifest_sha256 IS NOT NULL AND started_at IS NOT NULL AND ready_at IS NOT NULL)));
        CREATE OR REPLACE FUNCTION trade_proof.prevent_guild_cutover_reopen() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog AS $$
        BEGIN
          IF OLD.state = 'Ready' THEN
            IF TG_OP = 'DELETE' OR NEW.state <> 'Ready' THEN
              RAISE EXCEPTION 'Guild cutover Ready is irreversible.' USING ERRCODE = '23514';
            END IF;
          END IF;
          IF TG_OP = 'DELETE' THEN RETURN OLD; END IF;
          RETURN NEW;
        END $$;
        CREATE TRIGGER guild_cutover_ready_is_irreversible
          BEFORE UPDATE OR DELETE ON trade_proof.guild_cutover_state
          FOR EACH ROW EXECUTE FUNCTION trade_proof.prevent_guild_cutover_reopen();

        CREATE TABLE trade_proof.guild_import_marker (
          guild_id text PRIMARY KEY CHECK (
            char_length(guild_id) BETWEEN 1 AND 128 AND octet_length(guild_id) <= 512 AND btrim(guild_id) = guild_id),
          source_logical_id text NOT NULL CHECK (
            char_length(source_logical_id) BETWEEN 1 AND 128 AND octet_length(source_logical_id) <= 512 AND btrim(source_logical_id) = source_logical_id),
          source_identity_sha256 text NOT NULL CHECK (source_identity_sha256 ~ '^[0-9a-f]{64}$'),
          source_revision bigint NOT NULL CHECK (source_revision >= 0),
          payload_sha256 text NOT NULL CHECK (payload_sha256 ~ '^[0-9a-f]{64}$'),
          canonical_revision bigint NOT NULL CHECK (canonical_revision > 0),
          imported_at timestamptz NOT NULL DEFAULT clock_timestamp());
        """);
    internal static readonly ProgressSchemaDescriptor V3 = new(
        3,
        V3ExpectedFingerprint,
        V3ExpectedObjectManifest,
        Sql + V2UpgradeFromV1Sql + V3UpgradeFromV2Sql,
        V3UpgradeFromV2Sql);

    // V4 adds the authoritative, historical proof of a successful placement Switch.
    internal const string V4ExpectedFingerprint = "27b638f4424e34fa7300ce2c94ec5d122bfa4cae91426d342d129db9914b5e70";
    internal static readonly string V4ExpectedObjectManifest = BuildV4ObjectManifest();
    internal static readonly string V4UpgradeFromV3Sql = NormalizeDdlForExecution("""
        CREATE TABLE trade_proof.player_zone_switch_result (
          user_id text NOT NULL,
          transfer_id uuid NOT NULL,
          handoff_id uuid NOT NULL,
          input_hash text NOT NULL,
          handoff_payload_hash text NOT NULL,
          source_placement_id uuid NOT NULL,
          source_session_epoch bigint NOT NULL,
          source_zone_id text NOT NULL,
          source_zone_name text NOT NULL,
          destination_placement_id uuid NOT NULL,
          destination_session_epoch bigint NOT NULL,
          destination_zone_id text NOT NULL,
          destination_zone_name text NOT NULL,
          final_event_sequence bigint NOT NULL,
          outcome text NOT NULL,
          created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          CONSTRAINT player_zone_switch_result_pkey PRIMARY KEY(user_id,transfer_id),
          CONSTRAINT fk_player_zone_switch_result_user FOREIGN KEY(user_id) REFERENCES trade_proof.player_root(user_id),
          CONSTRAINT ck_player_zone_switch_result_transfer_id CHECK(transfer_id <> '00000000-0000-0000-0000-000000000000'::uuid),
          CONSTRAINT ck_player_zone_switch_result_handoff_id CHECK(handoff_id <> '00000000-0000-0000-0000-000000000000'::uuid),
          CONSTRAINT ck_player_zone_switch_result_input_hash CHECK(input_hash ~ '^[0-9a-f]{64}$'),
          CONSTRAINT ck_player_zone_switch_result_payload_hash CHECK(handoff_payload_hash ~ '^[0-9a-f]{64}$'),
          CONSTRAINT ck_player_zone_switch_result_source_placement CHECK(source_placement_id <> '00000000-0000-0000-0000-000000000000'::uuid),
          CONSTRAINT ck_player_zone_switch_result_destination_placement CHECK(destination_placement_id <> '00000000-0000-0000-0000-000000000000'::uuid),
          CONSTRAINT ck_player_zone_switch_result_distinct_placements CHECK(source_placement_id <> destination_placement_id),
          CONSTRAINT ck_player_zone_switch_result_source_session CHECK(source_session_epoch > 0),
          CONSTRAINT ck_player_zone_switch_result_destination_session CHECK(destination_session_epoch > 0),
          CONSTRAINT ck_player_zone_switch_result_source_zone CHECK(octet_length(source_zone_id) BETWEEN 1 AND 128 AND char_length(btrim(source_zone_id)) > 0 AND octet_length(source_zone_name) BETWEEN 1 AND 128 AND char_length(btrim(source_zone_name)) > 0),
          CONSTRAINT ck_player_zone_switch_result_destination_zone CHECK(octet_length(destination_zone_id) BETWEEN 1 AND 128 AND char_length(btrim(destination_zone_id)) > 0 AND octet_length(destination_zone_name) BETWEEN 1 AND 128 AND char_length(btrim(destination_zone_name)) > 0),
          CONSTRAINT ck_player_zone_switch_result_final_sequence CHECK(final_event_sequence >= 0),
          CONSTRAINT ck_player_zone_switch_result_outcome CHECK(outcome = 'Ok'));
        """);
    internal static readonly ProgressSchemaDescriptor V4 = new(
        4,
        V4ExpectedFingerprint,
        V4ExpectedObjectManifest,
        Sql + V2UpgradeFromV1Sql + V3UpgradeFromV2Sql + V4UpgradeFromV3Sql,
        V4UpgradeFromV3Sql);

    // V5 reserves the durable recovery ledger and preserves consumer epochs after a consumer is removed.
    internal const string V5ExpectedFingerprint = "7e339779ba7730126d03a75ff70edce854f66143c0858ec9ce2e1f4e871bfbdf";
    internal static readonly string V5ExpectedObjectManifest = BuildV5ObjectManifest();
    internal static readonly string V5UpgradeFromV4Sql = NormalizeDdlForExecution("""
        CREATE TABLE trade_proof.player_progress_consumer_epoch (
          user_id text PRIMARY KEY REFERENCES trade_proof.player_root(user_id),
          last_consumer_epoch bigint NOT NULL CHECK (last_consumer_epoch >= 0),
          updated_at timestamptz NOT NULL DEFAULT clock_timestamp());
        INSERT INTO trade_proof.player_progress_consumer_epoch(user_id,last_consumer_epoch)
          SELECT user_id,consumer_epoch FROM trade_proof.player_progress_consumer
          ON CONFLICT(user_id) DO UPDATE SET
            last_consumer_epoch=GREATEST(trade_proof.player_progress_consumer_epoch.last_consumer_epoch,EXCLUDED.last_consumer_epoch),
            updated_at=clock_timestamp()
          WHERE trade_proof.player_progress_consumer_epoch.last_consumer_epoch < EXCLUDED.last_consumer_epoch;

        CREATE TABLE trade_proof.player_lifecycle_recovery_claim (
          user_id text PRIMARY KEY REFERENCES trade_proof.player_root(user_id),
          recovery_id uuid NOT NULL CHECK (recovery_id <> '00000000-0000-0000-0000-000000000000'::uuid),
          original_authority_key text NOT NULL CHECK (char_length(original_authority_key) BETWEEN 1 AND 256 AND octet_length(original_authority_key) <= 1024 AND btrim(original_authority_key)=original_authority_key),
          original_authority_sha256 text NOT NULL CHECK (original_authority_sha256 ~ '^[0-9a-f]{64}$'),
          original_auth_session_id uuid NOT NULL CHECK (original_auth_session_id <> '00000000-0000-0000-0000-000000000000'::uuid),
          original_session_epoch bigint NOT NULL CHECK (original_session_epoch > 0),
          original_consumer_epoch bigint NOT NULL CHECK (original_consumer_epoch > 0),
          original_placement_id uuid NOT NULL CHECK (original_placement_id <> '00000000-0000-0000-0000-000000000000'::uuid),
          original_zone_id text NOT NULL CHECK (octet_length(original_zone_id) BETWEEN 1 AND 128 AND char_length(btrim(original_zone_id)) > 0),
          original_zone_name text NOT NULL CHECK (octet_length(original_zone_name) BETWEEN 1 AND 128 AND char_length(btrim(original_zone_name)) > 0),
          recovery_epoch bigint NOT NULL CHECK (recovery_epoch > 0),
          gateway_instance_id text NOT NULL CHECK (char_length(gateway_instance_id) BETWEEN 1 AND 128 AND octet_length(gateway_instance_id) <= 512 AND char_length(btrim(gateway_instance_id)) > 0),
          routing_owner_fencing_token bigint NOT NULL CHECK (routing_owner_fencing_token > 0),
          sidecar_generation bigint NOT NULL CHECK (sidecar_generation > 0),
          sidecar_sha256 text NOT NULL CHECK (sidecar_sha256 ~ '^[0-9a-f]{64}$'),
          main_phase text NOT NULL CHECK (main_phase IN ('ReadyAuthorized','CommitIntent','Active','DrainIntent','Draining','DrainReady','LifecycleIntent','LifecycleRecorded','RetirementAccepted','ReceiptReady','Confirmed')),
          permit_phase text NOT NULL CHECK (permit_phase IN ('None','GrantIntent','Granted','ReleaseIntent','Released')),
          recovery_role text NOT NULL CHECK (recovery_role IN ('Main','TransferPrepared')),
          operation_intent text NOT NULL CHECK (operation_intent IN ('None','CancelPrepared','Close','Switch')),
          recovery_action text NOT NULL CHECK (recovery_action IN ('None','CancelPrepared','RecoveredActiveForDrain','RecoveryClose')),
          correlation_id uuid NULL CHECK (correlation_id IS NULL OR correlation_id <> '00000000-0000-0000-0000-000000000000'::uuid),
          claim_version bigint NOT NULL CHECK (claim_version > 0),
          created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          updated_at timestamptz NOT NULL DEFAULT clock_timestamp());

        CREATE TABLE trade_proof.player_lifecycle_recovery_completion (
          user_id text NOT NULL REFERENCES trade_proof.player_root(user_id),
          recovery_id uuid NOT NULL CHECK (recovery_id <> '00000000-0000-0000-0000-000000000000'::uuid),
          original_authority_key text NOT NULL CHECK (char_length(original_authority_key) BETWEEN 1 AND 256 AND octet_length(original_authority_key) <= 1024 AND btrim(original_authority_key)=original_authority_key),
          original_authority_sha256 text NOT NULL CHECK (original_authority_sha256 ~ '^[0-9a-f]{64}$'),
          confirmed_generation bigint NOT NULL CHECK (confirmed_generation > 0),
          confirmed_sha256 text NOT NULL CHECK (confirmed_sha256 ~ '^[0-9a-f]{64}$'),
          outcome text NOT NULL CHECK (outcome = 'Completed'),
          completed_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          CONSTRAINT player_lifecycle_recovery_completion_pkey PRIMARY KEY(user_id,recovery_id));
        """);
    internal static readonly ProgressSchemaDescriptor V5 = new(
        5,
        V5ExpectedFingerprint,
        V5ExpectedObjectManifest,
        Sql + V2UpgradeFromV1Sql + V3UpgradeFromV2Sql + V4UpgradeFromV3Sql + V5UpgradeFromV4Sql,
        V5UpgradeFromV4Sql);

    // V6 adds the remote-authoritative friend graph and its durable command idempotency ledger.
    internal const string V6ExpectedFingerprint = "4131dc20fe0dcf301f8c1177c4edf9456c4a6ced0c40f7e7ec0dadc01cb38a35";
    internal static readonly string V6ExpectedObjectManifest = BuildV6ObjectManifest();
    internal static readonly string V6UpgradeFromV5Sql = NormalizeDdlForExecution("""
        CREATE TABLE trade_proof.friend_pair(
            user_low text NOT NULL,
            user_high text NOT NULL,
            state text NOT NULL,
            requester_user_id text NOT NULL,
            revision bigint NOT NULL,
            updated_at timestamptz NOT NULL DEFAULT pg_catalog.clock_timestamp(),
            CONSTRAINT friend_pair_pkey PRIMARY KEY(user_low,user_high),
            CONSTRAINT friend_pair_users_ordered_check CHECK ((user_low COLLATE "C") < (user_high COLLATE "C")),
            CONSTRAINT friend_pair_state_check CHECK (state IN ('Pending','Friends')),
            CONSTRAINT friend_pair_requester_check CHECK (requester_user_id IN (user_low,user_high)),
            CONSTRAINT friend_pair_revision_check CHECK (revision > 0),
            CONSTRAINT friend_pair_user_low_fkey FOREIGN KEY(user_low) REFERENCES trade_proof.player_root(user_id),
            CONSTRAINT friend_pair_user_high_fkey FOREIGN KEY(user_high) REFERENCES trade_proof.player_root(user_id)
        );
        CREATE TABLE trade_proof.friend_user_state(
            user_id text PRIMARY KEY REFERENCES trade_proof.player_root(user_id),
            revision bigint NOT NULL DEFAULT 0,
            updated_at timestamptz NOT NULL DEFAULT pg_catalog.clock_timestamp(),
            CONSTRAINT friend_user_state_revision_check CHECK (revision >= 0)
        );
        CREATE TABLE trade_proof.friend_command_result(
            actor_user_id text NOT NULL REFERENCES trade_proof.player_root(user_id),
            session_epoch bigint NOT NULL,
            operation_id uuid NOT NULL,
            request_sha256 bytea NOT NULL,
            operation text NOT NULL,
            outcome text NOT NULL,
            payload jsonb NOT NULL,
            created_at timestamptz NOT NULL DEFAULT pg_catalog.clock_timestamp(),
            CONSTRAINT friend_command_result_pkey PRIMARY KEY(actor_user_id,session_epoch,operation_id),
            CONSTRAINT friend_command_result_session_epoch_check CHECK (session_epoch > 0),
            CONSTRAINT friend_command_result_operation_id_check CHECK (operation_id <> '00000000-0000-0000-0000-000000000000'::uuid),
            CONSTRAINT friend_command_result_request_sha256_check CHECK (octet_length(request_sha256)=32),
            CONSTRAINT friend_command_result_operation_check CHECK (operation IN ('Request','Accept','Reject','Cancel','Remove')),
            CONSTRAINT friend_command_result_outcome_check CHECK (outcome IN ('Changed','InvalidState','InvalidTarget','NotRequester','NotRecipient','RevisionMismatch','LimitExceeded')),
            CONSTRAINT friend_command_result_payload_check CHECK (jsonb_typeof(payload)='object')
        );
        CREATE INDEX ix_friend_pair_low_state ON trade_proof.friend_pair(user_low,state);
        CREATE INDEX ix_friend_pair_high_state ON trade_proof.friend_pair(user_high,state);
        """);
    internal static readonly ProgressSchemaDescriptor V6 = new(
        6,
        V6ExpectedFingerprint,
        V6ExpectedObjectManifest,
        Sql + V2UpgradeFromV1Sql + V3UpgradeFromV2Sql + V4UpgradeFromV3Sql + V5UpgradeFromV4Sql + V6UpgradeFromV5Sql,
        V6UpgradeFromV5Sql);

    // V7 formally owns the item acquisition journal handoff tables. V6 remains a supported
    // audit-disabled runtime; enabling acquisition recording requires explicit V6 -> V7 migration.
    internal const string V7ExpectedFingerprint = "fb452313ef01a65941208ca36846a39d0c2e7329decd69fad2f31d0cebc23a99";
    internal static readonly string V7ExpectedObjectManifest = BuildV7ObjectManifest();
    internal static readonly string V7UpgradeFromV6Sql = NormalizeDdlForExecution("""
        CREATE TABLE trade_proof.item_acquisition_audit_owner (
          source_id text NOT NULL, server_id text NOT NULL, journal_owner uuid NOT NULL,
          PRIMARY KEY(source_id,server_id));
        CREATE TABLE trade_proof.item_acquisition_audit_outbox (
          event_id uuid PRIMARY KEY, source_id text NOT NULL, server_id text NOT NULL,
          user_id text NOT NULL, revision bigint NOT NULL,
          logical_payload bytea NOT NULL, receipt_json text,
          created_at timestamptz NOT NULL DEFAULT clock_timestamp());
        CREATE INDEX item_acquisition_audit_pending ON trade_proof.item_acquisition_audit_outbox(source_id,server_id,created_at,event_id);
        """);
    internal static readonly ProgressSchemaDescriptor V7 = new(7, V7ExpectedFingerprint,
        V7ExpectedObjectManifest, V6.FullSql + V7UpgradeFromV6Sql, V7UpgradeFromV6Sql);

    private static string BuildV7ObjectManifest()
    {
        var entries = V6ExpectedObjectManifest.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        entries.UnionWith([
            "index|trade_proof\\x1fitem_acquisition_audit_owner_pkey|",
            "index|trade_proof\\x1fitem_acquisition_audit_outbox_pkey|",
            "index|trade_proof\\x1fitem_acquisition_audit_pending|",
            "table constraint|trade_proof\\x1fitem_acquisition_audit_owner\\x1fitem_acquisition_audit_owner_pkey|",
            "table constraint|trade_proof\\x1fitem_acquisition_audit_outbox\\x1fitem_acquisition_audit_outbox_pkey|",
            "table|trade_proof\\x1fitem_acquisition_audit_owner|",
            "table|trade_proof\\x1fitem_acquisition_audit_outbox|",
            "type|trade_proof.item_acquisition_audit_owner[]|",
            "type|trade_proof.item_acquisition_audit_owner|",
            "type|trade_proof.item_acquisition_audit_outbox[]|",
            "type|trade_proof.item_acquisition_audit_outbox|"
        ]);
        return string.Join('\n', entries.OrderBy(static entry => entry, StringComparer.Ordinal));
    }

    private static string BuildV2ObjectManifest()
    {
        var entries = ExpectedObjectManifest.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        entries.Remove("table constraint|trade_proof\\x1fplayer_zone_placement\\x1fck_player_zone_placement_closed_final_sequence|");
        entries.Remove("table constraint|trade_proof\\x1fplayer_zone_placement\\x1fplayer_zone_placement_check|");
        entries.UnionWith([
            "index|trade_proof\\x1fplayer_progress_consumer_pkey|",
            "index|trade_proof\\x1fuq_session_registration_user_auth_session_epoch|",
            "index|trade_proof\\x1fuq_session_registration_user_auth_session|",
            "index|trade_proof\\x1fuq_session_registration_user_session_epoch|",
            "table constraint|trade_proof\\x1fplayer_progress_consumer\\x1ffk_player_progress_consumer_registration|",
            "table constraint|trade_proof\\x1fplayer_progress_consumer\\x1fplayer_progress_consumer_auth_session_id_check|",
            "table constraint|trade_proof\\x1fplayer_progress_consumer\\x1fplayer_progress_consumer_consumer_claim_id_check|",
            "table constraint|trade_proof\\x1fplayer_progress_consumer\\x1fplayer_progress_consumer_consumer_epoch_check|",
            "table constraint|trade_proof\\x1fplayer_progress_consumer\\x1fplayer_progress_consumer_gateway_instance_id_check|",
            "table constraint|trade_proof\\x1fplayer_progress_consumer\\x1fplayer_progress_consumer_pkey|",
            "table constraint|trade_proof\\x1fplayer_progress_consumer\\x1fplayer_progress_consumer_routing_owner_fencing_token_check|",
            "table constraint|trade_proof\\x1fplayer_progress_consumer\\x1fplayer_progress_consumer_session_epoch_check|",
            "table constraint|trade_proof\\x1fplayer_progress_consumer\\x1fplayer_progress_consumer_user_id_fkey|",
            "table constraint|trade_proof\\x1fplayer_zone_placement\\x1fck_player_zone_placement_closed_final_sequence_and_reason|",
            "table constraint|trade_proof\\x1fsession_registration\\x1fck_session_registration_auth_session_id|",
            "table constraint|trade_proof\\x1fsession_registration\\x1fck_session_registration_positive_session_epoch|",
            "table constraint|trade_proof\\x1fsession_registration\\x1fuq_session_registration_user_auth_session_epoch|",
            "table constraint|trade_proof\\x1fsession_registration\\x1fuq_session_registration_user_auth_session|",
            "table constraint|trade_proof\\x1fsession_registration\\x1fuq_session_registration_user_session_epoch|",
            "table|trade_proof\\x1fplayer_progress_consumer|",
            "type|trade_proof.player_progress_consumer[]|",
            "type|trade_proof.player_progress_consumer|"
        ]);
        return string.Join('\n', entries.OrderBy(static entry => entry, StringComparer.Ordinal));
    }

    private static string BuildV3ObjectManifest()
    {
        var entries = V2ExpectedObjectManifest.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        entries.UnionWith([
            "function|trade_proof\\x1fprevent_guild_cutover_reopen|",
            "index|trade_proof\\x1fguild_command_result_pkey|",
            "index|trade_proof\\x1fguild_cutover_state_pkey|",
            "index|trade_proof\\x1fguild_import_marker_pkey|",
            "index|trade_proof\\x1fguild_member_pkey|",
            "index|trade_proof\\x1fguild_state_pkey|",
            "index|trade_proof\\x1fuq_guild_member_guild_join_order|",
            "index|trade_proof\\x1fuq_guild_member_guild_user|",
            "index|trade_proof\\x1fuq_guild_state_guild_master|",
            "table constraint|trade_proof\\x1fguild_command_result\\x1fguild_command_result_actor_user_id_check|",
            "table constraint|trade_proof\\x1fguild_command_result\\x1fguild_command_result_operation_check|",
            "table constraint|trade_proof\\x1fguild_command_result\\x1fguild_command_result_operation_id_check|",
            "table constraint|trade_proof\\x1fguild_command_result\\x1fguild_command_result_outcome_check|",
            "table constraint|trade_proof\\x1fguild_command_result\\x1fguild_command_result_payload_check|",
            "table constraint|trade_proof\\x1fguild_command_result\\x1fguild_command_result_pkey|",
            "table constraint|trade_proof\\x1fguild_command_result\\x1fguild_command_result_request_sha256_check|",
            "table constraint|trade_proof\\x1fguild_command_result\\x1fguild_command_result_session_epoch_check|",
            "table constraint|trade_proof\\x1fguild_cutover_state\\x1fck_guild_cutover_state_shape|",
            "table constraint|trade_proof\\x1fguild_cutover_state\\x1fguild_cutover_state_batch_manifest_sha256_check|",
            "table constraint|trade_proof\\x1fguild_cutover_state\\x1fguild_cutover_state_id_check|",
            "table constraint|trade_proof\\x1fguild_cutover_state\\x1fguild_cutover_state_operation_id_check|",
            "table constraint|trade_proof\\x1fguild_cutover_state\\x1fguild_cutover_state_pkey|",
            "table constraint|trade_proof\\x1fguild_cutover_state\\x1fguild_cutover_state_source_manifest_sha256_check|",
            "table constraint|trade_proof\\x1fguild_cutover_state\\x1fguild_cutover_state_state_check|",
            "table constraint|trade_proof\\x1fguild_import_marker\\x1fguild_import_marker_canonical_revision_check|",
            "table constraint|trade_proof\\x1fguild_import_marker\\x1fguild_import_marker_guild_id_check|",
            "table constraint|trade_proof\\x1fguild_import_marker\\x1fguild_import_marker_payload_sha256_check|",
            "table constraint|trade_proof\\x1fguild_import_marker\\x1fguild_import_marker_pkey|",
            "table constraint|trade_proof\\x1fguild_import_marker\\x1fguild_import_marker_source_identity_sha256_check|",
            "table constraint|trade_proof\\x1fguild_import_marker\\x1fguild_import_marker_source_logical_id_check|",
            "table constraint|trade_proof\\x1fguild_import_marker\\x1fguild_import_marker_source_revision_check|",
            "table constraint|trade_proof\\x1fguild_member\\x1fguild_member_guild_id_fkey|",
            "table constraint|trade_proof\\x1fguild_member\\x1fguild_member_join_order_check|",
            "table constraint|trade_proof\\x1fguild_member\\x1fguild_member_pkey|",
            "table constraint|trade_proof\\x1fguild_member\\x1fguild_member_user_id_check|",
            "table constraint|trade_proof\\x1fguild_member\\x1fuq_guild_member_guild_join_order|",
            "table constraint|trade_proof\\x1fguild_member\\x1fuq_guild_member_guild_user|",
            "table constraint|trade_proof\\x1fguild_state\\x1fck_guild_state_master_by_state|",
            "table constraint|trade_proof\\x1fguild_state\\x1ffk_guild_state_master_member|",
            "table constraint|trade_proof\\x1fguild_state\\x1fguild_state_guild_id_check|",
            "table constraint|trade_proof\\x1fguild_state\\x1fguild_state_master_user_id_check|",
            "table constraint|trade_proof\\x1fguild_state\\x1fguild_state_name_check|",
            "table constraint|trade_proof\\x1fguild_state\\x1fguild_state_next_join_order_check|",
            "table constraint|trade_proof\\x1fguild_state\\x1fguild_state_pkey|",
            "table constraint|trade_proof\\x1fguild_state\\x1fguild_state_revision_check|",
            "table constraint|trade_proof\\x1fguild_state\\x1fguild_state_state_check|",
            "table constraint|trade_proof\\x1fguild_state\\x1fuq_guild_state_guild_master|",
            "table|trade_proof\\x1fguild_command_result|",
            "table|trade_proof\\x1fguild_cutover_state|",
            "table|trade_proof\\x1fguild_import_marker|",
            "table|trade_proof\\x1fguild_member|",
            "table|trade_proof\\x1fguild_state|",
            "trigger|trade_proof\\x1fguild_cutover_state\\x1fguild_cutover_ready_is_irreversible|",
            "type|trade_proof.guild_command_result[]|",
            "type|trade_proof.guild_command_result|",
            "type|trade_proof.guild_cutover_state[]|",
            "type|trade_proof.guild_cutover_state|",
            "type|trade_proof.guild_import_marker[]|",
            "type|trade_proof.guild_import_marker|",
            "type|trade_proof.guild_member[]|",
            "type|trade_proof.guild_member|",
            "type|trade_proof.guild_state[]|",
            "type|trade_proof.guild_state|"
        ]);
        return string.Join('\n', entries.OrderBy(static entry => entry, StringComparer.Ordinal));
    }

    private static string BuildV4ObjectManifest()
    {
        var entries = V3ExpectedObjectManifest.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        entries.UnionWith([
            "index|trade_proof\\x1fplayer_zone_switch_result_pkey|",
            "table constraint|trade_proof\\x1fplayer_zone_switch_result\\x1fck_player_zone_switch_result_destination_placement|",
            "table constraint|trade_proof\\x1fplayer_zone_switch_result\\x1fck_player_zone_switch_result_destination_session|",
            "table constraint|trade_proof\\x1fplayer_zone_switch_result\\x1fck_player_zone_switch_result_destination_zone|",
            "table constraint|trade_proof\\x1fplayer_zone_switch_result\\x1fck_player_zone_switch_result_distinct_placements|",
            "table constraint|trade_proof\\x1fplayer_zone_switch_result\\x1fck_player_zone_switch_result_final_sequence|",
            "table constraint|trade_proof\\x1fplayer_zone_switch_result\\x1fck_player_zone_switch_result_handoff_id|",
            "table constraint|trade_proof\\x1fplayer_zone_switch_result\\x1fck_player_zone_switch_result_input_hash|",
            "table constraint|trade_proof\\x1fplayer_zone_switch_result\\x1fck_player_zone_switch_result_outcome|",
            "table constraint|trade_proof\\x1fplayer_zone_switch_result\\x1fck_player_zone_switch_result_payload_hash|",
            "table constraint|trade_proof\\x1fplayer_zone_switch_result\\x1fck_player_zone_switch_result_source_placement|",
            "table constraint|trade_proof\\x1fplayer_zone_switch_result\\x1fck_player_zone_switch_result_source_session|",
            "table constraint|trade_proof\\x1fplayer_zone_switch_result\\x1fck_player_zone_switch_result_source_zone|",
            "table constraint|trade_proof\\x1fplayer_zone_switch_result\\x1fck_player_zone_switch_result_transfer_id|",
            "table constraint|trade_proof\\x1fplayer_zone_switch_result\\x1ffk_player_zone_switch_result_user|",
            "table constraint|trade_proof\\x1fplayer_zone_switch_result\\x1fplayer_zone_switch_result_pkey|",
            "table|trade_proof\\x1fplayer_zone_switch_result|",
            "type|trade_proof.player_zone_switch_result[]|",
            "type|trade_proof.player_zone_switch_result|"
        ]);
        return string.Join('\n', entries.OrderBy(static entry => entry, StringComparer.Ordinal));
    }

    private static string BuildV5ObjectManifest()
    {
        var entries = V4ExpectedObjectManifest.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        entries.UnionWith([
            "index|trade_proof\\x1fplayer_lifecycle_recovery_claim_pkey|",
            "index|trade_proof\\x1fplayer_lifecycle_recovery_completion_pkey|",
            "index|trade_proof\\x1fplayer_progress_consumer_epoch_pkey|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_claim_version_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_correlation_id_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_gateway_instance_id_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_operation_intent_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_main_phase_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_original_auth_session_id_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_original_authority_key_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_original_authority_sha256_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_original_consumer_epoch_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_original_placement_id_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_original_session_epoch_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_original_zone_id_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_original_zone_name_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_permit_phase_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_pkey|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_recovery_epoch_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_recovery_action_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_recovery_id_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_recovery_role_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_cla_routing_owner_fencing_token_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_sidecar_generation_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_sidecar_sha256_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_claim\\x1fplayer_lifecycle_recovery_claim_user_id_fkey|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_completion\\x1fplayer_lifecycle_recovery_completion_confirmed_generation_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_completion\\x1fplayer_lifecycle_recovery_completion_confirmed_sha256_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_completion\\x1fplayer_lifecycle_recovery_completi_original_authority_key_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_completion\\x1fplayer_lifecycle_recovery_compl_original_authority_sha256_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_completion\\x1fplayer_lifecycle_recovery_completion_outcome_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_completion\\x1fplayer_lifecycle_recovery_completion_pkey|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_completion\\x1fplayer_lifecycle_recovery_completion_recovery_id_check|",
            "table constraint|trade_proof\\x1fplayer_lifecycle_recovery_completion\\x1fplayer_lifecycle_recovery_completion_user_id_fkey|",
            "table constraint|trade_proof\\x1fplayer_progress_consumer_epoch\\x1fplayer_progress_consumer_epoch_last_consumer_epoch_check|",
            "table constraint|trade_proof\\x1fplayer_progress_consumer_epoch\\x1fplayer_progress_consumer_epoch_pkey|",
            "table constraint|trade_proof\\x1fplayer_progress_consumer_epoch\\x1fplayer_progress_consumer_epoch_user_id_fkey|",
            "table|trade_proof\\x1fplayer_lifecycle_recovery_claim|",
            "table|trade_proof\\x1fplayer_lifecycle_recovery_completion|",
            "table|trade_proof\\x1fplayer_progress_consumer_epoch|",
            "type|trade_proof.player_lifecycle_recovery_claim[]|",
            "type|trade_proof.player_lifecycle_recovery_claim|",
            "type|trade_proof.player_lifecycle_recovery_completion[]|",
            "type|trade_proof.player_lifecycle_recovery_completion|",
            "type|trade_proof.player_progress_consumer_epoch[]|",
            "type|trade_proof.player_progress_consumer_epoch|"
        ]);
        return string.Join('\n', entries.OrderBy(static entry => entry, StringComparer.Ordinal));
    }

    private static string BuildV6ObjectManifest()
    {
        var entries = V5ExpectedObjectManifest.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        entries.UnionWith([
            "index|trade_proof\\x1ffriend_command_result_pkey|",
            "index|trade_proof\\x1ffriend_pair_pkey|",
            "index|trade_proof\\x1ffriend_user_state_pkey|",
            "index|trade_proof\\x1fix_friend_pair_high_state|",
            "index|trade_proof\\x1fix_friend_pair_low_state|",
            "table constraint|trade_proof\\x1ffriend_command_result\\x1ffriend_command_result_actor_user_id_fkey|",
            "table constraint|trade_proof\\x1ffriend_command_result\\x1ffriend_command_result_operation_check|",
            "table constraint|trade_proof\\x1ffriend_command_result\\x1ffriend_command_result_operation_id_check|",
            "table constraint|trade_proof\\x1ffriend_command_result\\x1ffriend_command_result_outcome_check|",
            "table constraint|trade_proof\\x1ffriend_command_result\\x1ffriend_command_result_payload_check|",
            "table constraint|trade_proof\\x1ffriend_command_result\\x1ffriend_command_result_pkey|",
            "table constraint|trade_proof\\x1ffriend_command_result\\x1ffriend_command_result_request_sha256_check|",
            "table constraint|trade_proof\\x1ffriend_command_result\\x1ffriend_command_result_session_epoch_check|",
            "table constraint|trade_proof\\x1ffriend_pair\\x1ffriend_pair_pkey|",
            "table constraint|trade_proof\\x1ffriend_pair\\x1ffriend_pair_requester_check|",
            "table constraint|trade_proof\\x1ffriend_pair\\x1ffriend_pair_revision_check|",
            "table constraint|trade_proof\\x1ffriend_pair\\x1ffriend_pair_state_check|",
            "table constraint|trade_proof\\x1ffriend_pair\\x1ffriend_pair_user_high_fkey|",
            "table constraint|trade_proof\\x1ffriend_pair\\x1ffriend_pair_user_low_fkey|",
            "table constraint|trade_proof\\x1ffriend_pair\\x1ffriend_pair_users_ordered_check|",
            "table constraint|trade_proof\\x1ffriend_user_state\\x1ffriend_user_state_pkey|",
            "table constraint|trade_proof\\x1ffriend_user_state\\x1ffriend_user_state_revision_check|",
            "table constraint|trade_proof\\x1ffriend_user_state\\x1ffriend_user_state_user_id_fkey|",
            "table|trade_proof\\x1ffriend_command_result|",
            "table|trade_proof\\x1ffriend_pair|",
            "table|trade_proof\\x1ffriend_user_state|",
            "type|trade_proof.friend_command_result[]|",
            "type|trade_proof.friend_command_result|",
            "type|trade_proof.friend_pair[]|",
            "type|trade_proof.friend_pair|",
            "type|trade_proof.friend_user_state[]|",
            "type|trade_proof.friend_user_state|"
        ]);
        return string.Join('\n', entries.OrderBy(static entry => entry, StringComparer.Ordinal));
    }
    private const string BaseSqlRaw = """
        CREATE SCHEMA IF NOT EXISTS trade_proof;
        CREATE TABLE IF NOT EXISTS trade_proof.service_state (id smallint PRIMARY KEY CHECK (id = 1), generation bigint NOT NULL CHECK (generation >= 0));
        CREATE TABLE IF NOT EXISTS trade_proof.player_root (
          user_id text PRIMARY KEY, progress_revision bigint NOT NULL DEFAULT 0 CHECK (progress_revision >= 0),
          session_epoch bigint NOT NULL DEFAULT 0 CHECK (session_epoch >= 0), last_issued_command_epoch bigint NOT NULL DEFAULT 0 CHECK (last_issued_command_epoch >= 0),
          current_command_epoch bigint NULL, active_trade_id uuid NULL);
        CREATE TABLE IF NOT EXISTS trade_proof.player_progress_outbox (
          outbox_id uuid PRIMARY KEY, event_sequence bigserial UNIQUE,
          user_id text NOT NULL REFERENCES trade_proof.player_root(user_id),
          progress_revision bigint NOT NULL CHECK(progress_revision > 0),
          event_kind text NOT NULL CHECK(length(event_kind) BETWEEN 1 AND 128), event_id uuid NULL,
          created_at timestamptz NOT NULL DEFAULT clock_timestamp(), delivered_at timestamptz NULL,
          UNIQUE(user_id,progress_revision));
        CREATE INDEX IF NOT EXISTS ix_player_progress_outbox_pending ON trade_proof.player_progress_outbox(user_id,progress_revision) WHERE delivered_at IS NULL;
        CREATE INDEX IF NOT EXISTS ix_player_progress_outbox_delivered ON trade_proof.player_progress_outbox(delivered_at,event_sequence) WHERE delivered_at IS NOT NULL;
        CREATE TABLE IF NOT EXISTS trade_proof.session_registration (
          user_id text NOT NULL REFERENCES trade_proof.player_root(user_id), session_id text NOT NULL, session_epoch bigint NOT NULL, created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          PRIMARY KEY (user_id, session_id));
        CREATE TABLE IF NOT EXISTS trade_proof.wallet (user_id text PRIMARY KEY REFERENCES trade_proof.player_root(user_id), balance bigint NOT NULL CHECK (balance >= 0 AND balance <= 1000000000));
        CREATE TABLE IF NOT EXISTS trade_proof.inventory_stack (
          stack_id uuid PRIMARY KEY, user_id text NOT NULL REFERENCES trade_proof.player_root(user_id), slot_no integer NOT NULL CHECK (slot_no BETWEEN 0 AND 23),
          item_definition_id text NOT NULL, definition_version integer NOT NULL, quantity bigint NOT NULL CHECK (quantity > 0),
          UNIQUE (user_id, slot_no));
        CREATE TABLE IF NOT EXISTS trade_proof.command_epoch (
          user_id text NOT NULL REFERENCES trade_proof.player_root(user_id), epoch bigint NOT NULL CHECK (epoch > 0), expires_at timestamptz NOT NULL,
          closed boolean NOT NULL DEFAULT false, last_sequence bigint NOT NULL DEFAULT 0 CHECK (last_sequence >= 0), PRIMARY KEY (user_id, epoch));
        CREATE TABLE IF NOT EXISTS trade_proof.trade (
          trade_id uuid PRIMARY KEY, user_a text NOT NULL REFERENCES trade_proof.player_root(user_id), user_b text NOT NULL REFERENCES trade_proof.player_root(user_id),
          state text NOT NULL CHECK (state IN ('Open','Completed','Cancelled','Expired','Rejected')), offer_version bigint NOT NULL CHECK (offer_version >= 0), trade_revision bigint NOT NULL CHECK (trade_revision >= 0), offer_hash text NOT NULL,
          gold_a bigint NOT NULL CHECK (gold_a >= 0 AND gold_a <= 1000000000), gold_b bigint NOT NULL CHECK (gold_b >= 0 AND gold_b <= 1000000000), expires_at timestamptz NOT NULL,
          accepted_a_version bigint NULL, accepted_b_version bigint NULL, completed_at timestamptz NULL, CHECK (user_a <> user_b));
        CREATE TABLE IF NOT EXISTS trade_proof.trade_offer (
          trade_id uuid NOT NULL REFERENCES trade_proof.trade(trade_id), side smallint NOT NULL CHECK (side IN (0,1)), line_no smallint NOT NULL CHECK (line_no BETWEEN 0 AND 7),
          source_stack_id uuid NOT NULL, item_definition_id text NOT NULL, definition_version integer NOT NULL, quantity bigint NOT NULL CHECK (quantity > 0),
          PRIMARY KEY (trade_id, side, line_no), UNIQUE (trade_id, side, source_stack_id));
        CREATE TABLE IF NOT EXISTS trade_proof.command_result (
          user_id text NOT NULL, epoch bigint NOT NULL, sequence bigint NOT NULL CHECK (sequence > 0), input_hash text NOT NULL, operation text NOT NULL,
          trade_id uuid NULL, outcome text NOT NULL, payload jsonb NOT NULL, created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          PRIMARY KEY (user_id, epoch, sequence), FOREIGN KEY (user_id, epoch) REFERENCES trade_proof.command_epoch(user_id, epoch));
        CREATE TABLE IF NOT EXISTS trade_proof.trade_result (trade_id uuid PRIMARY KEY REFERENCES trade_proof.trade(trade_id), revision_a bigint NOT NULL, revision_b bigint NOT NULL, payload jsonb NOT NULL, completed_at timestamptz NOT NULL DEFAULT clock_timestamp());
        CREATE TABLE IF NOT EXISTS trade_proof.asset_ledger (trade_id uuid NOT NULL REFERENCES trade_proof.trade(trade_id), entry_no smallint NOT NULL, user_id text NOT NULL, asset_kind text NOT NULL, definition_id text NULL, amount bigint NOT NULL, stack_id uuid NULL, source_stack_id uuid NULL, destination_stack_id uuid NULL, PRIMARY KEY(trade_id, entry_no));
        ALTER TABLE trade_proof.asset_ledger ADD COLUMN IF NOT EXISTS source_stack_id uuid NULL;
        ALTER TABLE trade_proof.asset_ledger ADD COLUMN IF NOT EXISTS destination_stack_id uuid NULL;
        CREATE TABLE IF NOT EXISTS trade_proof.progress_outbox (event_sequence bigserial UNIQUE NOT NULL, event_id uuid PRIMARY KEY, trade_id uuid NOT NULL REFERENCES trade_proof.trade(trade_id), recipient_user_id text NOT NULL, event_kind text NOT NULL, trade_revision bigint NOT NULL, progress_revision bigint NULL, payload jsonb NOT NULL, delivered_at timestamptz NULL, UNIQUE(trade_id, recipient_user_id, trade_revision, event_kind));
        ALTER TABLE trade_proof.progress_outbox ADD COLUMN IF NOT EXISTS event_sequence bigserial;
        CREATE UNIQUE INDEX IF NOT EXISTS ux_progress_outbox_event_sequence ON trade_proof.progress_outbox(event_sequence);
        CREATE TABLE IF NOT EXISTS trade_proof.player_status (
          user_id text PRIMARY KEY REFERENCES trade_proof.player_root(user_id),
          level integer NOT NULL DEFAULT 1 CHECK (level BETWEEN 1 AND 1000000),
          experience bigint NOT NULL DEFAULT 0 CHECK (experience BETWEEN 0 AND 1000000000000),
          unspent_skill_points integer NOT NULL DEFAULT 0 CHECK (unspent_skill_points BETWEEN 0 AND 1000000));
        ALTER TABLE trade_proof.player_status ADD COLUMN IF NOT EXISTS character_class smallint NOT NULL DEFAULT 0 CHECK (character_class BETWEEN 0 AND 3);
        DO $$ BEGIN
          IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema='trade_proof' AND table_name='player_status' AND column_name='experience') THEN
            ALTER TABLE trade_proof.player_status RENAME COLUMN experience TO experience_within_level;
          END IF;
        END $$;
        CREATE TABLE IF NOT EXISTS trade_proof.player_equipment (
          user_id text NOT NULL REFERENCES trade_proof.player_root(user_id), equipment_slot smallint NOT NULL CHECK (equipment_slot BETWEEN 0 AND 2),
          stack_id uuid NOT NULL UNIQUE, item_definition_id text NOT NULL, definition_version integer NOT NULL,
          PRIMARY KEY(user_id,equipment_slot));
        CREATE OR REPLACE FUNCTION trade_proof.lock_stack_identity() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog AS $$
        BEGIN
          PERFORM pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(NEW.stack_id::text, 0));
          RETURN NEW;
        END $$;
        CREATE OR REPLACE FUNCTION trade_proof.ensure_stack_identity_is_exclusive() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
          IF EXISTS (
            SELECT 1
            FROM trade_proof.inventory_stack AS inventory
            INNER JOIN trade_proof.player_equipment AS equipment ON equipment.stack_id = inventory.stack_id
            WHERE inventory.stack_id = NEW.stack_id
          ) THEN
            RAISE EXCEPTION 'A stack cannot exist in both inventory and equipment.' USING ERRCODE = '23514';
          END IF;
          RETURN NULL;
        END $$;
        DO $$ BEGIN
          IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgrelid = 'trade_proof.inventory_stack'::regclass AND tgname = 'lock_inventory_stack_identity' AND NOT tgisinternal) THEN
            CREATE TRIGGER lock_inventory_stack_identity BEFORE INSERT OR UPDATE OF stack_id ON trade_proof.inventory_stack FOR EACH ROW EXECUTE FUNCTION trade_proof.lock_stack_identity();
          END IF;
          IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgrelid = 'trade_proof.player_equipment'::regclass AND tgname = 'lock_equipment_stack_identity' AND NOT tgisinternal) THEN
            CREATE TRIGGER lock_equipment_stack_identity BEFORE INSERT OR UPDATE OF stack_id ON trade_proof.player_equipment FOR EACH ROW EXECUTE FUNCTION trade_proof.lock_stack_identity();
          END IF;
          IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgrelid = 'trade_proof.inventory_stack'::regclass AND tgname = 'ensure_inventory_stack_identity_is_exclusive' AND NOT tgisinternal) THEN
            CREATE CONSTRAINT TRIGGER ensure_inventory_stack_identity_is_exclusive AFTER INSERT OR UPDATE OF stack_id ON trade_proof.inventory_stack DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION trade_proof.ensure_stack_identity_is_exclusive();
          END IF;
          IF NOT EXISTS (SELECT 1 FROM pg_trigger WHERE tgrelid = 'trade_proof.player_equipment'::regclass AND tgname = 'ensure_equipment_stack_identity_is_exclusive' AND NOT tgisinternal) THEN
            CREATE CONSTRAINT TRIGGER ensure_equipment_stack_identity_is_exclusive AFTER INSERT OR UPDATE OF stack_id ON trade_proof.player_equipment DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION trade_proof.ensure_stack_identity_is_exclusive();
          END IF;
        END $$;
        CREATE TABLE IF NOT EXISTS trade_proof.normal_command_result (
          user_id text NOT NULL, epoch bigint NOT NULL, sequence bigint NOT NULL CHECK (sequence > 0), input_hash text NOT NULL,
          operation text NOT NULL, outcome text NOT NULL, payload jsonb NOT NULL, created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
          PRIMARY KEY(user_id,epoch,sequence), FOREIGN KEY(user_id,epoch) REFERENCES trade_proof.command_epoch(user_id,epoch));
        CREATE TABLE IF NOT EXISTS trade_proof.player_discovered_item (
          user_id text NOT NULL REFERENCES trade_proof.player_root(user_id), item_definition_id text NOT NULL, definition_version integer NOT NULL,
          PRIMARY KEY(user_id,item_definition_id,definition_version));
        CREATE TABLE IF NOT EXISTS trade_proof.player_gather_cooldown (
          user_id text NOT NULL REFERENCES trade_proof.player_root(user_id), gather_node_id text NOT NULL,
          next_available_at timestamptz NOT NULL, PRIMARY KEY(user_id,gather_node_id));
        CREATE TABLE IF NOT EXISTS trade_proof.player_quest_summary (
          user_id text PRIMARY KEY REFERENCES trade_proof.player_root(user_id), claimed_experience bigint NOT NULL DEFAULT 0 CHECK (claimed_experience >= 0));
        CREATE TABLE IF NOT EXISTS trade_proof.player_quest (
          user_id text NOT NULL REFERENCES trade_proof.player_root(user_id), quest_id text NOT NULL, status smallint NOT NULL, PRIMARY KEY(user_id,quest_id));
        CREATE TABLE IF NOT EXISTS trade_proof.player_quest_objective (
          user_id text NOT NULL, quest_id text NOT NULL, objective_index smallint NOT NULL, objective_count integer NOT NULL CHECK (objective_count >= 0),
          PRIMARY KEY(user_id,quest_id,objective_index), FOREIGN KEY(user_id,quest_id) REFERENCES trade_proof.player_quest(user_id,quest_id) ON DELETE CASCADE);
        CREATE TABLE IF NOT EXISTS trade_proof.player_learned_skill (
          user_id text NOT NULL REFERENCES trade_proof.player_root(user_id), skill_id text NOT NULL, PRIMARY KEY(user_id,skill_id));
        CREATE TABLE IF NOT EXISTS trade_proof.player_skill_loadout (
          user_id text NOT NULL REFERENCES trade_proof.player_root(user_id), slot_no smallint NOT NULL CHECK(slot_no BETWEEN 0 AND 5), skill_id text NULL, PRIMARY KEY(user_id,slot_no));
        CREATE TABLE IF NOT EXISTS trade_proof.enemy_kill_count (
          user_id text NOT NULL REFERENCES trade_proof.player_root(user_id), enemy_id text NOT NULL,
          kill_count integer NOT NULL CHECK (kill_count BETWEEN 1 AND 1000000000), PRIMARY KEY(user_id,enemy_id));
        CREATE TABLE IF NOT EXISTS trade_proof.reward_event_result (
          event_id uuid PRIMARY KEY, user_id text NOT NULL REFERENCES trade_proof.player_root(user_id),
          input_hash text NOT NULL, outcome text NOT NULL, payload jsonb NOT NULL,
          created_at timestamptz NOT NULL DEFAULT clock_timestamp());
        ALTER TABLE trade_proof.reward_event_result ADD COLUMN IF NOT EXISTS event_kind text NOT NULL DEFAULT 'EnemyKilled';
        ALTER TABLE trade_proof.reward_event_result ADD COLUMN IF NOT EXISTS response_kind text NOT NULL DEFAULT 'KillRewardResponse';
        ALTER TABLE trade_proof.reward_event_result ADD COLUMN IF NOT EXISTS response_version integer NOT NULL DEFAULT 1;
        ALTER TABLE trade_proof.reward_event_result ADD COLUMN IF NOT EXISTS placement_id uuid NULL;
        ALTER TABLE trade_proof.reward_event_result ADD COLUMN IF NOT EXISTS event_sequence bigint NULL;
        DO $$ BEGIN
          IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_reward_event_result_placement_sequence_pair' AND connamespace = 'trade_proof'::regnamespace) THEN
            ALTER TABLE trade_proof.reward_event_result ADD CONSTRAINT ck_reward_event_result_placement_sequence_pair CHECK ((placement_id IS NULL) = (event_sequence IS NULL));
          END IF;
          IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_reward_event_result_positive_event_sequence' AND connamespace = 'trade_proof'::regnamespace) THEN
            ALTER TABLE trade_proof.reward_event_result ADD CONSTRAINT ck_reward_event_result_positive_event_sequence CHECK (event_sequence IS NULL OR event_sequence > 0);
          END IF;
          IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_reward_event_result_typed_replay' AND connamespace = 'trade_proof'::regnamespace) THEN
            ALTER TABLE trade_proof.reward_event_result ADD CONSTRAINT ck_reward_event_result_typed_replay CHECK (
              (response_kind = 'KillRewardResponse' AND response_version = 1 AND event_kind = 'EnemyKilled' AND placement_id IS NULL AND event_sequence IS NULL) OR
              (response_kind = 'ProgressServerEventResponse' AND response_version = 2 AND event_kind IN ('EnemyKilled','ZoneVisited') AND placement_id IS NOT NULL AND event_sequence IS NOT NULL));
          END IF;
        END $$;
        CREATE UNIQUE INDEX IF NOT EXISTS ux_reward_event_result_placement_sequence ON trade_proof.reward_event_result(user_id,placement_id,event_sequence) WHERE placement_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS ix_reward_event_result_user_created ON trade_proof.reward_event_result(user_id,created_at);
        CREATE TABLE IF NOT EXISTS trade_proof.player_zone_placement (
          user_id text NOT NULL REFERENCES trade_proof.player_root(user_id), placement_id uuid NOT NULL,
          session_epoch bigint NOT NULL CHECK(session_epoch > 0), zone_id text NOT NULL, zone_name text NOT NULL,
          state text NOT NULL CHECK(state IN ('Prepared','Active','Closed')),
          final_event_sequence bigint NULL CHECK(final_event_sequence >= 0),
          CHECK ((state = 'Closed') = (final_event_sequence IS NOT NULL)),
          PRIMARY KEY(user_id,placement_id));
        CREATE UNIQUE INDEX IF NOT EXISTS one_active_zone_placement_per_user ON trade_proof.player_zone_placement(user_id) WHERE state='Active';
        DO $$ BEGIN
          IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_player_zone_placement_positive_session_epoch' AND connamespace = 'trade_proof'::regnamespace) THEN
            ALTER TABLE trade_proof.player_zone_placement ADD CONSTRAINT ck_player_zone_placement_positive_session_epoch CHECK (session_epoch > 0);
          END IF;
          IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_player_zone_placement_closed_final_sequence' AND connamespace = 'trade_proof'::regnamespace) THEN
            ALTER TABLE trade_proof.player_zone_placement ADD CONSTRAINT ck_player_zone_placement_closed_final_sequence CHECK ((state = 'Closed') = (final_event_sequence IS NOT NULL));
          END IF;
          IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'fk_player_current_command_epoch' AND connamespace = 'trade_proof'::regnamespace) THEN
            ALTER TABLE trade_proof.player_root ADD CONSTRAINT fk_player_current_command_epoch FOREIGN KEY(user_id,current_command_epoch) REFERENCES trade_proof.command_epoch(user_id,epoch) DEFERRABLE INITIALLY DEFERRED;
          END IF;
          IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'fk_player_active_trade' AND connamespace = 'trade_proof'::regnamespace) THEN
            ALTER TABLE trade_proof.player_root ADD CONSTRAINT fk_player_active_trade FOREIGN KEY(active_trade_id) REFERENCES trade_proof.trade(trade_id) DEFERRABLE INITIALLY DEFERRED;
          END IF;
        END $$;
        CREATE INDEX IF NOT EXISTS ix_trade_open_expiry ON trade_proof.trade (expires_at) WHERE state = 'Open';
        """;
    internal static readonly string BaseSql = NormalizeDdlForExecution(BaseSqlRaw);

    internal static string NormalizeDdlForExecution(string ddl) =>
        ddl.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
}
