# seamless-gateway 移植設計

対象は Linux / C++20 の Gateway 実行ファイル。Unity と C# E2E をそのままクライアントとして使う。仕様の優先順位は現行公開 Gateway の起動経路、実際の受信と副作用、対応する C# 試験。以下は移植案であり、C++ Gateway の実行結果はまだない。

- [ソース・受信割り当て](SOURCE-MAP.md) に 105 ファイル、41,182 行、うち GatewayServer.cs 全 9,817 行の連続区間を掲載した。
- [契約・試験台帳](CONTRACTS.md) は E2E 84 ケースのフィルタ、同期箇所、HTTP パス、Redis キーと Lua の参照表である。以下でファイル名だけを記した C# の基点は backend/gateway/GatewayServer。

## プロセスの寿命

1. GatewayServer.cs:581–649。引数は警告して無視する。security、初期 zone 名、admin store、artifact policy、compiled protocol、lease を検査。公開物は Remote のみ。旧 DB 変数は空でも存在すれば拒否する（GatewayRemoteArtifactHooks.cs:13–39）。lease は既定 30 秒、6–300 秒、更新は 1/3、入場は 1/2。プロセスごとの環境変数と上書き条件は [E2E の環境表](../../backend/gateway/E2ETests/README.md) の通り。設定拒否は stderr と 78、秘密値を出さない。
2. GatewayExecutableRun.cs:129–249。容量積の検査、host generation の単独取得、前回の一時状態を初期化、composition、ZoneManager client、両 UDP manager を生成。client のアドレス変更を有効化。Remote zone manager に channel 3 policy を設定し、listen 前に両 listener を結線。quest → item → skill をロード。GatewayRunCore.cs:11–30 の選択順で remote lifecycle・command、guild/friend、placement、zone event、replacement、fresh-auth drain、transfer、lease 検証、gather/lifecycle recovery、event bridge を生成してから packet 登録、UDP listen、初回 tick。中途失敗も同世代だけを片付け、Main は 78。
3. GatewayServer.cs:674–696。独立した HTTP listener で /metrics を開始し、UTF-8 行を flush する。E2E は metrics TCP 接続と stdout の `Gateway listening on UDP` の両方を待つ。成功行の残りも両ポート・sleep 値を含めて移す。Linux は Windows multimedia timer の begin/end を呼ばない。PrivateRuntimeControl は Windows 専用。Linux は common::ShutdownSignal で SIGTERM を loop に通知し、5 秒の E2E 停止猶予内で閉じる。Windows 移植時の pipe は backend/Shared/PrivateRuntimeControl.cs と対にして別途確認。
4. GatewayServer.cs:767–803 の 1 tick は次の順序を保持する。starter town → client poll → zone poll → channel 3 activation → zone event completion → zone event tick → current admission ごとの gather authority 通知 → gather permit tick → gather recovery → lifecycle recovery → normal replacement tick → disconnect → replacement diagnostic → fresh auth tick → remote transfer → exhausted disconnect → player query → NPC query → 非 Remote のみ legacy save → remote progress → replacement successor → fresh auth drain → realtime → targeted → ghost topology refresh → admin topology refresh → ghost drain → lease renewal。末尾 lease 判定は次の housekeeping と同じ期限で二重更新を防ぐ。
5. GatewayServer.cs:698–741,809–822。steady_clock で開始間隔を記録。初周から 15 ms ごとの housekeeping で transfer timeout、party invite、recovery attempt、recovery disconnect、lease、admin timeout の順に走査し、sessions/zones/peers・deferred sends・zone queries・zone event・save の gauges を更新。毎周 client → zone の pending flag を先に落として trigger_update。housekeeping の周だけ両 socket 統計を採取。work duration を観測し GATEWAY_LOOP_SLEEP_MS（非負、既定 1、0 は sleep 無し）待つ。15 ms は累積 tick 数で近似しない。ghost の drain 250 ms、flush budget 10 ms、topology と remote invalidation の通常更新 2 秒、idle targeted poll 20 ms（93–100）。
6. ループ例外は stderr に種類を出し終了 1。通常停止 0。GatewayServer.cs:744–763、GatewayExecutableRun.cs:250–323。timer 復元 → private control → metrics → host。入場 lease を解放し、replacement/fresh-auth と recovery、event 受付を止めて channel 3 capability を無効化し session を終了。client → zone socket → legacy save drain → friend → guild → event bridge、lease/event client、event runtime → recovery → remote runtime → ZoneManager → composition → transient state → active generation 解放。破棄は冪等、部分構築にも同じ順序を適用。最後の generation 解放より前に古い worker の callback が次世代へ入る経路を切る。

## 最初に固定する型・所有権

host の担当が gateway/include/seamless/gateway/{state,ports,send}.hpp を提示する。下は境界宣言案。実際の packet は netpacket の生成型を使う。PeerKey は socket を含めて一意にし、同じ接続の NAT rebinding で同一性を保つ。再接続は新しい incarnation。SessionKey は userId、authSessionId、Gateway sessionId を別フィールドにし、相互変換を暗黙に行わない。

```cpp
enum class SocketSide { client, zone };
struct PeerKey { SocketSide side; lnl::NetPeer peer; uint64_t incarnation; };
struct SessionKey { std::string session_id, auth_session_id, user_id; };
struct ZoneKey { int32_t runtime_id; std::string manager_id; int64_t generation; };
struct QueryFence { int64_t owner_fencing_token; int32_t query_version; };
struct Clock { virtual common::AuthTime utc() const = 0;
               virtual std::chrono::steady_clock::time_point monotonic() const = 0; };
struct Entropy { virtual void fill(std::span<std::byte> bytes) = 0; };
struct MainState { SessionTable sessions; ZoneTable zones; PendingRoutes routes;
                   DeferredSends sends; HostGeneration generation; };
struct SendPort { bool enqueue(PeerKey, std::span<const std::byte>, uint8_t channel,
                               lnl::DeliveryMethod); void flush(); };
void tick(MainState&, Ports&, Clock&, Entropy&);
```

SessionTable は session の寿命と client peer からの索引、ZoneTable は id/name/managerId/peer/address と outbound pending を所有する。PendingRoutes は query version、handoff/NPC の待ち列、旧 zone の grace を所有。業務状態は各モジュールが所有し、MainState& は loop 内の呼出期間だけ借用する。Session の参照同一性が必要な replacement は安定した handle と世代を使う。入力 buffer は callback 内で消費、保留する場合だけ所有バイトをコピー。worker へは immutable request と fence、戻り先のみ渡す。metrics thread が読むのは common::Metrics に発行した値のみ。Async bridge・InMemory store 内の共有構造と可用枠だけを同期する。

transport は NetChannels.cs の通常 3 channel（0 gameplay、1 control、2 movement）、Remote の zone 側のみ追加の 3 zone-event。control は ReliableOrdered、gameplay relay は元の channel と delivery method を維持する（GatewayServer.cs:8938–8991,9023–9091）。ack 前の payload は最大 128 件・計 1 MiB、ack 待ちは 5 秒（69–74）の buffer、nonce 一致後に順次流し、期限/容量超過は fail closed。Remote の control 送信は transaction 中も即時に行う（GatewayRemoteArtifactHooks.cs:75）。条件を満たす realtime effect のみを保留し、最外側の commit で presence を先に適用し、abort では未実行の effect を破棄する（GatewayServer.cs:9325–9441）。READY は listen と同義にしない。event capability・registration generation・binding ack の各条件を別に持つ。

GatewayExecutableRun.cs:432–504 の UDP ポートの既定は client 9050、zone は client + 1（GatewayServer.cs:31–39）。client 接続許可は connected < 9999 かつ接続キー一致。zone socket は inbound connection request を全件拒否し、Gateway 起点の outbound 接続に登録を結び付ける。channel 3 の event を別 channel に載せた場合も拒否する。3 は ReliableOrdered、movement snapshot の配送は 2/Sequenced（GatewayServer.cs:6228–6233,8422–8427）。SendPort の span は返る前にコピーまたは同期送出する。

GatewayState.cs:111 以降の GatewaySession は session key、client/active/prewarm/retiring peer、transfer sequence、owner token、query fence、progress consumer と attempt generation、binding nonce と ack 待ち列を同じ lifetime に置く。ZoneConnection（252–282）は runtime ID、manager ID・generation、座標原点、boot lifecycle、peer、connection attempt、registration reference と host generation を保持する。アドレスは ZoneTable の副索引。worker が照会する registration-is-current は immutable registration に付随する atomic bit として寿命を延ばし、旧登録時の遅い返答を棄却する。API の骨格は次の通り。lookup で返ったポインタは tick をまたいで保持しない。

```cpp
GatewaySession* SessionTable::find_by_client(PeerKey);
GatewaySession* SessionTable::find_by_id(std::string_view session_id);
ZoneConnection* ZoneTable::find_by_peer(PeerKey);
ZoneConnection* ZoneTable::find_by_manager(std::string_view manager_id);
bool PendingRoutes::is_current(SessionKey const&, QueryFence) const;
void DeferredSends::commit(SendPort&);
void DeferredSends::abort();
```

## 並行実装の単位

各行は一つの所有単位。標準の生成先は gateway/src/<単位>.cpp と gateway/include/seamless/gateway/<単位>.hpp、単体検査は gateway/tests/<単位>_test.cpp。host は main.cpp と CMakeLists.txt も持つ。gameshared は純粋な形式・カタログを server-cpp/gameshared に出し、gateway 側の同名単位は peer と projection の glue を持つ。検証列は移す GatewayServer.Tests のクラスと、依存統合後に期待する既存 E2E の FullyQualifiedName 部分一致。モジュール単独ではプロセス E2E は成立しない。

|単位|責務・保持する状態|先行する契約|公開境界案|単体 → E2E フィルタ部分文字列|
|---|---|---|---|---|
|host|開始・終了、設定、metrics、tick 順を所有|—|`int run(StartupOptions, Ports&)`|GatewayRunCoreTests → GatewayPortBoundaryTests|
|transport|UDP、peer 索引、送信トランザクション、フラッシュフラグ|host 型|`bool send(PeerKey, Frame); void poll(SocketSide); void flush()`|GatewayTrafficActualUdpTests → GatewayPortBoundaryTests|
|session|認証、session table、lease/presence、切断と再入場|host, transport, stores 契約|`void hello(PeerKey, Hello); void terminate(SessionKey); void renew(Utc)`|GatewaySessionLeaseTests → ValidTokenAndRegisteredZoneEstablishASession|
|placement|ゾーン索引、予約、join・転送・prewarm・NPC・再取得、query fence|session, transport, gameshared|`void query(JoinIntent); void apply(ZoneResult); void tick(Utc)`|ZoneQueryFenceTests → ZoneTransfer_RoundTripsWithPositionAndVelocity|
|stores|Redis 接続、ownership、presence、invite、pub/sub と stream adapter、in-memory 実装|host 型|`Stores compose(StoreOptions); Lookup lookup(SessionKey); void subscribe(Inbox&)`|RedisRealtimeIntegrationTests → TwoGatewaysAndTwoZoneManagers_StartWithSharedExternalStores|
|topology|ghost lease と隣接変換、targeted 配送・順序・重複排除|placement, stores, transport|`void relay(GhostUpdate); void drain_targeted(Utc); void refresh(Utc)`|TargetedForwardingTests → GhostUpdateAndRemoveCrossGateways|
|social|party、guild、friend、chat の状態、invite・revision、非同期 read/command と再配信|session, stores, progress HTTP 契約|`void handle(PeerKey, SocialRequest); void drain(Utc); void reconcile(Utc)`|GuildRealtimeCoordinationTests → ClientsOnTwoGateways_ReceiveScopedRealtimeStateAndTargetedPackets|
|gameshared|カタログ・ゲーム状態・判定・表示用射影、adventure・starter town|host 型, transport/session 契約|`Catalogs load(Paths); void handle(PeerKey, GameRequest); Digest hash(Command const&)`|ItemCatalogFingerprintTests → FullAdventureJourney|
|progress|Remote HTTP admission、intent、command、projection、世代、容量、旧 progress 分岐|session, gameshared, stores 契約|`Submit submit(Intent); void drain(MainState&); void invalidate(UserKey)`|RemoteProgressCoordinatorTests → GatewayProgressTimeoutE2ETests|
|recovery|イベント outbox、cleanup tombstone、permit、正常置換、切断・回復の証明、再送|placement, progress, transport|`void tick(Utc); void on_completion(FencedResult); void retire(SessionKey)`|GatewayLifecycleRecoveryActualHostAcceptanceTests → DisconnectingNotifiesTheZoneAndReconnectingRestoresProgress|
|admin|管理者 allowlist、zone nonce、応答期限、world store、build queue|session, placement, transport|`void handle(PeerKey, AdminRequest); void sweep(Utc)`|AdminWorldStoreTests → AdminClientE2ETests|
|transfer|remote 転送 orchestration、skill handoff、placement 切替・retire receipt|placement, progress, recovery の送信・照会契約|`void begin(TransferIntent); void on_receipt(PeerKey, Receipt); void pump(Utc)`|GatewayTransferPlacementCoordinatorTests → NormalAdventureNormalTransfer|
初手は host の共通ヘッダ、transport の送信ポート、stores の ownership/lease 契約、progress の request/completion 型、gameshared の golden vector 仕様を同時に固定する。第1組は host の起動殻、transport、stores、共有 codec。第2組は session/placement、social の純粋状態、progress の HTTP adapter。第3組は topology、admin、ゲーム handler、recovery。transfer は placement 切替と recovery の retire 契約が固定された時点で開始できる。host の最終配線を最後に結合する。相互依存は constructor で read-only lookup と送信 port を注入し、別単位の内部表を公開しない。

## 完了キューと背圧

Task.Run と外部 async I/O は worker executor、ConcurrentQueue は producer が複数の型別 FIFO、SemaphoreSlim は時間制限付き permit、Interlocked は atomic exchange/CAS/counter、lock は store または coordinator の短い mutex に対応する。async の await 中に mutex を保持しない。ユーザー直列化は論理 permit として保持し、ネット待ち中に worker 全体を占有しない。型別に drain 上限と順番を維持し、遅延・満杯・取消は各 C# 戻り値に翻訳する。キューの種類を一つの無制限 FIFO に統合すると先行ユーザーの遅延が無関係な処理へ伝播する。

|producer の結果|main の適用点・条件|
|---|---|
|ZoneManager の GetZone / NPC|CompletedZoneQueries / CompletedNpcZoneQueries → 7894 / 7482。owner token、query version、元 zone/session を再検査。ReleaseZone の await 後に直接書く 7989–7994 は C++ では release-result を同じ placement drain へ戻し、両 fence が一致した場合のみ予約を clear。|
|Remote admission / refresh apply / refresh completion / command terminal|RemoteGatewayAdmissionBridge の3列と RemoteProgressCommandBridge → 3653–3715。投影の prepare → publish と invalidation ack の順序を維持。gather projection candidate と recovery refresh は 3744–3844。|
|Guild mutation/read、Friend、realtime|各 bridge の型別 completion → 3855–4209。現在の accepted session を再検査して snapshot、terminal、invite。Redis subscribe callback は payload をコピーし、chat/party/guild の各 incoming を 1225、1267、1413、3941 で drain。|
|placement admission、orphan close、transfer placement|5108–5198 で current admission を検査。tombstone の task 完了を 5318–5400 で poll。GatewayTransferOrchestrationHostBinding.cs の PumpRemoteTransfers が placement completion を処理。|
|Zone event transport、lease validation、recovery、replacement|6127–6256 で event terminal と refresh。gather/lifecycle 各 Tick と normal-replacement、fresh-auth は内部の非同期完了を取り込み、現世代の control sink へ渡す。permit は stale/dispose 時にも厳密に一度返す。|
|targeted、ghost topology、admin topology と legacy save|targeted poll 完了 8485–8500、ghost 更新 7584–7673、admin refresh は tick の順序に従う。legacy save の drain は公開 Remote artifact の no-op を維持。|

HTTP は common::HttpClientPool の手前に各 C# client 専用の admission gate を置く。Normal、Guild、Friend、ProgressEvent、ZoneOutboxLeaseValidation、LifecycleRecovery は各既定 16 実行 + 32 待機、待ち 1 秒、送信後 3 秒。LifecycleRecovery の FIFO slot gate を保つ。Normal の client queue と per-user coordinator queue と request timeout は独立。空白は既定、指定時は 1–30 整数秒、無効値は listen 前に 78。RemoteProgressCoordinator.cs:28–39 は既定 32,768 users、各 8 pending、32 KiB、直列 permit 1。待機取消、timeout、HTTP のエラー、古い完了は異なる結果。ホスト停止は stop_token と世代無効化、待機の解除、進行中の要求の cancel、破棄・join。common の公開 HttpCall は timeout を持つが呼び出し別の cancel handle は未確認。worker 側の物理中断に対応できない場合は bounded deadline で終了を待ち、遅い完了を隔離。停止猶予を超える設定での実測は必要。

完了を FIFO に載せない C# の経路も保持する。GatewayAdmin.cs:304–307 と GatewayServer.cs:7603–7607 は topology future の完了を poll。GatewayGatherPermitCoordinator.cs:475,500 は replay と HTTP、GatewayGatherPermitRecoveryCoordinator.cs:254–265 は lease validate と query、GatewayLifecycleRecoveryBootstrapCoordinator.cs:831–964 は lease と checkpoint/claim/lifecycle/event/gather の応答を entry ごとに poll する。いずれも未完了なら次周へ戻る。RedisGhostTopology.cs:184–189 の batch は各 slot の結果を同じ添字に対応させる。8485–8500 の targeted は同期 drain 後の次回時刻の更新であり、worker の完了ではない。

## 外部契約

Redis の既定 prefix は seamlessmmo。GatewayComposition.cs:142–221 の factory だけが implementation を選ぶ。Memory は local ownership/presence/rate-limit/party/invite と null bus。Redis は対応する store と3 bus、targeted publisher/consumer、ghost topology/zone epoch を生成する。session directory と guild store は双方で in-memory。Redis 選択時の接続失敗は起動失敗。障害時に local に切り替えると二重 owner が生じる。

- ownership/presence/party は prefix + `:{gateway-realtime}` 配下。fencing counter、index、revision、invite expiration と Lua の KEYS/ARGV を一体で移す。chat-rate は別 root。guild invite の revision と user key は RedisGuildInviteStore.cs:181–183。Pub/Sub は prefix + `:realtime:chat`, `:realtime:party`, `:realtime:guild`。JSON の命名、enum、時刻・文字列長、除外する自 gateway の条件も元の envelope codec に従う。
- TargetedForwarding.cs:150–158,185–279,442–462。stream は `{gateway-forward}:target:<gateway>:reliable|movement`（prefix と区切りを先頭に追加）。group は `target:<gateway>:reliable|movement`、consumer は gateway ID + '-' + Guid N。XGROUP CREATE 0-0 MKSTREAM、BUSYGROUP のみ既存扱い。reliable は自分の pending と idle を過ぎた他 consumer の claim を stream-id の数値順で連続処理し、先行 pending を追い越さない。movement は session/fence の最大 sequence、dedupe は messageId。受理・再試行・破棄に応じた XACK の位置を sink 呼出しの前後で変えない。
- RedisGhostTopology.cs:46–85,184–251。registry と同一 hash slot の `{zone-registry}:ghost-topology` に epoch/lease/bus/control/route-targets。ghost は stream cursor で XREAD。targeted の consumer group を流用しない。RegistryCheck と lease を同じ Lua 呼び出しで確認し、ネットワーク分断から復帰した旧 owner の publish を拒否。
- hiredis は context を接続所有スレッドに限定。元が同期の ownership/commit 判定は同じ tick 内で結果を得て判断する（専用接続で同期、または専用 worker への同期依頼）。元が並行な I/O と Pub/Sub は独立接続とキューを使う。SCRIPT LOAD → EVALSHA、NOSCRIPT に限って再ロード。応答喪失で成功不明の mutation は自動再送せず元の fence/revision で再照会する。切断した subscription は再接続・再購読し、失われた通知の回復は C# の reconcile と stream pending 処理に任せる。
- 外向き HTTP の exact route は契約台帳。Normal/Guild の標準 JSON は X-Progress-Secret を付け、redirect を禁止し、要求 4 KiB・応答 1 MiB を上限とする。Normal/Guild/Friend/Event/LifecycleRecovery は Progress、outbox lease validate のみ ZoneManager の HTTP。service secret と validator credential を混用しない。ZoneManager の RPC は backend/Protos/ZoneManager/gateway.proto の GetZone、ReleaseZone、GetRuntimeZoneTopology を protobuf + common の unary gRPC-Web とし、HTTP status と trailer の grpc-status を両方検査。GetZone の session-id、ownership-fencing-token、zone-query-version、反復 excluded-zone-id と deadline（通常 12 秒、回復 3 秒）を 7841–7893 に合わせる。NPC は空 session-id、release は sessionId 本文 + 2 fence headers、GetZone で代用しない。
- common::validate_auth_token に UTC と AUTH_TOKEN_SECRET を渡し、署名済み userId と申告を Ordinal で比較。Remote は stable な非ゼロ v3 authSessionId を要求する（GatewaySecurityOptions.cs:219–284）。development fallback の許可条件を remote admission に継承しない。zone secret と nonce は固定時間比較。/metrics は GatewayMetrics.cs と GatewayServer.cs の計測点に対応する名前・label 値・histogram bucket をそのまま common::Metrics で登録し、初期ゼロ系列も C# exposition と突合する。

## ワイヤとカタログ

netpacket/report.md の 196 型・392 vector は外側の packet の照合記録。UDP 上の NetPacketProcessor header と domain 固有の digest を混同しない。gameshared の担当は下記を副作用なしの codec として Zone/Progress 担当にも提供し、各端点で別々に再実装しない。

|契約|移植境界と単体検査|
|---|---|
|LifecycleRecoveryWireProtocol|回復要求の正規化バイト・digest と semantic validation を移す。派生 packet の外側は生成済み。LifecycleRecoveryWirePacketTests で空・上限・順序・不正長。|
|ZoneTransferSkillHandoffProtocol / ZoneTransferOrchestrationProtocol|admission と cooldown の独自バイナリ→Base64、orchestration の canonical request と MAC 入力を再現。TransferSkillHandoffTests / ZoneTransferOrchestrationProtocolTests の C# バイト列を両端で比較。|
|ZoneProgressEventSavedBytesCodec|backend/Shared の ZPEV の version、kind、長さ、UTF-8、フィールド範囲を decode 前に検査。ZoneProgressEventDecoder.cs が読む journal bytes を C# の valid と truncated corpus に照合。|
|ZoneFramePayload|GatewayServer.cs:9092–9240 の binding nonce と既存 payload を生成済み ZoneFramePayloadPacket で包む。内側を再serialize せず元 bytes を保持。client の ack 以前・以後と stale ack の配送順を調べる。|
|NormalProgressCommandHash / ZonePlacementSwitchCanonical|フィールドの規定順、空値と UTF-8 のバイト長を保存。前者は big-endian int32/int64、ドメイン文字列 normal-progress-command-v1、SHA-256。C# の非 ASCII、空、境界値で中間バイトと最終文字列を比較。|
|quest/item/skill|既定 quests.json、items.json、skills.json とパス上書き・fallback は GatewayServer.cs:844–899、csproj の publish content。パース失敗は各 empty + 個別機能停止ログ。Remote の bundle fingerprint 検証は別の起動条件。ItemCatalogFileTests / QuestCatalogValidationTests / SkillCatalogFileTests / ProgressCatalogBundleFingerprintTests で一致を見る。|
|StarterTownGameplayCatalog|unity/Assets/_Shared/Scripts/StarterTownGameplayCatalog.cs のコード内定数と判定を同じ型幅で移す。ファイル設定を増やさず StarterTownGameplayCatalogTests の期待値を共有する。|

公開 csproj が Compile Remove する domain ファイルも割当表に含む。ProgressDomain のリンク元として共通化し、Gateway に同じ定義を二重リンクしない。GatewayRemoteArtifactHooks の legacy stub と TradeProof handshake の拒否応答も外部契約。今回の機能削除提案は 0 件。

## 段階受入と残る判断

1. 起動境界は GatewayPortBoundaryTests、設定拒否は GatewayProgressStartupE2ETests と GatewayRemoteArtifactStartupE2ETests。最小 host を開始し metrics + stdout、二つの socket と誤った側からの接続拒否を観測する。
2. 認証と配置は TamperedAndExpiredTokensAreRejected → ValidTokenAndRegisteredZoneEstablishASession → UnityAuthClient_V2SessionJoinsRemoteZone。公開構成は Remote 必須なので、最初の正のログイン時点から Auth/Progress/ZoneManager の実 C# を併用する。
3. 転送、snapshot、ghost は ZoneTransfer_RoundTripsWithPositionAndVelocity、ZoneCoordinateFrames_TranslatePrewarmTransferNpcAndGhostAtNonzeroOrigins、binding/timeout 系。party/guild/chat と targeted の分散確認は Phase6RealtimeE2ETests。Remote の command と projection は GatewayProgressTimeoutE2ETests、AdventureTrailRemoteE2ETests と quest/skill 系、管理機能は Admin 各 class。
4. lifecycle の復旧証明に専用 E2E class はない。GatewayServer.Tests の GatewayLifecycleRecoveryActualHostAcceptanceTests と GatewayLifecycleRecoveryBootstrapCoordinatorTests を移し、checkpoint、旧世代の遅延通知、重複終端を検証する。E2E の再接続だけで代替しない。最後に MultiGatewayE2ETests と Phase6FailureE2ETests で分散、Redis 断と復旧を通す。
5. 全体のコマンドは `./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gateway/seamless-gateway -Filter 'Hosting!=ManagedArtifact'`。基準の全 C# 84 件中 Linux 81 pass、3 skip は既存 README の記録。1 件は managed PE 専用なので native フィルタ対象は 83。周辺サービス単独、Windows 2 件、Unity artifact 必須 1 件は台帳で区別する。各段のフィルタは `FullyQualifiedName~<部分文字列>`、複数は | で結合する。ここでの test 名は予定する判定条件であり、今回は未実行。

|論点と根拠|判断案・照合方法|
|---|---|
|ZonesByAddress.Values.FirstOrDefault（GatewayServer.cs:9611）と辞書列挙|unordered_map の任意順を使う選択か挿入順索引を併設する選択がある。選出・送信順が観測可能な箇所は後者を推奨。削除再登録を含む C# trace を採る。|
|finite guard 7284–7304 と非ゼロ原点の座標変換|float/double、演算順・丸め、NaN/Inf 拒否を C# と一致させる。高速数学を無効にし非零原点往復と境界値を比較。|
|Ordinal/OrdinalIgnoreCase、UTF-16 と UTF-8|ZonesByName は Ordinal（432）。設定・ID の比較を同じ lower-case helper に統一しない。非 ASCII、大小文字のみ異なる ID、補助平面文字を元の comparer と length 判定で照合。|
|UTC と Stopwatch、時刻精度|TTL/lease は UTC、housekeeping は monotonic。DateTime の 100 ns と Unix millisecond の丸めを変換関数に集約。expiry 同値、時刻巻戻り、sleep 0/1 の試験。Linux で Sleep(1) の実効周期は未計測。|
|乱数と hash|GatewayServer.cs:9094 は暗号乱数 32 byte の大文字 hex。対象 105 ファイルの `new Random(` と `Random.Shared` に該当はなかった。通常 Random の系列を再現する前提を置かず entropy fake で固定。PeerReferenceComparer.cs:33 の GetHashCode は参照同一性用。wire の packet hash は netpacket を使い std::hash を保存・送信しない。|
|例外と故障時の順序|GatewayServer.cs:754–756 の停止例外は握りつぶす。GatewayState.cs の ownership lookup 例外は false。Redis の BUSYGROUP 以外のエラーを成功へ変換しない。障害注入で終了コード、解放・再送・terminal の回数を照合。|
|並行変更中の LNL と common|現ヘッダに max_peers、address_changed/previous_endpoint、packets_count_in_reliable_queue がある。再接続・NAT 変更・channel 3 予約の C# 同等性は未確認。確定した版のヘッダで compile し GatewayTrafficActualUdpTests と NetPeerIdentityTests を実通信で照合する。|
|接続再試行と pool 停止|main 上の同期 Redis をすべて worker に移す案は入場判定と送信順を変える。同期境界維持を推奨。Redis 停止中の loop 遅延、HTTP 中断、pool 飽和の応答時間は未測定。Phase6Failure と短い queue/request deadline で C# と照合する。|

この文書の照合範囲はソース、既存 README、公開ヘッダである。native binary、C# 再実行による新規 golden vector、production 負荷での timing、一連の独立レビューは実装・受入時に確認する。

