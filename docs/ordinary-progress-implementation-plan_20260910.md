# 通常進行のProgress移管 実装計画

作成日: 2026-09-10（Asia/Tokyo）
状態: **プランナー技術承認・独立レビュー済みの実装計画。段階ごとの実装・試験・独立レビュー後にのみ切替可能。稼働切替の承認ではない。**

## 1. 目的と境界

通常ゲームの経験値、レベル、職、スキル、クエスト、所持金、所持品、装備、図鑑、撃破数について、Progress ServerとPostgreSQLを唯一の正本にする。Gatewayは認証済みsessionと通信を中継し、永続進行の業務判定、進行DB接続、進行JSONの生成を行わない。成功応答と成功表示は、対応するDBトランザクションのCOMMIT後にだけ行う。戦闘中のスキル実行相関やcooldownなど、保存対象でない一時状態の境界はStage 3とStage 5で定める。

既存の取引実証と撃破報酬実証が使う`trade_proof.player_root`、`wallet`、`inventory_stack`を引き継ぐ。別の通常所持品表を作らない。物理スキーマ名`trade_proof`は今回変更しない。名称変更によるリスクを移管へ混ぜず、将来の独立migrationへ分ける。

取引所、共有倉庫、課金、物理DB分割、30,000 CCU保証は対象外。ギルドはプレイヤー進行とは別の共有更新だが、Gatewayから進行DB接続を除く切替条件として、後述の外部API化を行う。

## 2. 正本データモデル

### 2.1 共通ルートと順序

`player_root`をユーザー単位の直列化境界として維持する。

```sql
player_root(
  user_id text primary key,
  progress_revision bigint not null,
  session_epoch bigint not null,
  last_issued_command_epoch bigint not null,
  current_command_epoch bigint null,
  active_trade_id uuid null
)
```

すべての通常操作、取引、撃破報酬は、同じ`pg_advisory_xact_lock(hashtextextended('trade-user:' || user_id, 0))`を取得してから`player_root FOR UPDATE`を取る。複数ユーザー操作はユーザーID昇順で同じロックを取る。`progress_revision`は保存済みプレイヤー状態が変わるTXごとに1増やす。業務拒否と読み取りでは増やさない。

### 2.2 Status

旧`StatusStateDto.Experience`は「現在レベル内の経験値」であり、累積経験値ではない。契約名と列名でこの意味を明示する。

```sql
player_status(
  user_id text primary key references player_root,
  level integer not null check (level between 1 and 1000000),
  experience_within_level bigint not null check (experience_within_level between 0 and 1000000000000),
  unspent_skill_points integer not null check (unspent_skill_points between 0 and 1000000),
  character_class smallint not null check (character_class between 0 and 3)
)
```

撃破報酬基盤の既存`experience`列はschema migrationで`experience_within_level`へ一度だけrenameし、報酬実装も同じ列を使う。レベルアップ必要量は共有domainの`100 * currentLevel`を`long`のchecked演算で計算する。職変更、スキルポイント消費、経験値付与を別キャッシュへ書かない。

Status aggregateは`ExperienceWithinLevel < 100L * Level`を正本invariantとし、加算と必要経験値を`long`のchecked演算で処理する。Level 1,000,000からさらにlevel upする付与、演算overflow、または現行clientの`int`へ投影不能な値を作るcommandは、状態を変える前に決定的な業務拒否としてresultだけをCOMMITする。Questの`claimed_experience`もchecked `long`で加算し、現行clientへ投影不能になるclaimは同じ規則で拒否する。旧shared serviceとの同値試験は`int`安全域で行い、上限とoverflowはcanonical aggregate固有の境界試験で固定する。

### 2.3 所持品、装備、所持金

```sql
wallet(user_id text primary key references player_root, balance bigint not null)

inventory_stack(
  stack_id uuid primary key,
  user_id text not null references player_root,
  slot_no integer not null check (slot_no between 0 and 23),
  item_definition_id text not null,
  definition_version integer not null,
  quantity bigint not null,
  unique(user_id, slot_no)
)

player_equipment(
  user_id text not null references player_root,
  equipment_slot smallint not null check (equipment_slot between 0 and 2),
  stack_id uuid not null unique,
  item_definition_id text not null,
  definition_version integer not null,
  primary key(user_id, equipment_slot)
)

player_gather_cooldown(
  user_id text not null references player_root,
  gather_node_id text not null,
  next_available_at timestamptz not null,
  primary key(user_id, gather_node_id)
)
```

PostgreSQLには両表を参照する遅延constraint triggerを置き、同じ`stack_id`が`inventory_stack`と`player_equipment`へ同時に存在するCOMMITを拒否する。Progressの書込serviceも移動前後を検証する。起動時に全既存assetの二重所属、未知item/version、装備slot不一致を検査し、その後のread/writeは同じTXで触れる行を検証する。違反を検出したrequestは`Unavailable`でrollbackし、process内の整合性latchを不可逆にfalseへ変えて以後のreadinessを503にする。`/health`はDB疎通、current service generation、起動検証済みlatchだけをO(1)で確認し、行数比例の全asset走査をprobeごとに行わない。未アクセス行を含む再監査が必要な場合はreadiness外の明示auditとして実行する。

`stack_id`は通常inventory操作と装備・解除をまたいで同じ資産位置へ付随する。共有`InventoryService`の内部slotとExport/Import DTOにも`Guid StackId`を持たせる。追加はslot昇順で既存の同一item/version stackを満たし、そのIDを保ち、残量だけ空きslot昇順に新IDを発行する。部分削除は元IDを残し、0個になったときだけ廃止する。装備時はinventory行を削除して同じIDをequipment行へ移し、解除時も同じIDでinventoryへ戻す。DB読込、Gateway表示用変換、取引後の再読込でIDを再生成しない。

取引は既存ledgerのsource/destination semanticsを維持する。受取側の既存stackへmergeした量はdestination IDを保ち、新しい受取stackには新IDを発行する。送出元IDは残量があれば残し、全量送出なら廃止する。ledgerにsource IDとdestination IDを残すため、資産連続性を監査できる。通常inventory操作だけに別のtrade移動規則を導入しない。

金額と数量はDB・Progress内部では`long`を用いる。現行クライアントの`int`へ返せない値は作成前に業務拒否する。暗黙cast、飽和、切捨てを行わない。

`player_gather_cooldown`は進行snapshotではなく、現行2秒の採取受付fenceを複数requestと再起動にまたがって維持するための状態である。`Gather`はDBの`clock_timestamp()`で期限を判定し、成功時だけ同userの期限切れ行削除、item付与、discovery、対象nodeのcooldown upsert、revision、command resultを同じTXでCOMMITする。期限内拒否は資産とrevisionを変えず、durable command resultとしてsequenceを消費する。採取nodeは出荷catalogの3 IDだけを受けるため、1 userの行数も最大3に固定され、全表scanや別cleanup jobを要しない。旧Gatewayは再起動時にcooldownを失ったが、移管後は再起動しても残り最大2秒を維持する。この差は連打抑制を迂回させないfail-closed側の変更として受入試験へ固定する。

### 2.4 アイテムカタログ

Progressがitem判定の正本となり、共有domainの検証器で`items.json`を解釈する。全itemへ次を明示する。

```text
id, definitionVersion, category, equipSlot?, maxStack, buyPrice, sellPrice, tradable
```

既存項目の`definitionVersion`は1。既存取引実証との互換範囲として`potion_small`だけを`tradable=true`にし、他項目を勝手に取引可能にしない。正本上限は出荷`items.json`に合わせ、`potion_small=10`、`slime_jelly=20`、`archer_feather=20`、`guardian_core=10`とする。取引の固定`PotionMaxStack=99`を削除し、提示と受取容量をitemごとのversion、`tradable`、`maxStack`で検証する。

item catalog全体に単調増加する`catalogVersion`を持たせる。最終cutoverの`catalogFingerprint`は`progress-catalog-bundle-v1`をdomainとし、正規化した全item/recipe、全quest/objective、全skill/parent/loadout規則のcomponent hashを固定順・UTF-8長さ付きで再度hash化した値とする。Stage 2のitem-only fingerprintを最終cutover値として扱わない。Progressはsessionとsnapshotへitem catalog versionとbundle fingerprintを返す。Gatewayの表示用3catalogは同じbundle fingerprintでなければ入場前に拒否し、判定には使わない。artifactごとに別ファイルを複製せず、build時に同じ正本を配置してfingerprint試験で固定する。`RewardCatalog`も各dropのitem ID、definition version、max stackをItem componentと照合し、不一致ならProgressをreadyにしない。

起動時に未知item、未知version、0以下または`maxStack`超過のstack、装備分類不一致を検出した場合、Progressをreadyにしない。旧JSONの上限超過stackは、元slotの先頭chunkに元slot・occurrence 0の決定UUIDを割り当てる。追加chunkは元slot昇順、occurrence昇順で処理し、旧JSONで未使用のslotを番号昇順に割り当てる。追加chunkのUUID入力にはtarget slotではなく元slotとoccurrenceを使うため、他stackの配置でIDが変わらない。24slotへ収まらなければ切捨てず移行を停止する。

### 2.5 Quest、Skill、Compendium

```sql
player_quest_summary(
  user_id text primary key references player_root,
  claimed_experience bigint not null check (claimed_experience >= 0)
)
player_quest(
  user_id text not null references player_root,
  quest_id text not null,
  status smallint not null,
  primary key(user_id, quest_id)
)
player_quest_objective(
  user_id text not null,
  quest_id text not null,
  objective_index smallint not null,
  objective_count integer not null check (objective_count >= 0),
  primary key(user_id, quest_id, objective_index),
  foreign key(user_id, quest_id) references player_quest on delete cascade
)
player_learned_skill(
  user_id text not null references player_root,
  skill_id text not null,
  primary key(user_id, skill_id)
)
player_skill_loadout(
  user_id text not null references player_root,
  slot_no smallint not null check (slot_no between 0 and 5),
  skill_id text null,
  primary key(user_id, slot_no)
)
player_discovered_item(
  user_id text not null references player_root,
  item_definition_id text not null,
  definition_version integer not null,
  primary key(user_id, item_definition_id, definition_version)
)
enemy_kill_count(
  user_id text not null references player_root,
  enemy_id text not null,
  kill_count integer not null check (kill_count between 1 and 1000000000),
  primary key(user_id, enemy_id)
)
```

`claimed_experience`は旧DTOと同じユーザー単位の受取済み累計で、Statusの経験値とは別の監査用値である。クエスト報酬受取はquest status、claimed累計、Status経験値、level、skill point、revision、操作結果を同じTXで確定する。スキルcooldownは従来どおり保存しない。

共有domainから抽出した各serviceのuser dictionaryをProgressのsingleton正本にはしない。各requestはuser lock取得後、同じDB TXから独立した`PlayerAggregate`へ全対象rowをloadし、そのaggregateだけへ純粋な規則を適用してpersistする。COMMIT後もaggregateを次requestの正本として保持せず破棄する。応答snapshotはそのTXで確定する値から作る。例外やCOMMIT失敗で破棄されたaggregateが、同一processの次requestや別requestから見える経路を作らない。

## 3. サービス間契約

### 3.1 セッションとsnapshot

通常セッション登録は取引と同じ`session_epoch`を発行し、command epochと次sequenceを返す。新規契約は`Seamless.Progression`名前空間に置く。

```csharp
NormalSessionRequest  { ProtocolVersion, UserId, AuthSessionId,
                        GatewayInstanceId, RoutingOwnerFencingToken, ConsumerClaimId }
NormalSessionResponse { Outcome, SessionEpoch, CommandEpoch, NextSequence,
                        ConsumerEpoch, CatalogVersion, CatalogFingerprint, PlayerSnapshot? }
PlayerQueryRequest    { ProtocolVersion, UserId, SessionEpoch, QueryKind }
PlayerQueryResponse   { Outcome, CatalogVersion, CatalogFingerprint, PlayerSnapshot? }
```

remote-progress clientで使うAuth token versionは、AuthServerが暗号学的乱数のUUID `AuthSessionId`を署名payloadへ含む版に固定する。同じtokenのtransport再接続は同じIDを使い、明示logoutまたは新規loginは新しいIDを発行する。Gatewayはtokenの署名、有効期限、user IDを検証してからIDだけをProgressへ渡し、raw token、signature、共有秘密をProgress、DB、logへ渡さない。旧token versionはremote-progress modeへ入場させない。

`PlayerSnapshot`は`UserId`、`ProgressRevision`、Status、wallet、UUID付きinventory stacks、UUID付きequipment、questsとobjectives、learned skills、6枠loadout、discovered items、enemy kill countsを持つ。配列順を固定し、保存結果hashと試験比較を決定的にする。読み取りも有限dispatcherと同じuser advisory lockを通し、複数表の混在revisionを返さない。

未登録ユーザーの既定値は、通常session登録TXでroot、Status、wallet、通常開始所持品を一度だけ作る。通常開始値は出荷カタログのGold 100、`potion_small` 3個である。既存取引proofのrootはGold 100、5個を持つため、通常session登録で再seedしない。旧`player_progress`行があるユーザーも自動seedせず、`LegacyMigrationRequired`で拒否する。

取引proofのsession登録によるGold 100、potion 5個のseedはisolated proof modeだけに限定する。canonical modeでは取引endpointが未知userを作成せず`PlayerNotInitialized`で拒否し、通常sessionが先にrootを作る。Stage 5のGatewayは通常session確定後にだけ取引を有効化する。これにより通常userが取引APIを先に呼んでproof seedを得る経路を残さない。

### 3.2 通常command

```csharp
NormalProgressCommandEnvelope {
  ProtocolVersion, UserId, SessionEpoch,
  Command: { CommandEpoch, Sequence, ExpectedProgressRevision,
             Operation, SlotIndex, Count, ItemId, RecipeId,
             EquipmentSlot, QuestId, SkillId, LoadoutSlot,
             CharacterClass, GatherNodeId }
}
NormalProgressResponse {
  Outcome, Recorded, CommandEpoch, NextSequence,
  ProgressRevision, ChangedDomains[], PlayerSnapshot?, Message
}
```

操作名は`UseItem`、`DiscardItem`、`Craft`、`Gather`、`Equip`、`Unequip`、`Buy`、`Sell`、`SetCharacterClass`、`AcceptQuest`、`AbandonQuest`、`ClaimQuestReward`、`UnlockSkill`、`AssignSkillLoadout`に固定する。不要なfieldが設定された入力もhashへ含め、同じ意味に正規化して別入力を同一扱いしない。文字列はUTF-8 byte length prefix、整数はbig-endian固定幅でhash化し、先頭に`normal-progress-command-v1`のdomain discriminatorを含める。

既存`command_epoch.last_sequence`は取引と通常操作で共有し、ユーザーの全操作を一列に並べる。結果payloadの型衝突を避けるため、取引の`command_result`へ`NormalProgressResponse`を書かない。

```sql
normal_command_result(
  user_id text not null,
  epoch bigint not null,
  sequence bigint not null,
  input_hash text not null,
  operation text not null,
  outcome text not null,
  payload jsonb not null,
  created_at timestamptz not null,
  primary key(user_id, epoch, sequence),
  foreign key(user_id, epoch) references command_epoch
)
```

取引と通常commandは、自分の結果表を読む前後に相手側の同じ`user_id,epoch,sequence`も確認する。相手表に存在すれば`IdempotencyConflict`とし、異なるresponse型としてdeserializeしない。新規実行時は両表に結果が無く、`sequence == last_sequence + 1`の場合だけ業務判定する。通常結果のINSERT、状態更新、`last_sequence`更新を同じTXに入れる。これにより同じsequenceを両domainが消費できない。

`ExpectedProgressRevision`不一致は、保存済み同一commandの再生を確認した後に`StaleRevision`としてdurable rejectionにする。業務拒否も結果を保存してsequenceを消費する。`Unavailable`、`Busy`、入力形式不正、session/service-generation失効は保存せず、状態を変えない。

`UserCommandDispatcher`は同時利用者数ではなく、実行中または直近に操作したuserの短命gateだけを保持する。`MaximumTrackedUsers=1024`の現行実装はidle gateを削除しないため、起動後1024人を一度でも処理すると以後の新規userを永久に`Busy`にする。この挙動を切替前に廃止する。tracked gate上限は32,768、process全体のrunning action上限は128、runningを含むpending上限は1,024、user単位上限は現行8とする。最初にglobal pending枠、次に同一user gateのleaseとuser pending枠を確保し、user semaphore、global running枠の順に待つ。全待機は同じ3秒deadlineの残時間を使い、内部deadline超過だけをaction開始前の`Busy`へ変換する。caller cancellationは取消として伝播し、action開始後は既存caller cancellation tokenをそのまま使う。`Busy`は保存結果を作らず同じkeyで再試行できる。

各gateはlease/reference countとretired状態を同じglobal lockで管理し、active lease countが0かつmonotonic clockでidle開始から10秒を超えたinstanceだけを辞書から外す。この保持はCreateTradeの現行10秒fenceとmutation tokenの回復時間を退避で短縮しないために必要である。release時のidle candidateはgateごとに最大1件とし、新規gate作成時またはtracked上限到達時に有限件だけ走査する。追加・削除と`Dictionary.Count`参照を同じglobal lock内に置いて上限を正確にし、lock-freeなcollection count snapshotを競合時のadmission判定に使わない。辞書から得たgateはlease取得と同一entry確認に成功した場合だけ使い、retireとの競合時は再取得する。retire済みかつlease 0になるまでsemaphoreを破棄しない。`TryAcceptMutation`は辞書を再検索せず、`RunAsync`がactionへ渡すlease context経由で同じgateのlimiterを使う。小さい注入上限と`TimeProvider`でretire/acquire競合、queue timeoutとcaller cancellation、rate limit保持、global pending/running/trackedの上限不変を固定し、30,000 distinct userの順次arrivalとidle退避後の再admissionを試験する。この試験は同時30,000 requestや30,000 CCU性能保証ではない。

### 3.3 Zone由来event

クライアントcommandとserver eventを同じpayload型へ混ぜない。

```csharp
ProgressServerEventEnvelope {
  ProtocolVersion, EventId, EventKind, UserId, SessionEpoch,
  PlacementId, EventSequence, ZoneId, TransferId, EnemyId
}
ProgressServerEventResponse {
  Outcome, Recorded, EventId, ProgressRevision,
  ChangedDomains[], PlayerSnapshot?
}
```

`EventKind`はこの移管では`EnemyKilled`と`ZoneVisited`だけである。hashにはevent domain、全field、認証済み送信元Zone IDを曖昧性のない形式で含める。`ZoneVisited`はprewarmでは発行せず、UUID値として`EventId == TransferId`を必須にし、transfer確定時の安定した`TransferId`を一度だけ使う。不一致は状態とresultを保存しない入力拒否とする。`EnemyKilled`は経験値、level、skill point、kill count、quest objective、drop、drop item discoveryを一つのTXで確定する。`ZoneVisited`はvisit quest objectiveとrevisionを一つのTXで確定する。再送、hash conflict、service-generation fence、結果照会はkill reward基盤と同じ規則にする。

client sessionの現在値だけでdurable server eventを失効させない。Progressは次のplacement履歴を持つ。

```sql
player_zone_placement(
  user_id text not null references player_root,
  placement_id uuid not null,
  session_epoch bigint not null,
  zone_id text not null,
  zone_name text not null,
  state text not null check(state in ('Prepared','Active','Closed')),
  final_event_sequence bigint null,
  close_reason text null check(close_reason in ('Sealed','PreparedCanceled')),
  check((state='Closed') = (final_event_sequence is not null and close_reason is not null)),
  primary key(user_id, placement_id)
)
create unique index one_active_zone_placement_per_user
  on player_zone_placement(user_id) where state = 'Active';
```

Zone参加前にplacement登録をProgressへCOMMITし、Zoneはplacementごとに`EventSequence`を1から単調増加させてoutboxへ保存する。transferではdestinationを`Prepared`として作り、sourceのseal後に同じuser lock/TXでsourceを`Closed`、destinationを`Active`へ変える。切断では旧Zoneが新規event発行を止め、発行済み最大sequenceを耐久化してから、Progressへ`Closed`と`final_event_sequence`をCOMMITする。active placementの認証済みZone eventと、closed placementで`EventSequence <= final_event_sequence`の再送を受け付ける。現在の`session_epoch`が後から進んでも、event作成時のplacement、session、Zoneの組が履歴と一致すれば処理できる。closed後の上限超過event、別Zone、別sessionの組はdurable rejectionとして記録しACKできる。DB断中は新placementへゲーム参加させず、旧outboxを保持する。

`NormalRegisterSession`は最初に永続`session_registration(user_id, session_id, session_epoch)`を同じuser lock下で読む。認証済みAuth session IDが既存rowとcurrent root epochに一致すれば、open placementがあっても同じepochとsnapshotを返すidempotent resumeにする。別GatewayまたはGateway再起動は、再認証で得た同じAuth session IDをProgressへ渡してこのrowからepochを復元し、client指定epochやRedis ownerを正本にしない。既存rowがcurrent epochと違えば`SessionExpired`にする。未登録の新しいAuth session IDだけが新session作成であり、PreparedまたはActive placementが0件の場合だけsession epochを進める。open placementがあれば`PlacementDrainRequired`としてepochを変えない。

通常のtransport再接続はidempotent resume後にGateway routing ownerだけを付け替え、同じprogress session epochとplacementへ戻す。新sessionへ移るときは、旧Zoneの新規操作停止、durable outbox seal、旧session epochによる`ClosePlacement(final_event_sequence)`のCOMMIT、session epoch更新、destination `Prepared`の順を崩さない。同時register/closeはuser lockで直列化する。

`CancelPreparedPlacement`は認証済みGatewayが同じuser、current session epoch、一致するplacement/Zoneを指定し、stateがPreparedで、そのplacementのevent resultが0件の場合だけ、同じuser lock/TXで`Closed`、`final_event_sequence=0`、`close_reason='PreparedCanceled'`へ変える。rowは削除せず履歴を残す。同じrowへの再送は検証済みOkにし、Active、通常seal済みClosed、別user/session/placement/Zoneは拒否する。Prepared中のZoneはgameplayとevent発行を開始しない。既存Closed rowはadditive migration時に`close_reason='Sealed'`として明示backfillし、以後Closedだけreasonとfinal sequenceを必須にする。cancel後はopen placementが無いため新Auth sessionを作成できる。

Zone processが停止してもdurable outbox storageへ到達できる場合は、旧Zone generationをfenceしたrecovery workerだけがstorageを排他的に開き、seal、保存済みeventの再送、terminal ACK、`ClosePlacement`を同じ順で完了する。storage自体を失ってfinal sequenceを証明できない場合は自動close、session更新、新Zone参加を行わず、復元または明示した災害復旧判断を待つ。旧placementを未sealのままcurrent sessionだけ進める互換経路は作らない。この境界では到達不能outboxからのlossless復旧を主張しない。

`zone_id`は認証済み送信元とplacementの照合に使い、`zone_name`はQuestのvisit対象に使う。GatewayはPrepared登録時にregistryの認証済み`ZoneConnection`から両方を固定し、client指定値を採用しない。`ZoneVisited`は同じTXでplacement rowの`zone_name`を読み、event payloadの名称をQuestへ渡さない。

既存`reward_event_result.payload`は`KillRewardResponse`として保存済みなので、表へ`event_kind text not null default 'EnemyKilled'`、`response_kind text not null default 'KillRewardResponse'`、`response_version integer not null default 1`、`placement_id uuid null`、`event_sequence bigint null`をadditive migrationする。`placement_id is not null`のrowに`unique(user_id, placement_id, event_sequence)`のpartial unique indexを作り、v2 server eventでは両fieldを必須にする。同じplacement sequenceを別EventIdで再適用できない。既存rowはv1としてそのまま再生し、旧kill endpointはv1以外を別型へdeserializeしない。新server eventは`response_kind='ProgressServerEventResponse'`、`response_version=2`で保存する。同じEventIdは表全体で一意とし、別endpoint、別kind、別versionの再利用はhash照合で`IdempotencyConflict`にする。

`progress_cutover_state=Ready`では旧kill endpointの保存済みv1 resultだけを同一応答として再生し、未記録EventIdの新規v1 mutationは非再試行の`LegacyProtocolDisabled`で拒否する。新規v1を許すのは明示したisolated proof modeだけである。result照会はReady gateより先に同じuser lock/TX内で行い、移行後も既存v1 replayを壊さない。

新規v2 server eventも保存済みresultを先に再生し、未記録eventは`progress_cutover_state=Ready`の場合だけ実行する。table/row欠落、`Legacy`、`Importing`、DB errorは`Unavailable`としてresultを保存せず、ZoneへACKしない。runtimeはuser lock下でcutover rowをplain `SELECT`し、row lockを取らない。Readyは不可逆であり、COMMIT済みMVCC stateだけを読むことで、cutover `FOR UPDATE → user lock`とruntime `user lock → cutover read`のdeadlockを避ける。

## 4. 実装段階

### Stage 1: 共有domain抽出

Gateway内の純粋なItem/Inventory/Status/Quest/Skill/Compendium規則とcatalog parserを、挙動を変えず共有projectへ移す。既存単体試験を同じfixtureで通す。この段階では保存先・ネットワーク・起動設定を変えない。

### Stage 2: canonical inventoryと通常command API

1. 共有ItemCatalogへ`definitionVersion`と`tradable`を追加し、出荷JSONへ全値を明記する。
2. `player_equipment`、`normal_command_result`を追加し、撃破報酬のStatus列名と職列を正本形へmigrationする。
3. 共有InventoryServiceがUUIDをImport/Export、stack分割、equip/unequipで保持するよう拡張する。
4. ProgressへItemCatalogを注入し、取引の固定stack上限と固定tradable判定を共有定義へ置換する。
5. `PlayerProgressService`とquery/command HTTP endpointを実装し、全inventory操作を一括して移す。`Gather`はnode IDから共有Gather定義を引き、クライアント指定のitemや数量を信用しない。`Craft`、`Gather`で既存仕様上itemを初取得した場合、inventoryと`player_discovered_item`を同じTXで確定する。現行挙動どおり`Buy`だけでは発見扱いにしない。
6. 実PostgreSQL試験で全操作の成功・拒否、stack ID保持、inventory/equipment二重所属拒否、上限、満杯、競合、再送、hash衝突、session/generation fence、強制rollback、rollback後の同一process再読込、再起動、取引との相互可視性、item発見の原子性を確認する。Gatherは同時要求の一方だけが成功し、再起動後も最大2秒の期限を維持し、故意のrollbackでcooldown、asset、discovery、resultが全て戻ることを確認する。

Stage 2ではGatewayから新APIを呼ばず、通常ゲームの正本を切り替えない。

### Stage 3: Quest、Status、Skill、撃破イベント

通常commandの職、quest、skill操作を共有domainで実装する。撃破はクライアントcommandにせず、認証済みZone由来の`EnemyKilled`として扱う。Progress側の敵・quest・item catalogから経験値、目的進行、撃破数、drop、item discoveryを決め、同じTXで確定する。`ZoneVisited`もdestination Zone由来のdurable eventとしてvisit quest objectiveを更新する。既存の撃破報酬基盤を拡張し、別資産経路を作らない。

`SkillExecutionCoordinator`のうち、unlockとloadout変更はProgress commandへ移す。スキル実行のpending相関、実行可能判定、cooldownは非永続combat stateとして現在のActive Zoneへ移し、Progress snapshotで確定済みのlevel、learned skill、loadoutをZoneへ同期して判定する。Gatewayにはpacket中継だけを残し、`SkillService.CanUse/Use`を呼ばせない。skill実行は永続mutationではないためDB COMMITを待たず、Zoneの実行結果後にだけ成功表示する。

Zone transferは実行中pendingが成功、失敗、または現行3秒timeoutのterminal状態になるまで有限時間だけ完了を待ち、未確定pendingを黙って捨てない。sourceはplacementをsealすると、新規skill実行を拒否する。skill IDごとのcooldown期限、runtime generation、source placement IDを署名付きhandoffへ入れ、destinationが`Prepared`中にimportしてACKした後だけplacement切替TXをCOMMITする。destinationは新しいruntime generationとActive placementが一致する場合だけ実行を受け、sourceは切替後の旧generationで拒否する。cooldownは現行同様にDBへ永続化しないためZone process喪失では失われるが、正常なZone移動ではhandoffによって維持する。この境界とpending drain、handoff改ざん、重複ACK、旧generation拒否を統合試験で固定する。

### Stage 4: 旧JSONの明示import

```sql
legacy_player_import(
  user_id text primary key references player_root,
  source_identity_sha256 text not null,
  source_revision bigint not null,
  source_payload_sha256 text not null,
  imported_progress_revision bigint not null,
  imported_at timestamptz not null
)
progress_cutover_state(
  id smallint primary key check(id=1),
  state text not null check(state in ('Legacy','Importing','Ready')),
  source_manifest_sha256 text null,
  updated_at timestamptz not null
)
```

旧writerの停止はrunbookだけに依存しない。import manifestへ全legacy store（PostgreSQL接続先またはSQLite絶対path）を列挙し、importerはsnapshot採取前に各storeへ一方向のwrite fenceを設置する。旧PostgreSQLにはsingletonの`legacy_progress_cutover`行と、frozen時に`player_progress`のINSERT/UPDATE/DELETEを拒否するtriggerを、対象表の排他lock下で同一TXに作る。各SQLiteにも同じmarker表と拒否triggerを`BEGIN IMMEDIATE`下で作る。triggerは旧binaryの`Save`にも効くため、markerを知らない実行中プロセスもfreeze後の次回書込に失敗する。全storeのfreeze確認後にだけmanifest hashを確定し、importへ進む。freeze解除は`Ready`前の明示rollback commandだけに許可し、`Ready`後はtoolからも拒否する。

切替artifactではlegacy store設定を受け付けず、manifest外のstore path/接続先が無いことを構成検査する。ただし、管理外の複製DBや新規pathへ過去binaryを手動で向ける行為まではアプリだけで防げない。完了判定は、列挙済み全storeのDB trigger fence、cutover artifactからのlegacy writer除去、配置先の旧binary撤去を合わせた範囲とする。

importerは旧`PlayerProgressSnapshot`を既存版規則で読み、catalog、上限、重複slot、quest目的数を検証する。Quest状態と目的達成の対応、同時Active上限、Skillの全root・親子関係・loadout一意性もcanonical aggregateと同じ規則で検証する。6枠未満の旧loadoutだけは末尾を空文字でpadする明示変換とし、変換前後の長さをplanへ記録する。readerは返却前に件数、単一・合計payload byte、user IDの文字数・UTF-8 byte数をDB aggregateで検査し、上限超過を読み込まない。legacy資産IDは固定namespace UUIDに対し、`legacy-progress-asset-v1`、location domain（inventory/equipment）、user ID、source revision、元slot、item ID、occurrenceを、UTF-8 byte length prefixとbig-endian固定幅で符号化してUUIDv5相当で生成する。同じ入力は再実行時も同じIDになり、locationや可変長fieldの連結衝突は起きない。

`inspect`はsource kind/identityとuser ID、revision、payload byte数、payload SHA-256を束縛する`SourceManifestSha256`を出す。PostgreSQLのsource identityはpasswordを含めず、接続先、role、明示search pathに加え、snapshot TX内で解決したcurrent userと`player_progress`の実schemaをhash入力にする。`dry-run`は各catalogを上限付きで1回だけbyte snapshot化し、その同一bytesをparserとraw SHA-256の双方へ渡す。さらに検証issue、明示変換、分割後の元・target slot、item、quantity、occurrence、UUIDを長さ付きで束縛する`PlanSha256`を出す。Stage 4Bのapplyは同じcatalog artifactからplanを再計算し、全source fenceがsnapshot前後とReady直前に有効で、両hashがレビュー済みartifactと一致する場合だけ書き込む。readerのrecord件数と合計payload byte上限はsourceごとに再適用するだけでなくbatch全体にも適用し、次sourceには残量だけを許可して全sourceの同時保持量を同じ上限内に収める。全userを取引と同じadvisory lock namespaceで直列化し、`Legacy → Importing → canonical全行とmarkerの読戻し検証 → Ready`を単一PostgreSQL TXで確定する。同じbatch hash、revision、payload hash、marker、canonical状態の再実行だけをno-opにし、異なるhashまたはmarker、markerなしの既存canonical userはhard conflictとして全体をrollbackする。Stage 4B coreはCLIからfreeze/apply/Readyを実行せず、その接続と実source操作は別段階で行う。

import markerなしで既にcanonical取引・報酬状態がある同一userは自動mergeしない。資産の由来を選べないためhard conflictとして全体dry-runを失敗させる。proof用userを除外する場合も明示manifestへ記録し、暗黙削除しない。

#### Stage 4C: freeze、apply、復元CLI

既存inspect、dry-runの引数とread-only動作を維持し、review済み全sourceをSourceManifestSha256、PlanSha256、catalog identity、source identityで束縛したstrict JSON cutover planを入力にする。artifactはprotocol version、operation ID、canonical target identity、batch hash、3 catalogのfile参照とraw hash、catalog identity、sourceごとの論理ID、store kind、秘密値を含まない接続参照、両hashを持つ。PostgreSQL connection stringはartifactへ書かずsourceごとの環境変数名で参照し、targetは`PROGRESS_POSTGRES_CONNECTION_STRING`だけを使う。SQLite pathとcatalog pathは正規化した絶対pathを束縛する。unknown/duplicate field、重複source、上限超過、artifactとCLIの接続指定混在を拒否する。

複数storeをまたぐ操作の競合をDBで止めるため、明示schema migrationでtargetへ次のsingleton tableを先に作る。freeze/applyはDDLを実行せず、初回freezeがこのtableへoperation rowを追加する。`cutover_plan_sha256`は自身のhash fieldを除くstrict JSONの意味fieldをfield順、長さ付きでhash化し、空白やproperty順の違いには依存させない。

```sql
progress_cutover_operation(
  id smallint primary key check(id=1),
  operation_id uuid not null,
  phase text not null check(phase in
    ('Freezing','Frozen','Applying','RollingBack','RecoveryRequired','Completed','RolledBack')),
  target_identity_sha256 text not null,
  batch_manifest_sha256 text not null,
  cutover_plan_sha256 text not null,
  updated_at timestamptz not null
)
```

freezeとrollback-freezeは専用target connectionで`pg_try_advisory_lock(hashtextextended('legacy-progress-import-cutover',0))`を取得し、preflightから全source操作、target最終phase確定までsession-level lockを保持する。取得できなければ有限時間内に`CutoverBusy`で終了し、待ち続けない。各sourceへ触る直前にも同じ専用connectionの生存とoperation phaseを検証し、connection喪失後にsource操作を続けない。全終了経路でunlockまたはconnection disposeする。applyは全処理が単一target TXなので同じkeyの`pg_try_advisory_xact_lock`を使い、session-level lock中のfreeze/rollbackと競合すれば状態へ触らず`CutoverBusy`にする。

freezeはartifactに固定したoperation IDを使い、上記target advisory lock、cutover row `FOR UPDATE`、operation rowの順で、Legacy、import marker 0件、競合operationなしを確認して`Freezing`を確定してからsourceへ触る。同じartifactとoperation IDだけが中断操作を再開でき、別artifactは拒否する。`RolledBack`後に修正版planで新operationを始める場合は、同じtarget lock下で全sourceが実write probeに成功するLegacy、targetがLegacy、import marker 0件であることを再確認してsingletonを新operationへ置換する。全source確認後に同じtarget lock順で`Frozen`へ進める。applyは同じoperationが`Frozen`であることをStage 4B importerの単一TX内で確認し、`Applying`、`Importing`、全user advisory lock、canonical保存と検証、Ready、`Completed`を同じCOMMITへ入れる。rollback-freezeは同じ順で`RollingBack`を先に確定するため、applyと同時進行しない。runtimeはuser lock下でcutover stateをplain `SELECT`し、cutover row lockを取らないので、この`cutover row → user lock`順との循環待機を作らない。

freezeは、最初に全sourceとcanonical target identityをpreflightし、targetがLegacyかつimport marker 0件であることを確認してから、各sourceをLogicalIdのordinal昇順にfenceする。coordinatorは入口でsource一覧をimmutable snapshotにし、同じ順序をjournalとfenceの双方で使用する。重複LogicalIdと重複物理SourceIdentityは拒否する。これは承認済みJournalの順序契約へ合わせたSol代行プランナーの2026-09-11決定であり、target singletonの排他session lockを全source操作中に保持する。PostgreSQLはACCESS EXCLUSIVE、SQLiteはBEGIN IMMEDIATEの同一TXでmarker table、marker row、triggerを確定し、COMMIT後にINSERTと既存行のUPDATE/DELETEをrollback probeして全操作が期待した理由で拒否されること、source identityと両hashがreview値のままであることを確認する。全sourceの確認完了前にapplyへ進まない。

複数storeのfreezeは単一TXにできないため、journalは秘密値やconnection stringを含めない。headerとsourceごとのrecordは、連番、UTF-8 payload byte長、直前record hash、payload、record SHA-256でframeしたappend-only形式にし、1 recordごとにOS bufferとdiskをflushする。新規journalは`CreateNew`で作り、再開時だけ既存journalをstrictに読む。末尾の未完frameは確定recordとして扱わず、同じoperationのDB marker、実write probe、identity/hashから再構成して再開時に新しい完全recordをappendする。途中の破損、hash chain不一致、連番欠落は自動補正せずexit 3にする。途中失敗、process停止、commit結果不明では自動unfreezeせず、targetへ到達できればoperationを`RecoveryRequired`にし、到達不能でもjournalを復旧根拠として残す。statusがtarget operation、DB marker、実write probe、identity/hashから状態を再構成する。同じplanのfreeze再実行は既に正しくFrozenのsourceを検証済みno-opとし、Legacyのsourceだけを続行する。異なるplan/hash、no-opまたはdisabled trigger、manifest外source、target identity不一致は停止する。旧Gatewayと新規Progress mutation endpointはpreflight前から全sourceのfreeze完了またはrollback完了まで停止したままにする。技術fenceにより別CLI操作も拒否する。

applyだけがStage 4B importerを呼ぶ。全sourceのFrozen確認とplan再計算を再度行い、単一canonical TXでLegacyからImportingを経てReadyを確定するため、独立したready commandは作らない。通信断でCOMMIT結果が不明なら同じartifactとoperation IDを再実行し、厳格Ready/Completed no-opまたはLegacy/Frozenからの再試行で収束させる。実行後もlegacy fenceは外さない。Ready、Completed、marker、hash、canonical全snapshotを検証したstatusだけを成功artifactとして出す。

rollback-freezeは、同じtarget identityのcutover stateがLegacy、operationが同じartifactのFreezing、Frozen、RecoveryRequiredまたはRollingBack、source manifestがfrozen journalと一致し、import markerが0件の場合だけ許可する。初回だけoperationを`RollingBack`へ変え、同じoperation ID、plan、journalによる`RollingBack`再実行は途中sourceから再開する。targetがUnavailable、tableまたはrow欠落、Applying、Importing、Completed、Ready、identity/hash不一致なら何も解除しない。許可後は各sourceで排他TXを取り、期待したfenceだけを外してmarkerをLegacyへ戻し、COMMIT後に旧writerのINSERTと既存行UPDATE/DELETEが成功するrollback transactionで解除を確認する。複数sourceの途中停止はjournalとstatusから同じrollbackを再開し、全source確認後にoperationを`RolledBack`へ変える。全sourceがLegacyと確認されるまで旧Gatewayを再起動しない。Ready後のunfreezeとcanonical dataの逆変換はこのCLIの対象外である。

CLIは`status|freeze|apply|rollback-freeze --plan <strict-json> --journal <path> [--output <new-file>]`に固定する。成功または検証済みno-opはexit 0、validation/conflictは1、usageは2、部分確定、commit結果不明、復旧待ちは3とする。statusはread-onlyで、全状態が一意に確定できなければexit 3にする。標準出力とerrorはcodeと秘密を含まない要約だけにし、機械判定artifactは指定時だけ`CreateNew`で作って上書きしない。

実装は順番を固定して分ける。Stage 4C-1はLegacy projectの`CutoverPlanArtifact`、`CutoverOperationSchema`、append-only journal、fence/status/rollback coordinator、既存`LegacyWriteFenceSql`のunfreeze SQL、`CanonicalProgressImporter`のoperation claim検査と実SQLite/PostgreSQL試験を所有する。既存inspect/dry-runのCLI入口は変更しない。Stage 4C-2は4C-1承認後に`Program.cs`とCLI process試験だけを変更し、status、freeze、apply、rollback-freezeをcoreへ接続する。Stage 4C-3は別担当がProgress runtimeのcanonical modeへReady gateとoperation guardを接続し、保存済みresult replayを先に行いつつ新規mutationをReady/Completedだけに制限する。CLIとruntimeでDDL文字列を重複定義しない。各段階を別レビューし、実sourceへは試験DB以外で実行しない。

#### Stage 4C-0: canonical schema migration

canonical targetのDDL正本は`backend/Shared/ProgressCanonicalSchema.cs`に置く。SchemaVersion 1はStage 4C開始時点で統合・承認済みのbase progression、trade、normal、placement、server event、player progress outbox、import marker、cutover state/operation、`progress_schema_state`をfresh schemaとして一括定義する。Stage 5のconsumer、Auth session metadata、Prepared cancel用`close_reason`はSchemaVersion 1へ先取りせず、Stage 5実装と同時にSchemaVersion 2の明示migrationとして追加・backfillする。Progress、Legacy migration、schema migration projectは同じsourceをcompile linkし、別のDDL copyを持たない。SchemaVersion 1 initializerで既存schemaを採用、補正、backfillしない。

新規`backend/gateway/ProgressSchemaMigration` projectは`status|apply`だけを提供し、target接続は`PROGRESS_POSTGRES_CONNECTION_STRING`から読む。`apply`はcutoverのexclusive session advisory lockを有限時間内にtry取得し、user relation、function、trigger、type、sequenceと`progress_schema_state`が存在しない空targetだけを受け付ける。既存unversioned schema、既存data、部分schema、別version、別fingerprintは拒否し、drop、adopt、repairを行わない。単一TXで完全DDLを適用し、同じconnectionからcatalog fingerprintを再計算してcompiled期待値と一致した後だけ、singleton `progress_schema_state(id=1, schema_version=1, schema_fingerprint, postgres_major=16, applied_at)`を保存してCOMMITする。COMMIT結果が不明な再実行はread-only `status`で厳格一致なら成功済みno-opへ収束し、部分一致や不一致は停止する。Stage 4Cのfreeze/apply/rollback CLIはこのinitializerを呼ばない。

fingerprintはPostgreSQL 16のfresh disposable DBへDDL正本を適用して生成し、object kind、schema、nameの順でsortしたlength-prefixed recordをhash化する。対象はcanonical object manifestに列挙した`trade_proof` schemaのtable、columnの型/null/default、primary/foreign/unique/check constraint、index、sequenceとownership、function定義、trigger定義とenabled stateである。空の既定`public` schemaだけは許容し、`trade_proof` manifest外または他schemaにあるextension非所有のuser objectは拒否する。`pg_catalog`、`information_schema`、extension所有のsystem object、OID、owner、tablespace、統計値、時刻、row data、接続秘密は含めない。期待object manifestとfingerprintは同じShared sourceへcompileし、別のchecked-in manifest fileは作らない。inspectorはmanifestで期待集合とunexpected objectを列挙し、全recordのfingerprintも照合する。catalogへ反映される定義変更は生成試験でpin不一致になる。空白やcommentだけのsource変更はcatalog fingerprintを変えない。`status`、Stage 4C preflight、Canonical runtime startupは同じread-only inspectorでversion、記録fingerprint、実catalog fingerprint、PostgreSQL major versionを照合する。

Canonical runtimeは起動時に実catalog全体を検査し、requestやhealthごとに全catalogを走査しない。起動後はschema state、cutover state、operation state、generationを軽量に確認し、request処理で定義/invariant違反を検出した場合はprocess-local schema failure flagを不可逆に立てる。以後のhealthは503、新規処理は`Unavailable`にする。外部DDLを許可する運用契約は持たず、変更は次のversioned migrationと再起動でだけ行う。

#### Stage 4C-3: Progress runtime mode

`PROGRESS_RUNTIME_MODE`は`IsolatedProof`または`Canonical`を必須とし、省略・未知値はlisten前にexit 78とする。process中にmodeを変更しない。`IsolatedProof`は既存trade、normal HTTP server API proofを従来のseed規則で実行できる隔離instanceであり、通常Gateway切替完了を意味しない。新規v1 rewardはさらに既存`PROGRESS_ISOLATED_REWARD_PROOF_MODE=true`を要求する。このreward flagをCanonicalで指定した場合はstartupを拒否する。v2 placement/server eventはIsolatedProofで公開しない。IsolatedProofも新規write TXの最初にcutover keyのshared advisory lockをtry取得し、`progress_cutover_operation`のsingleton rowが存在するDBではphaseを問わず新規writeとhealth readyを拒否する。tableがありrowが無いfresh proof DBは許可する。これによりfreezeがexclusive session lockを得た後にproof writeがcanonical targetへ入らない。隔離proofはcutover operation rowを持たない使い捨てDBだけで実行する。

canonical schemaは明示migrationだけが作成・変更し、singleton `progress_schema_state`へcompiled schema versionとDDL fingerprintを記録する。Stage 4Cとは別のversioned schema migration toolだけがcutover exclusive lock下でmigrationを適用する。Stage 4C freeze/applyはschemaを作成・補正せず、記録済みversion/fingerprintと必須table、column、foreign/check/unique constraint、indexの定義をPostgreSQL catalogから照合し、不成立ならsourceへ触る前に拒否する。Canonical起動では広い`ProgressDatabase.InitializeAsync`を呼ばず、schema DDL、ALTER、backfill、欠落row作成を行わない。既存`service_state`から新generationを取得する更新だけを許し、その前後にschema version/fingerprintと必須定義を検査して欠落・差異をlisten前exit 78にする。運用中にSQL invariant違反を検出したprocessはcatalog/schema failure flagを不可逆に立て、以後healthを503にする。IsolatedProofだけが従来のauto-initを使える。

`Canonical`はstartup時にDB generationと、cutover `Ready`、operation `Completed`、両rowのbatch hash一致をplain `SELECT`で確認し、不成立ならlisten前にexit 78とする。起動後もhealthと各新規writeで同じ状態を確認し、欠落、非Ready/nonCompleted、hash不一致、DB error、generation supersedeではhealth 503か非記録`Unavailable`にする。新規writeはcutover keyのshared advisory xact lock、user advisory lock、plain cutover/operation readの順に取り、freeze/applyのexclusive lockと競合した場合は状態へ触らず`Unavailable`にする。Canonicalの新規write対象はnormal sessionのseed/epoch、全normal command、trade sessionと全trade operation、placement prepare/activate/close/cancel、v2 event、consumer claim、outbox Ack/cleanupである。trade sessionは同じuser advisory lockを取り、既存rootだけを登録し、proof用Gold 100/potion 5をseedしない。通常sessionだけが未登録canonical userを通常開始値で作る。

Tradeの`GetTrade`と`GetActiveTrade`は期限失効を確定し、`AckOutbox`も更新するためwrite gateを通す。`GetOrOpenCommandEpoch`を呼ぶread pathもepochを更新するため除外しない。outbox Read、trade ReadOutbox、snapshotを返すGetTrade/GetActiveTrade、normal query、placement queryなど、保存済みexact result以外のreadもReady/Completedを要求する。保存済み`GetCommandResult`、normal result、v1 reward、v2 event resultの同一key replayだけはuser lockとgeneration検査後、cutover gateより先に返せる。Canonicalが非Readyのまま起動することはないため、これはReadyで起動したprocessが後からcutover row破損やDB状態異常を検出した場合の既存結果再生に限る。

### Stage 5: GatewayとZoneの切替

Gatewayへ明示的なremote-progress modeを追加する。このmodeでは旧`IPlayerProgressStore`、`PlayerProgressCoordinator`、`ProgressWriteQueue`を生成せず、session参加前にProgressからsnapshotを非同期取得する。DB unavailable、旧データ未移行、cutover state非Readyなら入場を拒否する。Gateway内の各serviceは表示・Zone同期用cacheとして、Progressが返した確定snapshotだけで置換する。

既存クライアントUIと操作結果の意味は維持するが、再接続後の結果照会に必要なcommand epoch/sequenceをrequest packetへ追加してprotocol versionを上げる。旧versionを入場させない。クライアントは1操作のkeyをterminal結果まで保持し、Gateway再接続後も同じkeyで照会・再送する。Gatewayが独自にkeyを採番してCOMMIT後に失う構成は採用しない。

各ユーザーは実行中1件、待機件数・byte数・待機時間に上限を持つ。別ユーザーは全体HTTP同時実行上限内で並列にする。Progress応答まではinventory、Status、Quest、Skill、activity log、combat statをクライアントやZoneへ送らない。`Recorded=true`の確定snapshotをcacheへ適用してから既存packet形式へ投影する。`Unavailable`または結果不明では後続mutationを止め、同じkeyの結果照会だけを許可する。楽観表示は行わない。

5E-C の Gateway command bridge は v2 の `SessionHello2Packet` だけを remote admission に受理し、旧 Hello や protocol 1 command を remote へ fallback しない。14 の通常操作は packet の `CommandEpoch`、`Sequence`、`ExpectedProgressRevision` と操作 payload を凍結して、session あたり一つだけ worker に渡す。結果不明は同じ key・同じ payload の再送以外を拒否し、Gateway が再採番または別 claim に置換しない。main loop は current peer、session reference、attempt generation、ownership fence、consumer tuple をすべて照合してから、より新しい snapshot を cache に置き、ChangedDomains の state packet、`ProgressTerminalPacket(RequestedSequence)` の順で送る。equal revision は完全一致だけを許可し、older snapshot は cache を更新しない。completion permit は terminal callback の終了まで保持する。

Zone eventが旧Gatewayへの再接続後に確定しても現在sessionが更新を失わないよう、成功した各progress revisionと同じTXで`player_progress_outbox`へuser/revisionのdurable invalidationを1件保存する。既存trade用`progress_outbox`は`trade_id`必須の配送契約を保ち、通常進行通知へ流用しない。有限batch dispatcherはRedisのcurrent session owner routingを配送先発見に使えるが、Redis通知だけを正本にしない。通知consumerの正本はcanonical PostgreSQLの次のrowにする。

```sql
player_progress_consumer(
  user_id text primary key references player_root,
  session_epoch bigint not null,
  auth_session_id uuid not null,
  consumer_epoch bigint not null check(consumer_epoch > 0),
  consumer_claim_id uuid not null,
  gateway_instance_id text not null check(char_length(gateway_instance_id) between 1 and 128),
  routing_owner_fencing_token bigint not null check(routing_owner_fencing_token > 0),
  claimed_at timestamptz not null
)
```

`ConsumerClaimId`は接続試行ごとのUUIDとし、canonical UUID以外を入力拒否する。Gatewayは既存`ISessionOwnershipStore`がAuth sessionのlease取得時に発行した単調増加`FencingToken`をclaimへ含める。`NormalRegisterSession`のidempotent resumeまたは新session確定と同じuser lock/TXでconsumerをclaimし、保存値より大きいrouting tokenだけが`consumer_epoch`をoverflow検査後に1増やしてownerを交代できる。同じrouting tokenはAuth session、Gateway instance、claim IDがすべて保存値と一致する再送だけを同じconsumer epochとして受け付け、低いtokenまたは同tokenの別claimは`ConsumerSuperseded`にする。これにより遅延した旧Gatewayのfresh claimが新ownerを奪い返さない。Gatewayは1回の接続試行で同じclaim IDをterminal応答まで保持し、`ConsumerSuperseded`後に別IDで再claimしない。このTXでclaim後のcurrent snapshotも読み、responseの`ConsumerEpoch`と一緒に返す。新Gatewayはこのsnapshotだけをcacheへ適用するため、claim直前に旧GatewayがACKしたrevisionも失わない。

Redisのownership leaseとcounterはclaim順序の証明を発行するだけで、Read/Ackを直接認可しない。counter stateが消失または巻戻ってProgress保存値以下のtokenしか発行できない場合、Gatewayはconsumerを自動resetせず入場をfail closedにし、Redis counterをcanonical DBの全保存済み最大tokenより大きく復元する明示手順を要求する。remote-progress modeではprocess再起動でcounterを失うin-memory ownership storeを使わない。

outbox Read/Ackはservice generationとgameplay session epochに加え、Auth session ID、consumer epoch、claim ID、Gateway instance ID、routing owner fencing tokenがcurrent consumer rowとすべて一致する場合だけ許可する。新claim COMMIT後は、同じgameplay session epochを使う旧GatewayのRead/Ackも`ConsumerSuperseded`になる。Redis ownerは配送先発見にだけ使い、ACK権限を与えない。current Gatewayは通知後にrevision付きsnapshotを再照会し、cacheとclientへ確定状態を適用してからACKする。snapshot設置前の通知はGatewayが有限bufferへ保持する。このconsumer claim、再接続race、bounded retry/retentionを実装するまではlate server eventのUI反映保証を主張しない。

outboxは`outbox_id uuid primary key`、`event_sequence bigserial unique`、`user_id`、`progress_revision`、`event_kind`、server eventだけに設定するnullable `event_id`、`created_at`、`delivered_at`を持ち、`unique(user_id, progress_revision)`で1 mutation revisionを1通知にする。Readは上記consumer fenceを検証してrevision順に最大64件、AckThroughRevisionは同じuser lock/TXで同じfenceと`ackRevision <= player_root.progress_revision`を検証し、1回最大256件を`delivered_at=clock_timestamp()`へ更新して残件有無を返す。Gatewayは残件があれば同じrevisionで反復する。未配達が1024件/userに達した場合、新規mutationは状態とresultを保存せずretryable `OutboxBackpressure`にし、Zone eventへACKしない。未配達行は削除しない。配達済み行は24時間保持し、`(delivered_at,event_sequence) where delivered_at is not null` indexから1回最大256件だけ削除する。

全writer一覧を機械的なhandler表で固定する。

| 領域 | Gateway入口 | Progress操作 |
|---|---|---|
| Status | class change | `SetCharacterClass` |
| Inventory | use/discard/craft/gather/equip/unequip/buy/sell | 同名command |
| Quest | accept/abandon/claim | 同名command |
| Skill | unlock/loadout assign | 同名command |
| Compendium item | craft/gather/killの副作用 | 元操作と同じTX |
| Kill bundle | Zone kill event | `EnemyKilled` durable server event |
| Visit quest | destination Zone transfer確定 | `ZoneVisited` durable server event |

旧実装のmutation methodをremote modeから呼ぶ参照が0件であることを静的試験で固定する。

Zoneは撃破ごと、transfer確定ごとにUUID event IDを一度だけ発行し、placement内のsequenceとともにローカル耐久outboxへpacketを保存してから対象処理を完了する。同じpacketをterminal ACKまで再送する。Gatewayは登録済みZoneとplacement履歴を検証して転送する。ProgressのCOMMIT済み結果またはdurable rejectionを受けた後だけGatewayがACKする。通信断・DB断・UnknownではACKしない。`ZoneVisited`の進行表示はACK済みsnapshot受信後に更新し、prewarmや未確定eventから更新しない。

Zone outboxは件数・byte数・最古時間に上限を持つ。上限到達前に新しい戦闘・採取の進行発生を停止し、保存前に敵消滅や成功表示を行わない。ACK削除も耐久化する。これを実装しない段階ではZoneプロセス停止をまたぐ報酬保証を主張しない。

### Stage 6: Gateway DB接続の除去と切替

ギルド永続化をProgressまたは専用外部service APIへ移し、Gateway起動時の`LoadGuildsAtStartup`を除く。remote-progress modeでGatewayプロセスに`PROGRESS_POSTGRES_CONNECTION_STRING`を渡さず、Npgsql/SQLite経路が作られないE2Eを追加する。

切替は保守停止で行う。

1. 旧Gatewayを全停止し、DB backupと全legacy storeを列挙したmanifestを作る。
2. importer dry-runを全件実行し、canonical既存状態との衝突、上限超過、未知定義を0件にする。
3. 各legacy storeへwrite fenceを設置し、実行中旧writerからの書込もDB triggerで拒否されること、freeze後snapshot hashが安定していることを確認する。
4. `progress_cutover_state=Importing`としてimportし、件数と意味的snapshotを全件比較する。
5. 比較成功後だけ`Ready`へ変更する。
6. legacy writerを含まないremote artifactだけを起動し、manifest外のstore設定を構成検査で拒否する。

`Importing`中は通常Progress APIを閉じる。`Ready`後に旧writerを再開しない。Ready前なら旧行を変更していないため旧構成へ戻せる。Ready後のrollbackは新規確定分を逆変換する手順が無い限り実行しない。

## 5. 完了試験

- 共有domainの既存fixture同値試験と全Gateway単体試験
- 全通常commandの実PostgreSQL成功・業務拒否・同一key再送・cross-domain key競合
- dispatcherのglobal pending 1,024、running 128、user pending 8、tracked gate 32,768の競合時上限、3秒timeoutとcaller cancellationの区別、retire/acquire race、30,000 user順次arrival後のidle再利用試験
- 取引、撃破、通常操作が同じwallet/stack/revisionを相互に観測する試験
- 全COMMIT対象への故意の例外で、状態と結果がともに0件rollbackされる試験
- 2 Gatewayで同一user順序、別user並列、Gateway停止後の結果照会
- DB停止中に成功packetが0件で、復旧後の同一keyが一度だけ確定する試験
- Zone outboxの再送、ACK前停止、再起動、容量上限による戦闘受付停止
- Zone transfer中のskill pending drain、cooldown handoff、重複ACK、旧runtime generation拒否
- DB停止中event保存、open placement中のsession更新拒否、復旧後の旧placement seal/close、session更新、新placement開始、旧outbox再送が一度だけ確定する試験
- 既存`KillRewardResponse` v1 rowの再生とv2 server eventの型分離、cross-kind EventId競合試験
- unrecorded v2 eventのLegacy/Importing/schema欠落拒否、Ready成功、保存済みreplay優先、`ZoneVisited`のEventId/TransferId不一致で結果・状態0件の試験
- placement sequence unique競合を一般500や無限再送にせず、決定的`IdempotencyConflict`へ変換する試験
- Active/Prepared placement中のsession epoch更新拒否、seal/Close後の更新、Gateway routing再接続でepoch不変、Zone停止後のdurable storage recovery、storage到達不能時の新Zone参加拒否試験
- Prepared cancelのClosed/sequence 0/reason保存、同一再送、Active・seal済みClosed・別user/session/placement/Zone拒否、event/result/outbox 0件、cancel後の新session作成試験
- Auth session UUIDの署名・再接続安定性・新login更新・旧token拒否と、raw token/signature/secretがProgress request、DB、logへ出ない試験
- 同じgameplay sessionで旧Gateway ACKと新Gateway consumer claimを競合させ、新claim snapshotが全確定revisionを含み、旧claim Read/Ackと新claim後に遅着した旧routing tokenのfresh claimが拒否され、同一claim再送が同じconsumer epochへ収束する試験
- Redis ownership counter消失・巻戻りで保存済みtoken以下のclaimとin-memory ownership storeによるremote mode起動をfail closedにする試験
- legacy importのdry-run、再実行、hash不一致、proof資産衝突、満杯・未知item停止
- PostgreSQL/SQLiteの実行中legacy writerがfreeze直後からDB triggerで拒否され、freeze後snapshotが変化しない試験
- Stage 4Cの全source preflight、部分freezeとjournal再開、末尾partial frame復元と途中hash chain破損停止、session advisory lock喪失停止、別plan競合、apply/rollback同時実行拒否、commit結果不明からの収束、RollingBack再開、Ready後unfreeze拒否、CLI processのexit code・非上書き・秘密値非出力試験
- schema migrationのfresh PostgreSQL 16適用、固定fingerprint、厳格status/reapply no-op、既存unversioned/data/部分schema拒否、constraint/index欠落、trigger無効化・no-op置換、catalog定義変更のpin不一致、COMMIT結果不明からの収束、秘密値非出力試験
- runtime mode省略/未知値とCanonical+reward-proof flagのlisten前exit 78、IsolatedProof互換、Canonicalのversioned schema非補正startup、Ready/Completed/hash health、全writeと保存済みexact result以外のoutbox/trade/snapshot read gate、stored result replay優先、trade read名operationの期限/epoch/outbox更新がgateを迂回しない試験
- remote modeでGateway DB接続0件、旧writer参照0件、通常入場前snapshot復元
- backend Release build、関連Unity EditMode、通常Auth→Gateway E2E、取引E2E

各StageはTerra実装とSol独立レビューを通し、指摘修正後に関連試験を再実行する。Stage 1から4の完了だけでは通常ゲームの正本を切り替えない。Stage 5と6の統合試験、import dry-run、比較結果が揃った後に切替可否を判断する。
