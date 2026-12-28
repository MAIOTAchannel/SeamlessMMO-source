# 起動設定と /metrics の照合索引

_Server と _Shared/Scripts の文字列リテラルを宣言元別に列挙する。共有 resolver にはクライアント用の設定も含む。実装時は Zone の呼出元が到達するものを有効にし、既定・優先順・無効値処理を宣言元と比較する。値は記録しない。

|宣言または使用元|引数・環境名|
|---|---|
|AdminWorldRuntime|`-adminWorld`|
|AgonesBridge|`AGONES_SDK_HTTP_PORT`|
|GatewayConnector|`-starterTownStage4InteractionTrace`、`-zoneIntId`、`-zoneName`、`SKILL_CATALOG_PATH`、`STARTERTOWN_GAMEPLAY_DIAGNOSTICS`、`ZONE_INT_ID`、`ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS`、`ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS`、`ZONE_OUTBOX_MAX_JOURNAL_BYTES`、`ZONE_OUTBOX_MAX_OLDEST_AGE_SECONDS`、`ZONE_OUTBOX_MAX_PENDING_EVENTS`、`ZONE_OUTBOX_MAX_PENDING_PAYLOAD_BYTES`、`ZONE_PERSISTENCE_WORKER_THREADS`（永続化スレッド数、1〜16、既定 4）、`ZONE_TRANSFER_HANDOFF_SECRET`|
|ZoneOutboxAdmissionCoordinator|`ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL`、`ZONE_OUTBOX_LEASE_ADDRESS`、`ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL`|
|ZoneOutboxStorageLocator|`ZONE_OUTBOX_STORAGE_ROOT`|
|Server|`-metricsDisabled`、`-metricsPort`、`-zonePort`、`ZONESERVER_METRICS_DISABLED`、`ZONESERVER_METRICS_PORT`|
|ServerZoneCoordinateOrigin|`-zoneOriginX`、`-zoneOriginY`、`-zoneOriginZ`、`ZONE_ORIGIN_X`、`ZONE_ORIGIN_Y`、`ZONE_ORIGIN_Z`|
|StarterTownEnemyOwnershipGuard|`-starterTownStage4EnemyTrace`|
|StarterTownZoneRouter|`-starterTownStage4DropFirstTransfer`、`-starterTownStage4TransferTrace`|
|ServerCombatSystem|`-vs00EnableSelfDeathTest`|
|ServerMovementSystem|`-starterTownStage4MovementTraceEntity`、`SEAMLESS_FULL_TARGETS_PATH`|
|ZoneManagerRegistrar|`-zoneAdvertiseHost`、`-zoneManagerAddress`、`-zoneName`、`-zonePort`、`ZONEMANAGER_ADDRESS`、`ZONE_ADVERTISE_HOST`|
|ZoneServerMetrics|`-framePhaseDetail`|
|NetworkEndpointConfig|`-authCertSha256`、`-authServer`、`-connectionKey`、`-gateway`、`-gatewayHost`、`-gatewayPort`、`-serverSecret`、`GATEWAY_CONNECTION_KEY`、`GATEWAY_SERVER_SECRET`、`SEAMLESS_AUTH_CERT_SHA256`、`SEAMLESS_AUTH_SERVER`、`SEAMLESS_GATEWAY`、`SEAMLESS_GATEWAY_HOST`、`SEAMLESS_GATEWAY_PORT`|
|PlayerMovement|`-starterTownStage4PhysicsTraceEntity`|
|StarterTownGameplayCatalog|`STARTERTOWN_GAMEPLAY_ENABLED`|

### 可視性の帯域に関する環境変数（C++ のみ）

解釈できない値は無視して既定値を使う。起動時に `[Visibility]` の行へ適用後の値を出力する。

|環境名|既定|内容|
|---|---|---|
|`ZONE_INTEREST_NEAR_DIVISOR`、`ZONE_INTEREST_MID_DIVISOR`、`ZONE_INTEREST_FAR_DIVISOR`|2、4、10|距離 tier ごとの移動更新の間隔（フレーム数、1 以上）。30 fps で 15、7.5、3 Hz。自分自身は常に毎フレーム。シーンに直列化された C# の既定値 1/3/10 は無視し、それ以外の値だけを反映する。環境変数が最優先|
|`ZONE_INTEREST_MAX_NPCS`|30|1 人に見せる NPC の上限。0 は数える対象を見せない、負数は無制限。管理オブジェクト、弾、ガーディアン、その本人を狙っている NPC は数えず、常に見せる。管理者の観測中は制限しない|
|`ZONE_GHOST_INTERVAL`|0.1|動いているエンティティのゴースト配信間隔（秒、0.02〜1）|
|`ZONE_GHOST_HEARTBEAT`|1|姿勢が変わらないエンティティの再送間隔（秒）。受信側の期限 3 秒の 1/3 が上限。0 は毎回送る|
|`ZONE_GHOST_BORDER_MARGIN`|なし（絞り込まない）|0 以上を指定すると、隣接ゾーンの範囲からこの距離（m）以内だけをゴーストとして配信する。下限は「最大視界距離＋ヒステリシス」（現行シーンで 60）で、使う場合は 80 を目安にする。負数は指定なしと同じ。範囲が分かる StarterTown の 4 ゾーンだけに効く。**既定で無効にする理由**: 帯から出るたびに削除通知が出て、Gateway はそのたびにゾーンの全ゴーストを新しい世代で送り直す。また有効にすると、管理者が隣のゾーンの奥を観測したとき、帯より奥のゴーストが見えない|
|`ZONE_GHOST_SINGLE_GATEWAY`|0|1 で最も古い接続の Gateway だけにゴーストを送る。**relay lease を持たない Gateway は受け取ったゴーストを捨てる**ため、ゴーストを受けた Gateway へ lease を移す変更が Gateway に入るまでは 0 のままにする|

## Prometheus 名の索引

ZoneServerMetrics のソースに出現する系列名・接頭辞。動的に追加する接尾辞、histogram の bucket/sum/count、HELP/TYPE、ラベルと境界は同クラスのレンダラーを正本とし、同じ入力イベント列の exposition をパースして比較する。未発生時の系列と並行読み取りも試す。

- `zoneserver_active_npcs`
- `zoneserver_active_players`
- `zoneserver_connected_gateways`
- `zoneserver_frame_interval_seconds`
- `zoneserver_frame_phase_seconds_total`
- `zoneserver_frame_span_seconds_total`
- `zoneserver_gateway_bytes_total`
- `zoneserver_gateway_packets_total`
- `zoneserver_gc_collections_total`
- `zoneserver_gc_heap_bytes`
- `zoneserver_ghost_broadcast_duration_seconds`
- `zoneserver_ghost_entities`
- `zoneserver_interest_pairs`
- `zoneserver_interest_refresh_duration_seconds`
- `zoneserver_physics_casts_total`
- `zoneserver_tick_duration_seconds`
- `zoneserver_ticks_total`
- `zoneserver_zone_event_assemblies`
- `zoneserver_zone_event_assembly_bytes`
- `zoneserver_zone_event_expiries`
- `zoneserver_zone_event_rejects`
- `zoneserver_zone_event_reorder_bytes`
