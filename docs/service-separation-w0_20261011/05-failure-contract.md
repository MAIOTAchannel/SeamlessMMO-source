# SEP-05 W0 障害契約案

作成日: 2026-10-11。契約ID: `SEP-05-W0-FAILURE`。版: `0.1-draft`。判定: **設計候補・未受理、実証 not_run**。

上位計画は [SEP-05](../service-separation-plans_20261011/05-failure-behavior.md) と [ロードマップ](../service-separation-plans_20261011/00-roadmap.md)。本書はそれらを変更しない。対象は現在存在する入口と採用確認済み経路の障害契約であり、コードの存在を稼働採用と同一視しない。調査はdirtyな現行作業ツリーの静的読取で、ビルド・テスト・サービス操作・実Client確認は行っていない。実装工程では対象ファイルhashを取り直し、差異のある行を再確認する。

## 1 読み方と受理範囲

「現行事実」はソースから直接読める動作、「案」は後続実装・実証の期待値、「未確認」は設定/実環境/対向試験の未観測を指す。Unavailable、Busy、Unknown、ConsumerSupersededは現行コードの値を使用するが、全Clientの表示に対応しているとは確認していない。

本書単独ではAC-SEP-05-1の全機能網羅を宣言しない。下記の入口群を機能台帳と突合し、個別operation/依存先の未対応がゼロとなるまで全体受理を保留する。三例のfixture設計・棚卸しは先行できる。特定経路の受理は、全体受理と分けて対象operationを引渡し票に列挙する。

## 2 正本・入口・採用状況の棚卸し

| 行ID / 対象 | 正本・入口（静的根拠） | 現行事実 / 採用確認の限界 |
|---|---|---|
| F01 Auth登録・ログイン・検証 | アカウントはSQLite UserStore。[UserStore.cs:17](P:/UnityProjects/SeamlessMMO/backend/gateway/AuthServer/UserStore.cs:17)、[AuthGrpcService.cs:50](P:/UnityProjects/SeamlessMMO/backend/gateway/AuthServer/AuthGrpcService.cs:50)、`:138`、`:219` | Register/LoginはSQLite/PBKDF2/監査の例外をfinallyで計測し、独自のDB不可用応答への変換はこのメソッドにない。ValidateTokenは署名/期限検証。token発行を最新account失効確認と同一視しない。実DB・TLS・採用設定未確認。 |
| F02 Progress normal/資産・報酬 | canonical PostgreSQLとservice generation。[ProgressDatabase.cs:18](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/ProgressDatabase.cs:18)、`:35`、`:58`。normal session/query/command/recorded-command等は[Program.cs:160](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/Program.cs:160)。取引/kill/event入口は`:141-169` | Remote/Legacy選択は[GatewayRunCore.cs:22](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayRunCore.cs:22)。normal応答不可用時はunknown command key/payloadを保持し別入力をUnknownで拒否、同一入力の再照会を許す[RemoteProgressCoordinator.cs:424](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/RemoteProgressCoordinator.cs:424)、`:446-462`。採用mode/実schema/報酬確定は未確認。 |
| F03 Legacy保存 | IPlayerProgressStore経由SQLite/PostgreSQL候補。入口[ProgressWriteQueue.cs:39](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/Persistence/ProgressWriteQueue.cs:39)、[GatewayLegacyProgressPersistence.cs:103](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayLegacyProgressPersistence.cs:103) | queueはCreateUnbounded（`:48`）。Committedのみdeferred応答を送信。失敗はApplyCommitFailure後に「直前の操作は取り消されました」表示（`:128-155`）。この文言をCOMMIT unknownの正しい結果と認定しない。Legacy全書込のunknown/冪等性保証は未確認。 |
| F04 Redis ownership/presence/転送・ghost | ownershipのLua比較更新とfencing、presence TTLが共有経路。[RedisRealtime.cs:403](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/RedisRealtime.cs:403)、`:774`。[GatewaySessionLease.cs:31](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewaySessionLease.cs:31) | renewalとpresence更新のfalseではRemovePeer/Disconnect[GatewayServer.cs:6900](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayServer.cs:6900)、`:6923`。Redis例外全経路の遮断時刻は未確認。memory/Redis選択の現行値、全喪失時世代下限、ghost/pubsub影響は未実証。 |
| F05 ZoneManager登録・選択・予約・outbox lease | IZoneRegistryStore（memory/Redis選択）、RedisZoneOutboxLeaseStore。[ZoneManagerServer.cs:35](P:/UnityProjects/SeamlessMMO/backend/gateway/ZoneManagerServer/ZoneManagerServer.cs:35)、`:71` | sweep例外はcatchし次周期へ（`:86-96`）。オンライン判定はExpiresUtc（`:226`）。選択失敗/無候補のGateway拒否[GatewayServer.cs:8050](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayServer.cs:8050)。予約解除失敗はTTL回収（`:8130`）。選択・lease API全故障応答、実TTL/容量は未確認。 |
| F06 Zoneゲーム通信・戦闘・移動・遷移 | live Zoneのentity/移動/戦闘、資産の確定はProgress。ゲーム中継は[GatewayServer.cs:9220](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayServer.cs:9220)。入口は`:855-890`、`:915-918` | gameplay sender/route検査とZoneへの中継が存在。Zone不在で中継先が無ければroute warning。Zone死亡時の全切断/救済/進行喪失/再入場は静的調査だけでは確定できない。Progress停止中の戦闘・移動継続を成功扱いしない。 |
| F07 durable outbox・回復・permit・placement | Zone journalとauthoritative lease、Progress receipt/lifecycle/placement。[ZoneDurableOutbox.cs:383](P:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/Progress/ZoneDurableOutbox.cs:383)、`:473-534`。Progress入口[Program.cs:193](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/Program.cs:193)、`:228-242` | fault/seal/lease/age/count/bytes/journal上限で受付拒否。persisted-but-fenced例外とACK時再検証あり。RecoveryEnabledはLifecycleRecovery != null [ZoneOutboxRuntimeHost.cs:22](P:/UnityProjects/SeamlessMMO/unity/Assets/_Server/Scripts/Progress/ZoneOutboxRuntimeHost.cs:22)。現在のRecovery組立/稼働設定は未確認。 |
| F08 管理World/Build/Zone編集 | 保存Worldファイルとbuild job、live world revision。入口[GatewayAdmin.cs:66](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayAdmin.cs:66)。保存[AdminWorldStore.cs:51](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/AdminWorldStore.cs:51) | RequestId/権限検査、同期metadata/保存読取等、Build未設定はBuildUnavailable（GatewayAdmin`:134-155`）。WorldI/O例外変換は[AdminWorldStore.cs:158](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/AdminWorldStore.cs:158)、`:176`。処理枠/保持の有限性やゲーム中継無干渉は未確認。 |
| F09 Party・chat・Guild・友人 | Party/rate/presenceはmemory/Redis候補、永続Guild/友人はProgress DB。入口[GatewayServer.cs:897](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayServer.cs:897)、`:928-942`、[Program.cs:245](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/Program.cs:245)、`:260` | Party/Guild chatは所属確認[ChatService.cs:93](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/ChatService.cs:93)。友人DB故障はUnavailable [FriendProgressService.cs:69](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/FriendProgressService.cs:69)、Guildも[GuildProgressService.cs:84](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/GuildProgressService.cs:84)。Remote Guild chatは未対応拒否[GatewayServer.cs:1064](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayServer.cs:1064)。Party共有Luaの原子的更新は[RedisRealtime.cs:559](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/RedisRealtime.cs:559)。全social操作の故障契約は未確定。 |
| F10 Housing | Housing専用PostgreSQLがhome/furniture/visitor/receipt正本。Progressはsession/consumer/permission検査。入口[GatewayHousing.cs:16](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayHousing.cs:16)、[HousingService.cs:26](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/HousingService.cs:26) | Progress TX/ユーザーlockを保持してHousing DBへ進む（HousingService`:41-59`）。Housing commit後Progress commit（`:96-99`）。未設定/故障Unavailable（`:37`、`:101`）。Gatewayは2秒poll、成功時10秒認可更新、期限切れは退出要求/失敗なら切断（GatewayHousing`:52`、`:98`、`:125-129`）。住宅DB分離だけでは非住宅無干渉を証明できない。 |
| F11 分析・監査 | 既存traffic/metricsとAuth監査は存在。ゲーム分析の採用collector/保存正本は本調査で特定できていない。[AAA-28:54](P:/UnityProjects/SeamlessMMO/docs/aaa-mmorpg-plans_20260928/28-gameplay-analytics.md:54)は停止が資産確定を妨げない計画条件 | 機能なしとは断定しない。分析停止fixtureはcollector実在・採用が確認できなければ模擬sink限定。Auth監査は分析とは別契約で、分析dropを監査証跡の保証へ流用しない。 |

### 入口台帳の未完了部分

Gateway control登録は[GatewayServer.cs:851](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/GatewayServer.cs:851)以降、Progress HTTPは[Program.cs:139](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/Program.cs:139)以降を再棚卸し対象とする。

現時点で表は機能群単位である。以下は実在入口を確認したが、operation単位の全依存先・故障変換・Client表示まで追跡できていない: quest accept/abandon/claim・kill、class変更、inventory use/discard、craft/gather、equipment、shop buy/sell、skill use/loadout/unlock、dungeon interaction/entitlement/claim、adventure interaction/permit refresh、StarterTown service enter、development command/probe、NPC/ghost/prewarm/transfer ready。入口の根拠はGateway`:888-927`。個別のtrade、placement/recovery/invalidation、Guild invite/candidate、friend read/candidate、管理operationもgroup行での記載に留まる。Client/Auth/ZoneManager側の入口網羅は別途突合が必要である。

通知/Mail/募集/ログイン待機列/検索投影/期間job/ランキング/配信/音声、SEP-21、SEP-11実削除ハンドラは、この調査だけでは採用有無を確定しない。後続採用台帳に理由・決定者・証跡付きで採用/非採用/未確認を登録する。未採用の行完成はW0の受理条件にしないが、現行に発見された機能を未採用扱いして除外してはならない。

## 3 障害時挙動表（設計案）

| 対象 / 障害 | 停止・継続案 | 再開条件案 | 利用者 / 運営表示案 |
|---|---|---|---|
| F01 Authまたはaccount DB不可用/飽和 | 新規登録/ログインを拒否。既存sessionは現在のtoken期限・ownership・consumerが検証可能な範囲のみ継続候補。失効確認不能を認証成功としない | Auth/schema/署名設定健全性と対象account/sessionの最新状態確認。旧tokenの自動延命なし | 「認証サービス利用不可。時間をおいて再試行」/ AuthUnavailable、依存先、開始時刻、拒否数 |
| F02 Progress不可用/応答喪失/飽和 | normal command、報酬/取引/資産変更、新規consumer/資格不明の参加を閉鎖。Busyは未受付、送信後timeoutは結果不明として区別。同一ID/入力のreceipt照会と確定済み結果再送を新規変更と分ける。移動/戦闘等の独立機能は実証した行だけ継続 | DB/generation/schema/catalog/consumerを再確認、unknown receipt照合、revision同期完了。health復帰だけで開かない | 未受付「混雑」、不可用「保存サービス利用不可」、unknown「結果確認中。重複操作をしないでください」/ Unknown件数、最古age、照合状態 |
| F03 Legacy保存失敗/queue飽和 | Committedの証拠がない応答を成功送信しない。保存済み操作は後続表示で取消扱いしない。現行無上限queueは有限性gapとして是正対象。COMMIT unknownでのrollback可否を別決定にする | 保存結果/操作ID/正本snapshot照合とdirty整合。旧snapshot再利用だけでは開かない | 現行取消メッセージは確定失敗のみ候補、unknownは結果確認中 / mode、commit結果、queue/bytes/最古age |
| F04 ownership・presence Redis不可用/全喪失 | 最新権威確認不能の新規入場/transfer/参加資格変更を閉鎖。leaseが失効・別ownerなら対象sessionを止める。chat/pubsubだけの障害をownership障害から区別。stale presenceでfriend/housing資格を確定しない | 世代下限/新incarnation、ownership/fence/最新所属再取得。古いバックアップのfenceを権威として再利用しない | 「接続権限を確認できません。再接続してください」/ Redis用途別障害、owner世代、期限、影響session数 |
| F05 ZoneManager不可用/予約満杯 | 新規zone選択/予約を拒否、予約失敗を入場成功にしない。既存binding/ownershipが独立検証できる既存Zone継続のみ実証候補 | TTL/予約/登録incarnationと最新binding照合、lease健全性確認。旧登録の復活なし | 「移動先利用不可」または「満員」/ pending予約数、TTL、対象Zone、未完了transfer |
| F06 Zone停止/分断 | 対象Zoneのgameplay受付を停止。資産確定と表示を区別し、他Zoneの継続はownership/資源の非干渉が確認できる場合のみ。Zone再起動を同一世代扱いしない | durable journal/Progress receipt/placement/転送元先の状態照合、最新incarnation/fence、owner spawn/binding確認 | 「エリア接続復旧中」→復旧不能時再接続 / Zone/incarnation、回復phase、未照合event、転送元先 |
| F07 outbox disk/lease/限度/recovery不成立 | 新規event・permitが耐久化できない活動/報酬を閉鎖。未確認イベントを捨てて受付を開かない。確定receipt再送は回復の専用有限枠へ | lease/fence再検証、journal破損検査、正本receiptとACK照合、回復完了証明 | 「保存待ちのため操作停止」/ backpressure種別、count/bytes/age/disk、lease、回復責任者 |
| F08 管理I/O/worker/Build不可用・飽和 | 管理requestだけを拒否/保留し、未保存を保存成功、enqueueをbuild完了と表示しない。ゲーム中継の継続はSEP-01 fixtureで実証 | 保存版/ExpectedRevision/requestId/build terminal状態照合。失敗jobを無限再投入しない | 管理画面「受付不可/処理中/失敗/結果不明」/ job/入力版/遅延/queue。一般Clientには実際の影響がある場合のみ表示 |
| F09 social DB/Redis/配送不可用 | 友人・Guild・Partyの変更と未確認の参加資格は拒否。古い表示snapshotは読取専用/更新時刻付きで表示候補、資格判断へ流用不可。配送障害時にchat到達成功を保証しない。通常ゲーム継続は共有枠干渉を測る | 永続所属revision、consumer/policy、presence TTLを正本から再同期。未完了同一操作照合 | 「ソーシャル機能利用不可/情報更新待ち」/ 所属revision、配送欠測、未確定operation |
| F10 Housing DB停止/Progress停止/認可失効 | 新規住宅作成/入場/編集/訪問資格変更拒否。滞在は現行10秒認可以内候補、認可更新不能/失効後は退出、退出不能なら切断。非住宅Progress/移動/戦闘は共用dispatcher/lock実測が必要 | 同一RequestId/入力の住宅receipt照合、最新home revision/visitor権限/consumer確認。housing commit後progress失敗も「変更なし」と断定しない | 「住宅機能利用不可」、資格失効「退出が必要」/ DB別障害、TX/lock保持、認可残時間、退出結果 |
| F11 分析sink停止/飽和 | 確定後の非同期分析は専用有限枠でdrop/expire方針を採用候補、資産TX/ゲーム受付を待たせない。監査は別配送保証/保持契約を固定し、同一drop方針を適用しない | collector健全性確認、欠測範囲を記録。過去欠測を補完済みと表示しない。replayは別予算 | 利用者操作は通常の確定結果。運営は分析欠測/集計遅延/棄却数、監査障害は専用警報 |

上表の「案」は現行の保証ではない。停止タイミング、許容読取、ゲーム継続を製品方針として決め、対象経路のテストで確定する。ユーザー表示案は各実Client導線へ対応づけるまで表示受入not_run。

## 4 有限retry・保持・復旧予算

現行の観測値: NormalProgressClient既定 concurrency=16、queueCapacity=32、queue wait=1秒/request=3秒（[NormalProgressClient.cs:44](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/NormalProgressClient.cs:44)）。queue満杯/待ち期限はBusy、送信後timeoutはUnavailable（`:377-420`）。RemoteCoordinator既定 tracked user=32768、user pending=8、bytes=32KiB、wait=1秒（[RemoteProgressCoordinator.cs:28](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/RemoteProgressCoordinator.cs:28)）。UserCommandDispatcherはpending=1024/running=128/tracked=32768、queue=3秒（[UserCommandDispatcher.cs:6](P:/UnityProjects/SeamlessMMO/backend/gateway/ProgressServer/UserCommandDispatcher.cs:6)）だがaction実行時間はqueue期限で制限しない（`:67`）。Guild refreshは最大3失敗（GatewayServer`:487`、GatewayLegacyProgressPersistence`:247-261`）。これらは容量合格値/正式SLOではない。

全行のretry案: Busy/未受付は同一業務操作を維持して有限backoff、送信後unknownは同一ID/同一入力hashで照合する。総回数・総期間・並列数・bytes/保持数・最古age・再同期枠を各owner別に設定する。deadlineを過ぎてもunknownを「未実行」へ変換せず、受付停止/耐久照合記録/運営へ引き渡す。fence・session・権限失効はretryで迂回しない。

本番上限は未決。開始前にSEP-08辞書と結び、通常枠/回復枠を別々に固定する。Legacy queue、Housing completion queue、Redis incoming queue（[RedisRealtime.cs:212](P:/UnityProjects/SeamlessMMO/backend/gateway/GatewayServer/RedisRealtime.cs:212)）、管理保存履歴/未完了operation、unknown consumer保持の総age/耐久化には追加調査が必要。入口上限だけで完了queue・保存receipt・recoveryの有限性を合格にしない。

## 5 最小fixture仕様案

共通入力は非公開の専用構成、source/build hash、契約版、mode、採用機能台帳、synthetic user、固定operation ID/業務入力hash、generation/fence/consumer、fault境界、時計源/差予算。秘密・個人情報をartifactへ保存しない。各faultを一つずつ実施し、無障害対照→故障→復旧→同一操作再送を同じ入力で比較する。判定欄は設計/fixture/実DB/実Gateway/実Zone/実Client別とする。

fixtureだけの仮上限候補: synthetic user=2、worker並列=1、待機枠=4、再試行最大3回、backoff=0.5/1/2秒、ケースwall-clock deadline=60秒、分析保留最大16件/64KiB/age=10秒。fixture実証前にSEP-08相対許容/時計予算と整合して設計担当が固定・レビュー受理するまで採用しない。これらを本番設定にしない。deadline到達時は試験を停止し、unknownを残してnot_run/failの理由を記録する。

| fixture ID | 故障点と手順 | 必須oracle / 失敗条件 | 必要対向・未実証 |
|---|---|---|---|
| FX05-A 分析停止 | 採用collectorを切断/遅延/満杯にし、同じnormal command/報酬を対照と実施。実collector未特定なら確定イベント→模擬sinkだけ | Progress receipt/資産差分が対照と一致、分析枠の件数/bytes/age上限遵守、gameplay待ちに分析callが入らないtrace。sink故障で資産不明/確定阻害ならfail。改善/回帰はSEP-08許容で評価 | 模擬sinkはゲーム無干渉の実証ではない。実DB/Gateway/Zone/Client・実collector採用と障害注入not_run |
| FX05-H 住宅停止 | Housing DBだけ不可用、Read/Enter/Upsert/訪問取消、同時に別user normal command。応答喪失はHousing commit直後/Progress commit前後で別ケース | 住宅Unavailable/Busy区別、認可失効→退出/切断、住宅receipt再送で重複更新なし。非住宅操作/lock待ち/DB接続保持/dispatcher占有を対照と測る。古いvisitor snapshotで入場ならfail | 専用Housing+Progress実DB、Gateway+Housing/通常Zone、実Clientで表示/退出。全not_run |
| FX05-P Progress保存不可 | 接続前失敗、TX rollback、commit後応答喪失、pool/dispatcher満杯、復旧時generation/consumer変更を分ける | queue/dispatcherの容量・待機期限による既知未受付はBusy。HTTP/通信失敗や保存不可はUnavailableまたは正本の明示拒否を確認し、応答喪失等でcommit不明ならunknown保持。接続失敗/TX rollbackの未確定応答もcallerが未commitを証明できなければ保守的unknownとする。同一ID入力receiptが一つ、別入力Conflict/Unknown、新世代後旧要求拒否。資産収支/保存revision/確定イベントをDBで照合。失敗を保存成功表示、unknownを取消確定表示、重複報酬ならfail | canonicalとLegacyは別run。LegacyのCOMMIT unknown対応未確定ならそのcaseは開始不可。実DB/Gateway/Zone/Client全not_run |

拡張fixture: FX05-R（Redis ownershipだけ停止/pubsubだけ停止/全喪失）、FX05-Z（ZoneManager停止/Zone死亡/転送中分断）、FX05-M（管理I/O stall/worker満杯）、FX05-S（social DB故障/古い所属/別Gateway配送）、FX05-O（disk満杯/lease失効/ACK喪失/部分回復）。最小三例だけの合格を全行の受入合格にしない。

証跡先は計画どおり `outputs/service-separation/SEP-05/<run-id>/`（今回は作らない）。結果JSON必須: contractId/version、targetRows/operations、source/build hash、採用構成、入力/fault境界/時刻、期待/実測、DB receipt/資産差分、表示capture、queue/retry/保持、復旧前後revision/fence、比較trace、判定kind、pass/fail/not_run、欠測、停止条件、責任者。hash一致・静的文書検査をruntime成功欄に入れない。

## 6 開始gateと未決

| gate | 条件 / 現状 |
|---|---|
| G05-I 棚卸し閉鎖 | 全入口を機能台帳へ登録、現行/採用済み/未採用/未確認を決定証跡付きで分け、operation別依存/正本/表示/停止/再開/retry/保持を対応づける。**未達**。未採用SEP-21/未登録削除ハンドラの完成を要求しない。 |
| G05-C 経路契約 | 対象mode、DB/schema/catalog/receipt、COMMIT unknown、consumer/fence失効、再同期条件、読取許容/戦闘継続方針を確定。案と現行差を担当へ渡す。**未達**。 |
| G05-F fixture開始 | 専用非公開環境・戻し方・fault注入許可・停止条件・fixture値・SEP-08相対許容/有限資源/計測oracle受理。模擬と実対向のscopeを固定。**未達**。 |
| G05-V 実Client表示 | 操作ごとに表示/再試行/結果不明/退出/切断/復旧導線を実Clientで確認。**not_run**。 |
| G05-R 後続受理 | 設計担当が対象operation/未実証を確認、レビュー担当が整合確認、受理者/証跡/判定を記録。**未受理**。 |

未決: Auth DB例外の安定した利用者状態、Legacy unknownのreceipt照合、Progress停止時に許可する移動/戦闘、住宅認可の長期停止時退出導線、枠別timeout/retry/保持と回復予算、正式SLO/RTO/RPO、分析collector採用と監査保証、運営判断者/通知先/判断期限。製品挙動が変わる事項は決定記録を先に固定し、経過時間のみを再開理由にしない。

## 7 後続引渡し票（候補）と採用時改版

| ID/版 | 利用先・対象経路 | 未実証 / 判定 |
|---|---|---|
| SEP-05-W0-FAILURE/0.1-draft | SEP-01: F08管理I/O/Build、F06中継。SEP-02: F02/F09/F10共用Progress枠。SEP-04: F04/F05/F09 Redis用途 | 正本/入口とfault案まで。全runtime/干渉測定/表示未実証。受理者=未定、受理証跡=なし、**未受理**。 |
| 同上 | SEP-03: F10住宅依存/停止/退出。SEP-07: mode/API/receipt版とpartial rollback。SEP-17: F05/F06/F07予約/lease/寿命/回復 | 採用設定/対向/復元/有限性未実証。**未受理**。 |
| 同上 | SEP-11/13/16/19/20:採用時に対象経路を指定し利用。その他05依存計画も利用operationを列挙して受理票へ登録 | 未採用追加は本版の受理範囲外。設計案の一般ルールだけで資産/削除/監査成功を保証しない。**未受理**。 |

上流改版時は利用先/対象operation/影響行/新旧hash/未実証を列挙し、影響する後続の再確認まで当該統合を保留する。無関係な最小実証を止めない。

SEP-21採用時はscope別unavailable_closed、stopping_unconfirmed、classification_cache_unavailable、classification_change_pending/aborting、保存receipt優先、非支配/参照なし操作継続、長期閉鎖判断者/期限を上位計画の決定記録に合わせ追加する。暫定1秒を実測値にしない。cache破損時の閉鎖方針はユーザー判断前に確定しない。

SEP-11実ハンドラ/保存先採用時は、単独復元→最新tombstone/完了報告再適用まで対象保存先の公開/更新/参加遮断、無関係機能の継続行を追加する。未登録のハンドラを登録済み/復元済みと記録しない。

## 8 今回の確認範囲

実施: 上位計画/プロジェクト正本読取、作業ツリー確認、上記コードの静的読取、文書自己確認。既存dirtyを保持し、新規本書だけを作成。未実施: build/test/lint、実DB/Redis/サービス操作、実Client、復旧・負荷・故障注入・採用設定確認。AC-SEP-05-1〜3は未判定、実装/本番/性能合格ではない。
