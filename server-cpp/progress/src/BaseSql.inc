R"sql(CREATE SCHEMA IF NOT EXISTS trade_proof;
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
CREATE INDEX IF NOT EXISTS ix_trade_open_expiry ON trade_proof.trade (expires_at) WHERE state = 'Open';)sql"
