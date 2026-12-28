# W0 / SEP-06 サービス呼出権限契約案

作成日: 2026-10-11 (Asia/Tokyo)。契約ID: `SEP-06-AUTHZ-W0`。版: `0.1.0-draft`。
状態: **設計候補・未受理**。コード棚卸しとfixture仕様のみ。実装、build/test、サービス操作、実DB/Redis/Zone/Client対向は `not_run`。既存計画の承認本文・ACを変更しない。

## 1 対象と読み取り基点

対象は現行userId主体のAuth、Gateway、Progress、ZoneManager、Unity Zone、管理、social、store入口。別プロセス化を前提にせず、同一プロセス内でもサービスID・許可カテゴリを分ける。SEP-06計画と00-roadmapの最小引渡しを具体化する。未採用機能は採用時改版とし、W0をその完成待ちにしない。

`AGENTS_20260909-1633.md`を読んで適用した。これはプロジェクト固有正本であり、Drive共通規約の最新版を取得した証拠ではない。今回Drive接続や共通命名規約の更新確認はしていない。ローカルcheckoutには多数のtracked/untracked既存変更がある。以下の根拠は**現在のdirtyコードの静的確認**で、HEADや配備済み版と一致するとは主張しない。秘密の生値・稼働接続文字列は取得しない。実装担当は使用直前にsource hash/対象ファイルhashを固定し、並行差分を再照合する。

## 2 現行資格と実行入口の棚卸し

表中のservice IDは次節の**提案**とは区別する。現行のヘッダ名・環境変数名は資格の生値ではない。

| 現行入口 / 想定呼出元 | 現行認証・操作範囲 | 正本・世代検証 / 欠落 | コード根拠 |
|---|---|---|---|
| Auth gRPC Register/Login / Client | password認証後HMAC authToken V3発行。service資格ではない | userId・AuthSessionIdを含む。Authのtoken寿命は24時間設定。サービス別権限や即時失効をこの事実から導かない | [AuthGrpcService.cs](../../backend/gateway/AuthServer/AuthGrpcService.cs:113), [Login発行](../../backend/gateway/AuthServer/AuthGrpcService.cs:183), [AuthServer.cs](../../backend/gateway/AuthServer/AuthServer.cs:12) |
| Auth ValidateToken / トークン検証呼出元 | HMAC検証と監査。読んだメソッドにservice IDのallowlistはない | token署名・期限をcodecで検証。対象session/ownerの最新正本を返す契約とは異なる | [AuthGrpcService.cs](../../backend/gateway/AuthServer/AuthGrpcService.cs:219), [AuthTokenCodec.cs](../../backend/Shared/AuthTokenCodec.cs:158) |
| Gateway Client接続 / Client | AuthToken + 宣言UserIdを検証。remoteはV3 stable auth sessionを要求 | session/peerに結び付く。通常経路の開発fallback設定を将来サービス認証fallbackへ流用しない | [GatewayServer.cs](../../backend/gateway/GatewayServer/GatewayServer.cs:3561), [remote](../../backend/gateway/GatewayServer/GatewayServer.cs:3664), [GatewaySecurityOptions.cs](../../backend/gateway/GatewayServer/GatewaySecurityOptions.cs:233), [remote検証](../../backend/gateway/GatewayServer/GatewaySecurityOptions.cs:271) |
| Gateway ZoneRegister / Zone、Zone GatewayHello / Gateway | `GATEWAY_SERVER_SECRET`の共通知識。Gatewayはconstant-time比較。Zone側は文字列比較 | 登録peer・Zone registryの信頼が後続操作の前提。共通鍵だけでは特定Zone/世代を主張する権限を区別しない | [Gateway登録](../../backend/gateway/GatewayServer/GatewayServer.cs:7055), [比較](../../backend/gateway/GatewayServer/GatewaySecurityOptions.cs:214), [Zone hello](../../unity/Assets/_Server/Scripts/GatewayConnector.cs:999), [登録peer](../../unity/Assets/_Server/Scripts/GatewayConnector.cs:50) |
| Progress HTTP全入口 / Gateway各client | `PROGRESS_SERVICE_SECRET`を起動時取得し、`X-Progress-Secret`を単一比較。認証後に全mapped APIへ到達可能 | service ID/API用途の入口分離なし。これは業務チェック無しという意味ではない。healthも同middleware配下 | [起動](../../backend/gateway/ProgressServer/Program.cs:19), [middleware](../../backend/gateway/ProgressServer/Program.cs:128), [health](../../backend/gateway/ProgressServer/Program.cs:139) |
| Progress session/normal session、query/command / Gateway | 同じ入口資格。proof trade/killとcanonical normal/eventが存在 | normal canonicalはDBのsession/consumer tupleを照合。モード別の契約を混同しない | [routes](../../backend/gateway/ProgressServer/Program.cs:141), [normal](../../backend/gateway/ProgressServer/Program.cs:160), [query照合](../../backend/gateway/ProgressServer/NormalProgressService.cs:215), [command照合](../../backend/gateway/ProgressServer/NormalProgressService.cs:404), [tuple](../../backend/gateway/ProgressServer/NormalProgressService.cs:953) |
| Progress server events / trusted GatewayがZoneから中継 | 共通資格 + `X-Progress-Zone-Id` assertion | Gateway registry由来を想定。Progressはplacement/session/Zone/state等を正本照合。任意共通鍵保持者からのZone assertionをservice認可が識別しない | [入口](../../backend/gateway/ProgressServer/Program.cs:163), [信頼前提](../../backend/gateway/ProgressServer/ServerEventService.cs:33), [placement](../../backend/gateway/ProgressServer/ServerEventService.cs:119) |
| Progress placement prepare/activate/close/switch/cancel/orphan close / Gateway | 同じ共通資格。source/destination Zone header比較を追加 | current consumer/session/owner fencing + placement stateをDB確認。header一致を独立したZone認証とは扱わない | [routes](../../backend/gateway/ProgressServer/Program.cs:228), [header比較](../../backend/gateway/ProgressServer/Program.cs:269), [DB照合](../../backend/gateway/ProgressServer/ZonePlacementService.cs:362) |
| Progress invalidations read/ack / Gateway | 同じ共通資格。読取とackの権限区別が必要 | user/session/consumer契約を維持。readの権限からackを自動付与しない | [routes](../../backend/gateway/ProgressServer/Program.cs:183), [client tuple](../../backend/gateway/GatewayServer/NormalProgressClient.cs:432) |
| Progress Housing / Gateway Housing client | 同じ共通資格。単一APIのOperationにRead/Enter/CreateHome/家具更新/visitor変更 | DB current consumer照合 + home owner/visitor/revision。入口のカテゴリ分離もOperationで必要 | [route](../../backend/gateway/ProgressServer/Program.cs:187), [consumer](../../backend/gateway/ProgressServer/HousingService.cs:202), [operations](../../backend/gateway/ProgressServer/HousingService.cs:207) |
| Progress Friends / Gateway FriendProgressClient | read/command双方が同じ共通資格 | session/AuthSessionId/consumer/claim/Gateway instance/owner tokenをDB照合、pair revision。social更新は資産更新に昇格しない | [routes](../../backend/gateway/ProgressServer/Program.cs:260), [client資格](../../backend/gateway/GatewayServer/FriendProgressClient.cs:32), [正本tuple](../../backend/gateway/ProgressServer/FriendProgressService.cs:233), [操作](../../backend/gateway/ProgressServer/FriendProgressService.cs:241) |
| Progress Guild / Gateway GuildProgressClient | guild create/accept/leave/kick/replay/read/invite eligibilityも共通資格 | current consumer、所属・役職・招待revisionの業務判定を維持。API pathからOperationを固定する現行処理を維持 | [routes](../../backend/gateway/ProgressServer/Program.cs:245), [operation固定](../../backend/gateway/ProgressServer/Program.cs:311), [consumer](../../backend/gateway/ProgressServer/GuildProgressService.cs:287) |
| Progress lifecycle recovery / Gateway recovery coordinator | claims/current consumer/checkpoint/takeover/complete/inspect/advance/lease/recovered submitを共通資格で認証 | recoveryはactive gameplay資格と別権限が必要。lookupの厳密JSON property検証はservice認証の代替ではない | [routes](../../backend/gateway/ProgressServer/Program.cs:193), [厳密読取](../../backend/gateway/ProgressServer/Program.cs:282), [client資格](../../backend/gateway/GatewayServer/LifecycleRecoveryProgressClient.cs:34) |
| Gateway AdminRequest / ログイン済管理Client | `SEAMLESS_ADMIN_USER_IDS` allowlist、development token session拒否 | peerから認証済sessionを取得しAdminUserIdを再構成。現行allowlistは管理Operationごとの役割分離ではない | [AdminAuthorization.cs](../../backend/gateway/GatewayServer/AdminAuthorization.cs:10), [session許可](../../backend/gateway/GatewayServer/AdminAuthorization.cs:21), [入口](../../backend/gateway/GatewayServer/GatewayAdmin.cs:66) |
| ZoneManager Register/UpdateStatus / Zone | Registerはpeer IP/advertise host、runtime ZoneId条件。読んだ入口にサービス資格照合はない | UpdateStatusはzone-id + generation + caller IP + snapshot sequenceをstoreへ渡す。これはservice ID認証とは別 | [Register](../../backend/gateway/ZoneManagerServer/ZoneManagerServer.cs:255), [UpdateStatus](../../backend/gateway/ZoneManagerServer/ZoneManagerServer.cs:319) |
| ZoneManager GetZone/ReleaseZone/topology / Gateway | 読んだ一般query入口にサービス資格照合はない。session-id等metadata使用 | owner fencing/query versionと予約を照合。Dungeon admissionのみ専用gateway tokenで入口認証 | [query](../../backend/gateway/ZoneManagerServer/ZoneManagerServer.cs:396), [release](../../backend/gateway/ZoneManagerServer/ZoneManagerServer.cs:465), [Dungeon](../../backend/gateway/ZoneManagerServer/ZoneManagerServer.cs:479), [専用資格](../../backend/gateway/ZoneManagerServer/ZoneManagerServer.cs:581), [topology](../../backend/gateway/ZoneManagerServer/ZoneManagerServer.cs:589) |
| ZoneManager HTTP zones/drain/undrain / 運用caller | 読んだMap/アプリ設定範囲にHTTP認証middleware・service allowlistはない | drainは読み取ったgeneration/revisionによるCAS。callerが期待する世代の指定とは異なる。ネットワーク/proxy配備の保護は未確認 | [app配置](../../backend/gateway/ZoneManagerServer/ZoneManagerServer.cs:67), [一覧](../../backend/gateway/ZoneManagerServer/ZoneManagerServer.cs:104), [drain](../../backend/gateway/ZoneManagerServer/ZoneManagerServer.cs:151), [undrain](../../backend/gateway/ZoneManagerServer/ZoneManagerServer.cs:165) |
| ZoneManager outbox lease / active Zone、recovery、validator | Active/Recovery/Validator別credential、constant-time比較。Acquire/Renew/Release/Validate/Check | runtime generation/session/placement/mode/fencing/期限。すでに用途資格分離があるが、個々のholder service IDとのbindingは実証対象 | [資格](../../backend/gateway/ZoneManagerServer/ZoneOutboxLeaseHttp.cs:9), [API](../../backend/gateway/ZoneManagerServer/ZoneOutboxLeaseHttp.cs:42), [input](../../backend/gateway/ZoneManagerServer/ZoneOutboxLeaseHttp.cs:75) |
| store直接入口 / owning runtime | Auth SQLite、Progress Npgsql、Housing接続、Gateway social Redis、ZoneManager registry Redis、管理world filesystem | transport資格とDB/Redis/OS権限は別。稼働DB grant/Redis ACL/OS ACLは未読・未実証。同一processモジュールの論理ID分離はprocess資格漏洩の隔離ではない | [Auth store](../../backend/gateway/AuthServer/UserStore.cs:17), [Progress datasource](../../backend/gateway/ProgressServer/ProgressDatabase.cs:19), [Housing接続](../../backend/gateway/ProgressServer/Program.cs:40), [social Redis](../../backend/gateway/GatewayServer/RedisGuildInviteStore.cs:53), [registry Redis](../../backend/gateway/ZoneManagerServer/ZoneManagerServer.cs:39), [world store](../../backend/gateway/GatewayServer/AdminWorldStore.cs:49) |

これは上記入口の分類棚卸しであり、全handlerの形式的安全性監査ではない。ネットワーク境界・proxyの実配置や実際のgrantをコードだけから推測して補わない。

## 3 提案サービスIDとAPIカテゴリallowlist

以下は採用候補の論理principal。現在このIDで認証される実装はない。default denyとし、許可キーは `(environment, audience, serviceId, operationCategory, API version)`。URI一致だけで多機能Operationを許可しない。Caller指定のserviceIdやZone headerを信頼せず、credential登録台帳からIDを導出する。ヘッダの重複・未知カテゴリ・未知API版も拒否する。

| 提案ID | 許可候補（explicit allowlist） | 対象bindingと明示拒否 |
|---|---|---|
| `auth-runtime` | auth register/login/token issue/validateを提供、Auth user storeだけを所有 | Progress資産、social更新、Zone管理はなし。ユーザーtokenはサービスcredentialとして不受理 |
| `gateway-session` | normal session register、normal query、invalidations read/ack、GetZone/ReleaseZone/topology | 最新auth session/consumer/ownerをGateway instanceにbinding。資産command・管理・recovery・social更新はなし |
| `gateway-progress-reader` | normal/query、recorded-commandの結果読取（recovered系は除く） | authenticated actorに限定。readからsession発行・command・ackへ昇格なし |
| `gateway-progress-writer` | normal/commandの既存許可Operation、events、placementsの各操作 | player actor + peer認証/Zone registry由来context + source/destination placement/owner。管理・social・recoveryはなし。proof trade/killはIsolatedProof専用principalへ分離 |
| `gateway-social` | friends read/command、guild read/command/recorded-command/invite eligibility | actor user/session/consumerとmembership/permission/pair/invite revision。Progress資産、normal session、recovery、drain、管理は拒否 |
| `gateway-housing` | housing Read/Enter、ownerが行うCreateHome/家具/visitor変更 | home正本owner/visitor/revision + current consumer。normal asset、他人home更新、管理は拒否 |
| `gateway-recovery` | 明記したlifecycle-recovery各API、必要なrecovered結果照合 | 対象recovery claim/lease/current consumer/owner/runtime incarnationを限定。active sessionの新規ゲームcommandや一般管理はなし |
| `zone-runtime` | 自身Zone Register/UpdateStatus、drain状態read、active outbox acquire/renew/release/check、Gateway Zone登録と既存Zone packet | credential登録に許可runtime Zoneとincarnationを結合。別Zone generation、Recovery mode、validator、Progress直通、drain writeは拒否 |
| `zone-lease-validator` | outbox validateのみ | callerが必要とするlease対象だけ。lease発行/renew/release、active/recovery実行はなし |
| `gateway-dungeon-admission` | Acquire/Claim/Commit/Release/ReleaseMember | 正本Party/session/member + owner fence/sequence、期限。一般Zone管理や資産付与はなし |
| `admin-reader` | Gateway ListZones/GetCapabilities/ListWorlds/GetWorldMetadata、ZoneManager zones/drain read | 管理者user roleとruntime actorを両方検証。world書込・build・drain writeなし |
| `admin-world-worker` | 要件で採用したSaveWorld/LoadWorld/BuildWorldとworld管理Operationを列挙 | 対象world/Zone/revision/request ID固定、認証済管理actorの委任。資産/social/API全域権限なし |
| `admin-zone-operator` | 特定Zone drain/undrainと採用済topology管理操作 | caller期待generation/revision + operator役割。登録できたことを管理権限にしない |
| `health-probe` | 採用済health/metricsの最小読取 | user情報・store・資産・管理なし。既存health保護を無認証へ広げない |
| `isolated-proof` | proof用session/command/rewards/killを指定隔離環境だけ | canonical runtime/storeと資格を共有しない。proof成功をcanonical実証にしない |

必要な複数カテゴリは「明示複数資格を持つruntime」として台帳に記録する。Gateway process内で資格を分けてもprocess侵害からの隔離は保証しない。OS/process/DB分割が必要かはSEP-02/07/08で測る。本案は全process分割・全store分割を要求しない。

進行中Gateway中継を別socialサービスへ変える場合、Gatewayが検証したactor contextをaudience限定の委任として渡す。userIdや`...Validated=true`のみをsocialが自己宣言して正本へ送る方式は不採用候補。短期委任署名か正本での直接照合かは未決。socialサービスからasset APIへの委任は発行しない。

## 4 対象と世代の責務・判定順案

1. transport/credentialを検証し、台帳から環境・audience・service ID・credential ID・credential世代を得る。無効/失効/期限超過は拒否。未認証fallbackなし。
2. API version/path/category/Operationをallowlistと照合。認証成功でも別用途はForbidden。service IDによる認可は要求元の主体であり、userの業務認可を代替しない。
3. trusted peer/session/登録Zoneからactor contextを再構成し、userId/AuthSessionId/Gateway instance/zone/incarnationをbinding。委任署名方式を採用するならaudience、scope、対象、期限も検証する。
4. 正本TXまたは既存CASで最新`SessionEpoch/AuthSessionId/ConsumerEpoch/ConsumerClaimId/GatewayInstanceId/RoutingOwnerFencingToken`を検証。Zoneはruntime generation、placement、登録peer、lease/fence、source/destinationを対象操作に応じ照合。user auth session、consumer、Zone generation、owner fencing、credential世代は別カウンタであり相互代替しない。
5. social membership/permission/pair/invite revision、housing owner/visitor/revision、admin role/対象world revision、dungeon member/reservationをそれぞれ所有正本で照合。
6. 既存冪等ID・入力hash・順序・原子性・保存receiptを維持して実行。未認証/失効callerには保存済みreceiptも開示しない。正規認可callerの同一結果再送は再付与を起こさず、最新session照合を含む現行API契約を勝手に緩めない。認可メタデータを業務hashに追加する場合は既存再送互換を別途評価する。

受付キュー前に入口認可、不可逆更新直前にも失効/権限revisionの有効性を確認する案。失効とcommitの境界を単一の判定位置で定義し、既に確定した操作をcredential失効だけでrollbackしない。待機後の旧owner利用やrequest DTO変更は拒否。Progressはsourceを信頼するだけでなく既存正本検証を保持する。

## 5 資格発行・rotation・失効契約案

資格方式は**未決**。第一比較は既存内部保護を維持しつつサービス別のopaque secret + credential ID + server側登録台帳。mTLS/短期署名資格は配布・失効・proxy信頼・負荷を比較して決定する。単なるTLS選択やNetworkPolicyはAPI認可表の代替ではない。Auth token署名鍵、Gateway-Zone共有鍵、Progress service資格、DB/Redis login資格を同一鍵にしない。

台帳の必須項目候補: environment/audience/service ID/credential ID/credential generation/status/notBefore/notAfter/allowlist revision/許可instance・Zone/発行者/失効revision/更新履歴。公開metadataと秘密materialの保存先を分離し、秘密materialは既存秘密管理機構を候補とする。具体保存先・発行主体・鍵アクセス権は開始gateで決める。資格文字列や接続文字列は文書・結果JSON・例外・request/body dumpへ出さない。

rotationは `prepared -> dual_accept -> old_revoked`。新資格の導入を対象validator全体がACKしてからcaller切替、旧資格受付終了をACKし未完了要求を照合する。dual期間はaudience/service/category/instanceを増やさず、期限と対象callerを台帳で固定する。旧資格の回復やsnapshot rollbackで`revoked`をactiveへ戻さない。credential/allowlist最低世代は単調に保ち、復元したserviceは最新失効台帳と照合するまで対象受付停止。

緊急失効は双方向接続/再利用pool/待機要求も対象。既知台帳cacheの利用には有限期限を持たせ、更新不能で期限を超えた場合は**対象service/categoryの新規要求**を閉じる。確定receiptを扱う再認証済caller経路と対象外ゲーム操作を区別し、全ゲームを理由なく停止しない。監査停止時の拒否/継続もcategory単位で決め、永続監査必須の管理・資産新規更新についてbounded buffer満杯/期限超過を開始gateで固定する。全readを一律停止させるかは未決。

失効反映上限`T_revoke`、dual期間`T_overlap`、資格有効期間`T_credential`、台帳cache期限`T_cache`、時計差予算`E_clock`、失効commit境界、監査buffer件数/byte/保持期限は**未固定・未測定**。実証前に設計担当が具体値と時計/伝播算式を固定し、レビュー担当が受理する。`T_cache + 伝播/時計予算 <= T_revoke`等の成立をfixtureで測る。現状に即時失効やhot reloadがあるとは主張しない。SEP-11採用時にはuser失効/削除世代との関係を改版追加する。

監査候補はevent ID/時刻/非秘密credential ID/service ID/audience/category/allowlist revision/credential generation/結果/reason code/匿名化対象/判定した正本世代。secret/password/AuthToken/cookie/authorization header/connection string/個人情報の生値を含めない。例外は型と安全なcodeだけを出す。Auth監査に既存の非出力方針があるが全runtimeで守られることは未実証: [AuthAuditLog.cs](../../backend/gateway/AuthServer/AuthAuditLog.cs:12)。

## 6 最小fixture仕様（実行していない）

Fixture ID `SEP-06-FX-01`、版 `0.1.0-draft`。最小対向は一つのProgress経路でread/asset-write/adminの資格を分離し、既存内部認証・ネットワーク制約を保つ。admin経路はGateway AdminRequest/ZoneManager drainのどちらを実証するか開始前に固定し、架空のProgress admin APIを作って実装済み扱いしない。

| vector | 固定入力・注入 | 期待と直接検証 |
|---|---|---|
| AUTHZ-01 | 正規`gateway-social`資格 + 正規user tupleでnormal asset command/adminを呼ぶ | Forbidden、store副作用0、通常social操作は通る。同じ広い旧資格のまま分離完了としない |
| AUTHZ-02 | reader資格でquery/command/ack/session/recovery | queryのみ許可。正規asset writerは許可された更新のみ成功。異環境/audience/未知categoryも拒否 |
| AUTHZ-03 | credentialは正規、actor user/Zone header/source/destinationを他対象へ改ざん | bindingまたは正本で拒否、他対象更新0。全tupleを偽造してもpeer/委任/登録対象との不一致を検出 |
| AUTHZ-04 | 同sessionに新consumer/ownerが確定、旧session/consumer/owner tokenをキュー保持して送る | 旧世代拒否。受付直後→commit直前の競合も検証。新ownerの正規操作は継続 |
| AUTHZ-05 | Zone再登録後の旧runtime generation/placement、expired active/recovery lease、別holder、active資格のRecovery mode | 拒否。旧Zoneイベント再付与0、許可された保存receipt再送は原結果と一致 |
| AUTHZ-06 | admin actor偽装、非adminログイン、dev token session、旧role revision、予期しないworld/Zone revision | 管理更新0。認可済readerはreadのみ、workerも対象限定 |
| AUTHZ-07 | prepared新鍵/dual/old revoked、未知credential ID、旧allowlist、pool継続、validator一台更新不能 | 各段階の許可表どおり、期限後旧鍵0。全validatorの最終拒否時刻を`T_revoke`と比較 |
| AUTHZ-08 | 失効台帳snapshot復元/分断/cache期限、credential時計ずれ | 最新失効世代照合前は対象閉鎖。復元で旧権限復活0、対象外通常処理継続を確認 |
| AUTHZ-09 | 監査sink停止/buffer満杯 + 成功/拒否/例外経路 | 固定したcategory別閉鎖規則、有限性、秘密markerのログ/artifact非出現。秘密本物をfixtureに使わない |
| AUTHZ-10 | 同操作ID/hash再送、body変更、資格rotationを跨ぐ再送 | 同一入力は認可されたcallerへ同一receipt、再付与0。入力変更拒否。失効callerへのreceipt開示0 |

証拠予定先は既存SEP-06計画の`outputs/service-separation/SEP-06/<run-id>/`。今回作成しない。README/result JSONにはcontract ID/version、source/build hash、構成、時刻、trace/vector ID、秘密を除いた入力識別、期待/実測、validator ACK/拒否時刻、副作用、判定、欠測/not_run、停止条件、実fixture/DB/Redis/Gateway/Zone/Client範囲を記録する。AC-SEP-06-1/2/3はすべて未実行。実Client・実資産TX・現行配備保護の成功を模擬fixtureで代用しない。

## 7 未決事項と開始gate

| ID | 必要な決定/証拠 | gate |
|---|---|---|
| AUTHZ-D01 | 資格方式、issuer、保存先、proxy信頼、instance binding、資格ごとの責任者 | 初回入口実装前 |
| AUTHZ-D02 | 現行Gateway内複数clientのcredential割当とactor委任方式、追加allowlistの厳密Operation列挙 | 対象APIの実証前 |
| AUTHZ-D03 | `T_revoke/T_overlap/T_credential/T_cache/E_clock`とcommit/失効競合の直列化位置 | rotation/失効fixture前。値未固定ならAC-06-3判定不可 |
| AUTHZ-D04 | ZoneManager register/query/drainの現行配備保護、運用caller、期待generation/revisionの入力契約 | 当該入口の変更前。コード上不足を外部公開事故と断定しない |
| AUTHZ-D05 | 監査必須カテゴリ、停止時buffer/閉鎖、対象外継続、非秘密ID・匿名化保持期限 | 監査停止fixture前 |
| AUTHZ-D06 | DB grant/Redis ACL/OS ACLの実態と分割必要性、同一processで分離可能な脅威範囲 | store資格変更/分離採用前。W0コード契約案作成は進行可 |
| AUTHZ-D07 | 最小read/write/adminの対象API、使用版/環境/fixture入力、証跡のreview担当 | 最小実証前 |

## 8 後続引渡し記録候補

提供: SEP-06。契約 `SEP-06-AUTHZ-W0@0.1.0-draft`。成果物: 本許可表候補、正本/世代責務、rotation/失効案、`SEP-06-FX-01`。**受理者・受理証跡は未記入、未受理**。対象経路の採用行と未決D01-D07を後続設計担当/レビュー担当が確認するまで実装用固定契約としない。

| 利用計画 | 利用経路/追加改版 |
|---|---|
| SEP-01 | admin read/worker/operator、対象world/Zone revision、管理失効と監査 |
| SEP-07 | credential/allowlist/API版互換、rolling/切戻し/旧資格復活禁止 |
| SEP-09/10/12 | social membership/permission、actor委任。character主体を採用する時だけ対象拡張 |
| SEP-11 | user失効・削除ハンドラ/復元gateとの統合。未登録削除処理の完成をW0に要求しない |
| SEP-13/14/18/19 | 通知/read投影/資産claim/監査を採用時に別カテゴリへ追加、既存経済正本を迂回しない |
| SEP-16/20/21/22/24 | queue/job/catalog/reward/voiceの採用対象だけ権限・scopeを改版追加。W0の現行入口契約を未採用機能待ちにしない |

未実証: 全fixture、資格配布/失効期限、実store grant、runtime authz、復元、実Gateway/Zone/Client、性能、本番配置。判定は設計候補のみ。使用開始時には利用先/対象経路/採用版/適用条件/未実証/受理者/証跡を記録し、上流改版は使用版を上書きせず新しい版で提示する。影響API・失効・上限・監査・復元・互換を列挙し、下流の再確認前は旧受理版固定または当該統合を保留する。通知しただけで受理済みにしない。
