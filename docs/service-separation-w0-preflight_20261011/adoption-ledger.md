# W0 採用機能・識別済みlocal配備照合台帳

作成日: 2026-10-11。台帳ID: `W0-LOCAL-ADOPTION`、版: `0.1-draft`。**部分棚卸し・未受理。機能利用成功/障害実証は未確認。**

対象は識別できたlocal playable deploymentのみ。他PC、k3s、cloud、本番配備は未確認。本書は既存 [SEP-05 W0障害契約案](../service-separation-w0_20261011/05-failure-contract.md) と承認済み計画を改変しない。設定値の`Production`は環境変数の文字列であり、本番相当/公開環境/セキュリティ受入の証明ではない。

## 1 証拠の判定区分

| 区分 | 意味 | この観測で保証しないもの |
|---|---|---|
| observed-process | snapshotでroleに対応するPID・listenerが確認できた | login、zone入場、機能利用、source一致、障害復旧成功 |
| configured |指定launcherにmode/設定keyがある。秘密値は出力しない | 実processの継承env/全effective設定、実際の操作成功 |
| schema-present |識別したPostgreSQLのmetadataでtable存在を確認 | 最新migration、行データ整合、API利用可、資産確定、Housing別DBの有無 |
| operation-unverified | 対象operationの受付→DB確定→応答→実Client表示を今回確認していない | source/route/tableがあるだけでadopted-and-workingへ進めない |
| source-binding-unknown | 配布ファイルのon-disk hashはあるが、current source/build入力と実ロードの同一性を結ぶ証拠がない | dirty sourceの挙動を起動binaryの現行動作として確定しない |
| unknown-adoption | 設定/入口/別保存先/feature切替を十分に確認できず、採用/非採用を決められない | launcher記載なし、table不存在の限定観測だけで非採用としない |

これらは同時に付く独立した区分である。観測/設定/表存在を「検証済み採用」へ単純に昇格しない。ユーザー決定や対象機能の稼働実績がないものは採用候補として台帳に残す。

## 2 保存済みread-only証跡

今回の台帳作成では保存済みsanitized証跡を読取した。追加runtime API/DB/Redis操作は行っていない。

| 証跡 | 確認内容 |
|---|---|
| [local-processes.json](P:/UnityProjects/SeamlessMMO/outputs/service-separation-w0-preflight-20261011/local-processes.json) | role/PID/executable照合。command lineは保存されていない。dotnet PIDはprocess自体のhash/ロードDLLまでは保証しない。 |
| [listeners.json](P:/UnityProjects/SeamlessMMO/outputs/service-separation-w0-preflight-20261011/listeners.json) | 2026-10-11 11:55:12 JSTのTCP/UDP listenerとOwningProcess。 |
| [launcher-settings-sanitized.json](P:/UnityProjects/SeamlessMMO/outputs/service-separation-w0-preflight-20261011/launcher-settings-sanitized.json) | Start/Resume launcherのkeyと限定許可値。秘密はnull/value_saved=false。value_saved=falseを未設定と解釈しない。 |
| [runtime-observation.json](P:/UnityProjects/SeamlessMMO/outputs/service-separation-w0-preflight-20261011/runtime-observation.json) | 2026-10-11 11:56:03 JST。metrics 5 endpoint GET成功、2 container running、read-only DB metadata 43表、配布binary 7件/launcher 2件のSHA-256。raw env/log/metricsは保存されていない。DB行/Redis key名・値は読んでいない。 |

`/api/zones` GETはSweep副作用があるためこの観測で未実行。metricsの定義・label key・sample存在は計測対応の観測で、counter値や操作成功の証明ではない。snapshot後の生存・再起動・設定変更は未追跡。

### roleと配備識別

| role | observed PID | listener / metrics | configuredの根拠 |
|---|---:|---|---|
| Auth | 57720 | TCP17770 | launcher両版のAUTH_ENVIRONMENT=Production/AUTH_PORT=17770（line36）。account DB有効設定とTLS動作は未確認。 |
| ZoneManager | 110808 | TCP17760 | 両版ZONE_REGISTRY_STORE=redis、ZONEMANAGER_REQUIRE_RUNTIME_ZONE_ID=true（line37）。 |
| Progress | 100868 | TCP17780、metrics19185 GET observed | 両版PROGRESS_RUNTIME_MODE=Canonical（line39）。 |
| Gateway | 85984 | UDP19050/19051、metrics19090 GET observed | 両版GATEWAY_PROGRESS_MODE=remote、default initial zone=StarterTown（line41）。 |
| West | 56212 | UDP12001、metrics12101 GET observed | West ZoneServer.exe executable path照合。Zone個別effective envは未確認。 |
| East | 70364 | UDP12002、metrics12102 GET observed | East ZoneServer.exe executable path照合。 |
| South | 40284 | UDP12003、metrics12103 GET observed | South ZoneServer.exe executable path照合。 |

PostgreSQL `seamless-play-postgres-20261010` とRedis `seamless-play-redis-20261010`がrunning。PostgreSQL metadataはnormal/session/social/lifecycle/placement/経済候補のtableを含む。`trade_proof`というschema名をIsolatedProof modeの証拠にしない: canonicalコードも同schemaのgenerationを使う [ProgressDatabase.cs:58](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/ProgressDatabase.cs:58)。Redis keyspace件数は用途別ownership/Party/chat/etc採用の証明ではない。

配布binary 7 hashはruntime-observationの`binary_sha256`を正として参照する。ZoneServer.exe 3件のhashが同一でも、UnityPlayer/GameAssembly/Managed/scene/catalog/全build成果物の閉包同一性は未確認。現行sourceとのbuild manifest/入力hash照合、起動時刻とon-disk入替履歴、ロード内容の対応が取れるまでsource-binding-unknownを維持する。

## 3 F01〜F11照合台帳

以下すべてにoperation-unverified/source-binding-unknownが付く。現行source入口は次の実装範囲選定の候補であり、起動binaryの完全な入口inventoryではない。

| 行 | 現行source入口 / 正本候補 | observed/configured/schema-present | 採用判定・coverage残件 |
|---|---|---|---|
| F01 Auth | Register/Login/ValidateToken [AuthGrpcService.cs:50](P:/UnityProjects/SeamlessMMO/backend/gateway/AuthServer/AuthGrpcService.cs:50)、`:138`、`:219`。account SQLite UserStore | Auth process/listener observed、launcher configured | local Auth配備観測済み。register/login/token/失効、実DB path/schema、TLS、Client導線は未確認。 |
| F02 Progress normal/資産・報酬 | `/api/progress/normal/session/query/command/recorded-command` [Program.cs:160](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/Program.cs:160)、`:169-179`。kill/event/取引入口`:141-163` | Progress/Gateway process observed、canonical/remote configured。normal_command_result、player_root、session_registration、consumer、wallet等schema-present | remote canonicalをfixture設計対象候補にする。各normal操作、kill/取引/イベント、receipt照合とDB確定は未確認。下のN01〜N15へ分解。 |
| F03 Legacy保存 | Gateway legacy persistence/IPlayerProgressStore [GatewayRunCore.cs:22](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayRunCore.cs:22)、[ProgressWriteQueue.cs:48](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/Persistence/ProgressWriteQueue.cs:48) | 識別launcherはremote指定。legacy専用role/processは今回特定なし | この識別local配備の主fixtureには選ばない。別経路や継承env/別ホストを含め非採用断定はしない。Legacy fault契約は別採用時に確認。 |
| F04 Redis ownership/presence/chat/Party/ghost | [RedisRealtime.cs:403](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/RedisRealtime.cs:403)、`:559`、`:774`。[RedisGhostTopology.cs](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/RedisGhostTopology.cs) | Redis container observed。Gateway realtime関連key存在はsanitized記録にあるが値保存なし。ZM Redis configured | ZM用途はconfigured、Gateway ownership/Party/chat/ghostのeffective store採用はunknown。用途別正しさ/TTL/全喪失世代/配送確認が残る。Redis容器存在を全用途採用にしない。 |
| F05 ZoneManager登録/選択/予約/lease | [ZoneManagerServer.cs:35](P:/UnityProjects/SeamlessMMO/backend/gateway/ZoneManagerServer/ZoneManagerServer.cs:35)、`:71`。Gateway zone register/transfer入口[GatewayServer.cs:855](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayServer.cs:855) | ZM process/listener、Redis registry設定 observed/configured | local registry/lease候補。登録内容・3Zoneの登録/TTL/lease/予約/選択成功は未確認。`/api/zones`未実行を記録。 |
| F06 Zone移動/戦闘/遷移 | Gateway gameplay relay [GatewayServer.cs:9220](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayServer.cs:9220)、転送/ghost入口`:879-887` | 3Zone process/listener/metrics observed | Zone配備観測済み。実Client login→入場→owner spawn→movement/戦闘/transferは今回未実証。sourceとPlayer buildの対応が残る。 |
| F07 durable outbox/permit/回復/placement | [ZoneOutboxRuntimeHost.cs:22](P:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/Progress/ZoneOutboxRuntimeHost.cs:22)、[Program.cs:193](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/Program.cs:193)、`:228-242` | launcherにoutbox storage/lease/上限credential key。Progress lifecycle/placement/outbox表schema-present | 機能候補。RecoveryEnabledの実runtime値、journal/lease所有、実placement/binding、permit/recovery対向未確認。表存在で回復有効にしない。 |
| F08 管理World/Build/Zone編集 | [GatewayAdmin.cs:66](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayAdmin.cs:66)、[AdminWorldStore.cs:51](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/AdminWorldStore.cs:51) | Gateway processのみobserved。管理用有効env、World保存先/build workerの実配備未特定 | unknown-adoption。管理capability/API使用・worker受理・保存版/稼働World・Client導線確認が残る。 |
| F09 Party/chat/Guild/友人 | Gateway`:897-902`、`:928-942`、[Program.cs:245](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/Program.cs:245)、`:260-262` | Guild member/state/result、friend pair/state/result schema-present。Redis container observed | Guild/友人永続候補、Party/chatはstore用途未確定。source入口とtable存在以上の採用未確認。所属revision/招待/跨Gateway/Client表示は未実証。 |
| F10 Housing | `/api/progress/housing` [Program.cs:187](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/Program.cs:187)、[HousingService.cs:18](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/HousingService.cs:18)、[GatewayHousing.cs:16](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayHousing.cs:16) | 指定launcher両版にHousing専用設定keyなし。観測したProgress DBはHousing DB全体探索ではない | **unknown-adoption**。継承env/専用DB/endpoint応答/住宅Zone導線を確認していないため非採用にしない。FX05-Hは専用候補構成の契約を準備し、live Housing採用成功とは記録しない。 |
| F11 分析・監査 | metrics/traffic計測、AuthAuditLog、[AAA-28:54](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/28-gameplay-analytics.md:54)の分析停止条件 | metrics 5 endpoint observed。分析collector/sink/保存正本は特定なし | ゲーム分析unknown-adoption。metrics exporterを分析collectorと同一視しない。Auth監査の保存/配送/保持は別契約。FX05-Aは現時点で模擬sink限定候補。 |

## 4 個別normal機能候補

共通source入口はnormal command [Program.cs:171](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/Program.cs:171)。15種の許可リストは [NormalProgressService.cs:675](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/NormalProgressService.cs:675) と [RemoteProgressCommandBridge.cs:115](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/RemoteProgressCommandBridge.cs:115)。表の存在は43表metadata一覧と照合しただけで、以下全行 **operation-unverified/source-binding-unknown**。

| ID / operation | Gateway control候補（GatewayServer.cs行） | domain入口 / 正本table候補（schema-present） | 依存・開始前の残件 |
|---|---|---|---|
| N01 UseItem | InventoryUseRequest`:904` | [CanonicalProgressDomain.cs:70](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/CanonicalProgressDomain.cs:70)、inventory_stack | item catalog/効果/消費とreceiptを固定 |
| N02 DiscardItem | InventoryDiscardRequest`:905` | 同`:71`、inventory_stack | 数量/slot/receiptと確定後表示 |
| N03 Craft | CraftRequest`:906` | 同`:72`、inventory_stack/discovered_item | recipe/catalog、入出資産収支と重複照合 |
| N04 Gather | GatherRequest`:907`、grant/release/recovery`:864-866` | 同`:73`、inventory_stack/player_gather_cooldown | gather catalog/ownership、Zone permit/耐久event、復旧receipt |
| N05 Equip | EquipmentEquipRequest`:910` | 同`:74`、player_equipment/inventory_stack | item slot/revision、equipped資産二重所属なし |
| N06 Unequip | EquipmentUnequipRequest`:911` | 同`:75`、player_equipment/inventory_stack | 空slot/容量、確定snapshot |
| N07 Buy | ShopBuyRequest`:922` | 同`:76`、wallet/inventory_stack | shop/catalog価格版、wallet収支/receipt |
| N08 Sell | ShopSellRequest`:923` | 同`:77`、wallet/inventory_stack | item/価格版、wallet収支/receipt |
| N09 SetCharacterClass | CharacterClassChangeRequest`:893` | 同`:114`、player_status | class許可・status/skillとの関係 |
| N10 AcceptQuest | QuestAcceptRequest`:894` | 同`:115`、player_quest/objective/summary | quest catalog/上限/受理条件 |
| N11 AbandonQuest | QuestAbandonRequest`:895` | 同`:116`、player_quest/objective/summary | 未完了objective/claim競合 |
| N12 ClaimQuestReward | QuestClaimRequest`:896` | 同`:117`、player_quest/player_status/normal_command_result | 報酬版/資産範囲/一回確定、unknown receipt |
| N13 UnlockSkill | SkillUnlockRequest`:927` | 同`:118`、player_learned_skill/player_status | skill catalog/points/親skill |
| N14 AssignSkillLoadout | SkillLoadoutAssignRequest`:926` | 同`:119`、player_skill_loadout | slot/習得権限/Zone反映 |
| N15 ClaimDungeonChest | DungeonChestClaim`:892`、entitlement`:891` | [NormalProgressService.cs:554](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/NormalProgressService.cs:554)、inventory_stack/normal_command_result | dungeon reward catalog/encounter/entitlement、Zone証明とreceipt |

`discovered_item`は実metadata名では`player_discovered_item`、`objective/summary`は`player_quest_objective/player_quest_summary`を指す。実schemaは`trade_proof`。tableとの関連は現行domainからの候補で、DB行を読み対応利用を確認したものではない。

normal外の現行候補も欠落させない: kill報酬/quest killイベント（Gateway`:888`、Progress`:154`）、server event（Progress`:163`）、trade API（Progress`:147`）、invalidation read/ack（`:183-185`）、session registration、全placement/recovery、skill combat/vitals（Gateway`:889`、`:924-925`）、dungeon interaction（`:890`）、StarterTown service（`:908-909`）、adventure interaction/permit（`:912-914`）、development scenario/probe（`:917-918`）。trade表存在はplayable Gatewayの取引受付を意味しない: sourceには別TradeProofGateway入口があり [TradeProofGateway.cs:69](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/TradeProofGateway.cs:69)、識別したlocalでそのroleは未特定。

## 5 fixtureの対象選択（今回の候補）

| fixture | 台帳から選ぶ対象 | 判定境界 / 開始前に必要な情報 |
|---|---|---|
| FX05-P Progress保存不可 | remote/canonical normalのN07 Buy/N08 Sellを交互に使う。M02と同じsynthetic catalog/初期wallet/slot/receipt oracleを採用し、session/consumer/必要なplacementを同scopeへ含める | 識別localを停止しない。専用fixtureを設計。source/buildの消費入力固定、DB migration/generation/catalog、正当なcommandと期待収支を開始前に確認する。live操作成功をまだ確認していない。 |
| FX05-H Housing停止 | F10専用Housing+Progress DB/住宅と通常Zoneの候補構成 | actual Housing採用はunknown。専用fixtureなら模擬構成/実対向を区別し、visitor認可/10秒失効/退出/commit unknownを確認。live Housing存在とみなさない。 |
| FX05-A 分析停止 | F11確定イベント→模擬sink | collector未特定のため模擬sink対象のみ。metrics GET成功を分析停止の代用にしない。実collector採用が分かれば契約版/範囲を改版する。 |
| 拡張Redis/Zone/social/管理 | F04〜F09の採用が確認できたoperationだけ | store effective値・ownership/presence/所属正本・実Client導線・外部対向の識別まで不可用時のゲーム継続を受入済みにしない。 |

性能fixtureのM01=F08同期管理保存/relay、M02=F02 normal Buy/SellとF09 friend read、M04=F04 owner Luaとchat pubsubに対象を固定する。M01管理のlive採用とM04 pubsubのeffective採用は未確認であり、両者は現行sourceの専用診断fixtureだけを設計受理対象にする。M02もlive操作成功の代用にはしない。採用未確認は診断設計を止めないが、live対象を隔離改善済みと判定することを止める。

実証開始gateは別 [fixture-and-evaluation.md](./fixture-and-evaluation.md) とW0障害契約のG05-C/Fに従う。この台帳はread-only事前照合であり、故障注入やruntime変更を許可する文書ではない。

## 6 coverage残件・SEP-05受理gate

| 残件ID | 不足情報 / 完了に必要な証跡 | 現状と受理への影響 |
|---|---|---|
| A01 配備source対応 | 全binary閉包/scene/catalog/schema、build manifest/入力hash/現在dirty source、起動時刻との対応 | source-binding-unknown。静的契約をlive動作契約へ昇格不可。 |
| A02 effective採用 | 起動processの許可key限定effective設定、Gateway store、Housing別DB/Zone、分析collector、機能切替。秘密値は採取しない | configuredとeffectiveを混同しない。F04/F10/F11等unknown残。 |
| A03 operation網羅 | Gateway/Client/Auth/ZM/Progress/Zoneの全入口→handler→store→戻り/表示、各operationの採用/非採用理由と決定者 | N01〜15まで候補分解したが全機能閉鎖は未達。SEP-05 G05-I全体受理は保留。 |
| A04 対向・結果 | 実DB receipt/資産差分、実Zone/Client owner spawn/利用表示、跨Gatewayと失効が必要な経路の対向 | 全operation-unverified。metrics/schema存在で補わない。 |
| A05 有限性/再開 | queue/bytes/age/retry上限、COMMIT unknown、generation/fence/policy、回復枠/receipt/再同期と運営表示 | 既存W0案のG05-C/F/Vが未達。fixture対象経路ごとに先行固定できる。 |
| A06 scope外 | 他PC/k3s/cloud/public/runtime設定/配備、追加DB/保存先/collector | 未確認として適用外scopeを明記。非採用断定不可。 |

SEP-05のW0受理は現行/採用済み対象経路だけを版付き票で確認する。未採用SEP-21や未登録削除ハンドラの行完成を待たない。一方で「unknown-adoption」を都合よく非採用へ変えてcoverageを閉鎖しない。新たな現行機能が見つかれば対象台帳へ追加し、影響する05/06/08契約を再確認する。部分scope受理は対象operation・未実証・受理者/証跡を列挙し、全体AC合格と区別する。

## 7 引渡し状態と今回の確認

`W0-LOCAL-ADOPTION/0.1-draft`はSEP-05 G05-I/G05-C、SEP-06許可台帳、SEP-08対象構成/版固定、preflight fixture選定へ渡す候補。受理者=未定、証跡=上記read-only snapshot、判定=棚卸し部分完了/設計候補、未実証=全対象operation・故障・復旧・表示。旧W0文書を受理済みに書き換えない。

実施: sanitized evidenceと必要sourceの静的読取、台帳作成・自己確認。追加process/サービス/DB/Redis操作、API呼出、test/build、ゲームClient操作、公開/外部送信、commitは行っていない。既存dirtyを保持して本書だけ新規作成した。
