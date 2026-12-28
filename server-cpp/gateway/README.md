# seamless-gateway

Linux / C++20 の Gateway。実行ファイルはビルドルートの `seamless-gateway`。各単位は `include/seamless/gateway/<unit>.hpp` と `src/<unit>.cpp` を所有する。実装元との対応は [SOURCE-MAP.md](SOURCE-MAP.md)、外部契約は [CONTRACTS.md](CONTRACTS.md) を参照する。

## 単位を接続する

`src/host.cpp` の `register_units` は session、placement、stores、topology、social、gameshared、progress、recovery、admin、transfer の登録関数を呼ぶ。担当する `register_<unit>(Ports&)` に以下を登録する。

- `ports.on(Start::..., fn)` で生成し、`ports.on(Stop::..., fn)` で片付ける。停止は部分初期化からも呼ぶため、各単位の終了処理は冪等にする。
- `ports.subscribe<T>(side, channel, fn)` で生成型を受ける。各 socket / channel / packet 型の組み合わせに担当を一つ決める。引数の packet と raw gameplay の span はコールバック中だけ有効。
- `ports.on(Stage::..., fn)` で tick または 15 ms の housekeeping に参加する。呼び出し順は `src/host.cpp` の `tick` と `housekeeping` にある。`ports.config` は読み取り専用の起動設定。`ports.metrics` は executable で公開するメトリクス。
- `ports.connect_zone` は発信用の zone peer を返す。`peer_events` で接続成立と切断を受け、認証済み登録の後で `activate_events` を使う。`reliable_queue(peer, channel, ordered)` は stale peer で空を返す。
- `ports.gameplay` のハンドラが認可、座標変換、宛先を決定する。中継には `ports.send.enqueue(destination, bytes, source.channel, source.method)` を使う。チャネル 1 の通常応答には `ports.send_control` を使う。Remote では受信ハンドラの途中でも即時に送信される。

テスト専用の返信ハンドラの例。生成型の定義は `<packets.hpp>` にある。

```cpp
using Packet = seamless::netpacket::packets::ActivityLogPacket;
ports.subscribe<Packet>(SocketSide::client, 1, [&ports](PacketSource source, const Packet& packet) {
    ports.send_control(source.peer, packet);
});
```

## 状態と完了の所有

`ports.state`、セッション、ゾーン、経路、peer のリンク、送信トランザクションはメインループが所有する。状態型のコメントに書き込み担当を記載した。索引登録後に識別フィールドを変更すると検索できなくなるため、登録を取り消して新しいレコードを追加する。lookup の戻り値はコールバック内で借用する。別 tick と worker に渡す値には、コピーしたセッション識別子、socket 側・peer ID・incarnation の組、および操作固有の fence を使う。zone 登録の共有参照を保持する場合は immutable フィールドと atomic な current bit だけを読む。

`Ports::boot_utc` は host が起動世代を確保した直後、最初の startup callback の前に、差し込まれた `clock.utc()` から一度だけ取得する。social は `Start::stores` で Party / Guild 共用採番器を作る際にこの値を渡す。Redis 接続が秒境界を越えても両方の ID と採番器のログ用 prefix は同じ起動秒を使う。C# は GatewayServer.cs:657 で採取し、GatewayExecutableRun.cs:148 から GatewayComposition.cs:154 に渡す。BootUtc を直接読むメトリクスはない。

`Clock` と `Entropy` は Ports のコンストラクタから差し替えられる。lease は UTC、ループ周期は monotonic clock。binding ACK の検査、保留、タイムアウトは `send.hpp` を使う。ACK 後の業務 permit は `ports.binding_permit` に登録する。

CPU 計算は WorkerExecutor に値で渡す。既定の ports.workers は投入順に 1 本で処理する。独立した計算には WorkerExecutor(並行数) を生成して登録する。結果型ごとに CompletionQueue を共有でき、複数の producer の push はロック取得順で並ぶ。drain の件数上限には旧世代の破棄も含む。以下の compute と apply は単位側の関数である。

```cpp
auto queue = std::make_shared<CompletionQueue<std::string>>();
ports.on(Stage::player_query, [queue, &ports] {
    queue->drain(ports.state.generation, 32, [](std::string result) { apply(std::move(result)); });
});
// リクエスト受信時。request は所有する値で、session や NetDataReader を参照しない。
ports.workers.submit([queue, request, generation = ports.state.generation](std::stop_token stop) {
    if (!stop.stop_requested()) queue->push(generation, compute(request, stop));
});
```

HTTP は common::HttpClientPool に直接非同期要求を出す。Normal、Guild、Friend、ProgressEvent、ZoneOutboxLeaseValidation、LifecycleRecovery はそれぞれ専用の admission gate を持ち、16 件実行・32 件待機とする。各要求は待機開始から 1 秒で期限切れになり、送信開始からの期限は 3 秒。gate は空きが出たときに期限を再確認し、HTTP 完了コールバックが世代と結果を FIFO に積む。業務状態への適用は対応する Stage の drain で行う。

次は gate が実行枠を渡した時点の例。`generation` はメインループで要求受付時にコピーした世代、`permit` は最後の共有参照の解放で枠を返す単位側の型、`results` は `CompletionQueue<common::HttpResult>` の共有参照である。待機中の期限管理は gate が行う。

```cpp
call.timeout = std::chrono::seconds(3);
http_pool->request(std::move(call),
    [permit = std::move(permit), results, generation](common::HttpResult result) mutable {
        results->push(generation, std::move(result));
        permit.reset();
    });
```

各単位は Start フックで実行器に一意な名前を付けて登録する。たとえば CPU プールは次のように接続する。

```cpp
auto pool = std::make_shared<WorkerExecutor>(4);
ports.register_executor("placement-cpu", {
    [pool] { pool->close_intake(); },
    [pool] { pool->request_stop(); },
    [pool](JoinDeadline deadline) { return pool->join_until(deadline); }
});
```

HTTP の場合は同じ 3 操作を gate と pool の所有者に接続する。受付停止と取り消し通知は速やかに戻り、join_until は指定された steady_clock の絶対期限までに終了した場合に true を返す。期限が過ぎていれば完了の有無を即答する。3 操作は例外を送出しない。ホストは登録時に捕捉した共有参照を join まで保持する。HttpClientPool のデストラクタが取り消しと callback の終了待ちを行う。受付を閉じた後、request_stop で終了処理用スレッドへプールの所有権を移し、そこで破棄する。join_until でその終了を絶対期限まで待つ。実プールの登録例は RegisteredHttpPoolCancelsRunningAndQueuedCallsExactlyOnce を参照。

同世代内での再入場や再照会には、適用前に SessionKey と QueryFence も検査する。各単位は要求に期限を設け、自分の Stop callback で個別要求をキャンセルする。worker が使用する入力、HTTP クライアント、完了キューは worker 自身も寿命を保持し、停止時に reset される Ports や runtime の生参照を捕捉しない。

## ビルド・検証

CMake は C# Gateway と同じ原本から `items.json`、`quests.json`、`skills.json` を実行ファイルの隣に配置する。配備時もこのディレクトリを作業ディレクトリにするか、`ITEM_CATALOG_PATH`、`QUEST_CATALOG_PATH`、`SKILL_CATALOG_PATH` に各ファイルの絶対パスを指定する。

```powershell
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/gateway -G Ninja '-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;gateway'
./server-cpp/tools/dev.ps1 cmake --build /build/gateway -j4
./server-cpp/tools/dev.ps1 ctest --test-dir /build/gateway --output-on-failure
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gateway/seamless-gateway -Filter 'FullyQualifiedName~GatewayPortBoundaryTests|FullyQualifiedName~GatewayProgressStartupE2ETests|FullyQualifiedName~GatewayRemoteArtifactStartupE2ETests'
```

E2E は Gateway だけを差し替える。共有の /build/e2e への複数同時実行は避ける。`tests/gateway_test.cpp` の EchoHandlerPreservesFiveDeliveryMethods はテスト内で受信登録し、実 UDP で全配送方式の内容・チャネル・方式を照合する。

起動直後の C# と C++ の /metrics をそれぞれファイルに保存し、`python tests/compare/metrics.py managed.metrics native.metrics` を gateway ディレクトリで実行する。比較対象は gateway_ の HELP、TYPE、ラベルと初期値。ループ時間とソケット統計は系列を照合する。dotnet、process、prometheus-net 自身の計測は比較に含まない。C++ 版だけが出す gateway_litenetlib_receive_backpressure_drops（受信待ち行列が満杯で受け取りを断ったデータパケットの累計）も、スクリプトの NATIVE_ONLY で比較から外す。

## 後続担当の分担

|単位|最初に接続する境界|
|---|---|
|stores|Start::stores / Stop::stores。設定済みの Redis 接続先・prefix を受け取り、接続失敗を起動元へ返す。|
|session|session table の生成・削除、peer_events、lease_renewal。lease の二つの呼び出し点は同じ予定表を使う。更新時期はセッションごとに renew_interval の 0.7〜1.0 倍へ散らし、1 回の実行で最大 16 件とする。期限の半分を過ぎたものは件数に関係なく更新する。|
|placement|zone table、connect_zone、handoffs / npc_relays、query fence。outbound 接続成立後に登録を認証する。|
|gameshared|Start::catalogs と gameplay。カタログと座標・wire 変換は共有モジュール側の型を利用する。|
|topology|targeted、ghost_refresh、ghost_drain。受信した配送方式とチャネルを保つ。|
|social|realtime、party_invite と DeferredSends の effect。presence の確定は critical effect に置く。|
|progress|remote_progress と型別 CompletionQueue。apply 時に consumer、attempt、epoch を再確認する。|
|recovery|gather_recovery、lifecycle_recovery、recovery_attempt。旧登録の完了を current bit と世代で棄却する。|
|admin|admin_refresh と admin_timeout。起動時に確認済みの admin world / job directory を利用する。|
|transfer|remote_transfer、transfer_timeout、binding_permit。binding と現在の transfer sequence を別々に検査する。|

各ファイルは独立して実装できる。正のログインを通す統合は session・stores・placement・progress・gameshared の実装を必要とする。本段では業務単位の登録関数は空で、Redis composition の確立やゲームカタログのロードは業務単位の起動 hook の担当になる。

## C# との照合で補った起動条件

GatewayExecutableRun.cs の後半は、イベント容量の積をさらに 2 倍して replacement に渡す。積とその 2 倍の両方を int32 の範囲に収める。ZoneOutboxLeaseValidationClient.cs の生成時には validator credential の UTF-16 長 16–512 も要求される。E2E の環境表にある active / recovery lease secret は GatewayServer の設定読み取り箇所には現れず、Gateway が ZoneManager への検証に提示するのは validator credential。C# の起動直後は、ラベル付き系列の子がゼロ件でも対象 family の HELP と TYPE が出る。

## 第 1 段の検証記録（2026-11-22）

上記の CMake 構成を使い、`./server-cpp/tools/dev.ps1 cmake --build /build/gateway -j4` 相当のコンテナ内ビルドを実行した。最終ビルドログ /build/gateway/gateway-build.log の `warning:` は 0 件。以下はテストコマンドと出力末尾である。

```text
./server-cpp/tools/dev.ps1 ctest --test-dir /build/gateway --output-on-failure
77/82 Test #77: Gateway.EchoHandlerPreservesFiveDeliveryMethods ... Passed
100% tests passed, 0 tests failed out of 82
Total Test time (real) = 1.01 sec

./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gateway/seamless-gateway -Filter 'FullyQualifiedName~GatewayPortBoundaryTests|FullyQualifiedName~GatewayProgressStartupE2ETests|FullyQualifiedName~GatewayRemoteArtifactStartupE2ETests'
Results File: /build/e2e/results/_972f82ffac82_2026-11-22_14_40_30_net10.0.trx
Passed! - Failed: 0, Passed: 19, Skipped: 0, Total: 19, Duration: 18 s
```

全 82 件のうち gateway が 10 件、common が 16 件。5 配送方式の試験は外部 client → Gateway client socket → Gateway zone socket → 外部 zone で返信し、逆経路で client に戻す。実行ファイルに echo handler は入れていない。

C# Gateway の起動時 scrape は GatewayPortBoundaryTests の最初のケースで取得した。C++ の起動時 scrape と同じ比較スクリプトに渡した結果は以下の通り。初期系列のうち変動値を比較から外す対象はスクリプトで明示している。

```text
python server-cpp/gateway/tests/compare/metrics.py <C# scrape> <C++ scrape>
Matched 443 Gateway metadata and sample lines
```

C# LiteNetLib client は /build/gateway-ref/udp の一時プロジェクトを使用した。開発コンテナで C++ Gateway を起動し、同コンテナ内で次を実行した。

```text
cd /build/gateway-ref/udp && dotnet run --no-build
9050 connected
9050 ConnectionRejected
9051 ConnectionRejected
```

common の Metric::initialize は現在値を保存したまま系列を生成する。/build/gateway-ref/metric-init の C# プロジェクトを prometheus-net 8.2.1 で実行し、WithLabels の counter / gauge / histogram について得た HELP、TYPE、全サンプルを metrics_init_test.cpp の期待値に使用した。追加の LNL API 要望はない。後続 10 単位を含むログイン・転送の業務 E2E と独立コードレビューは今回の実行範囲外である。

各単位は起動後に `stores(ports).session_owners` などをその tick 内で借用する。生成前の取得は例外になる。
テストは `make_in_memory_stores()` の各ポインタを差し替え、起動前に `install_stores(ports, value)` で注入できる。
`Stop::stores` で Gateway の所有参照を解放する。directory のセッション参照は登録解除まで呼び出し元が所有する。
targeted forwarding の単体試験は、stores.hpp の `TargetedForwardingOptions` と `TargetedForwardEnvelopeValidator::is_valid` を使う。`make_redis_targeted_forward_publisher(connection, prefix, options)` と `make_redis_targeted_forward_consumer(connection, prefix, target_gateway_id, consumer_name, options)` で個別に生成できる。

## インスタンス別ランタイムと transient state

各単位は自分の Start フックで Ports の shared_ptr に生成したランタイムを格納し、自分の Stop フックで reset する。対応するフィールドは session、placement、progress、topology、social、gameshared、recovery、admin、transfer、stores。型名は SessionRuntime 等で、gameshared は GameSharedRuntime、stores は Stores。別単位のランタイムは実行時に借用し、生ポインタを次の tick に持ち越さない。

Start::transient_state は世代取得直後、Start::stores の前。停止時は全登録実行器の受付を閉じ、全実行器に取り消しを通知する。続く Stop::admissions で入場ごとの要求をキャンセルして ownership を解放する。replacement・recovery・event の受付、capability、session、socket、legacy save、friend / guild、event 系 client、remote runtime、ZoneManager、stores の順に各 Stop callback を実行する。各単位はこの間に自身の I/O を取り消す。全 worker の終了待ちは Stop::stores の後、Stop::transient_state の直前に1回だけ置く。一時状態の破棄を終えてから active generation を解放する。

## 登録の上書きと endpoint

placement は ZoneTable::publish_registration(endpoint, zone, ports.invalidate_events) を使う。ID・manager・peer から見つかる旧登録を無効化し、各索引を個別に更新する。第3引数は旧 peer の channel 3 capability を取り消すための callback。同名なら最後の登録を返す。cache_name_from_address(name, endpoint) でアドレスから解決した登録を名前索引にも載せられる。erase(peer, endpoint) は C# の切断時と同様に、ID・名前は peer、manager は登録参照を照合し、指定 endpoint の一致する登録だけを削除する。ID が別 peer を指す場合はアドレス索引の .NET 10 の列挙順で最初の一致を使う。引数1個の erase は最後の公開アドレスを使う。既存の insert は衝突を拒否する。

SessionTable::publish_session は ID・client の両索引を個別に上書きする。register_id、register_client、unregister_id(id, expected)、erase_client で個別に操作できる。entries は ID 辞書のスナップショットで、client の件数は client_count。insert は従来どおり重複を拒否する。

受信ハンドラは ports.peer_endpoint(source.peer) で現在のアドレスとポートを取得する。socket と incarnation を照合して LNL の現行 endpoint を読むため、アドレス変更が適用された後は変更後の値を返す。切断済みや旧 incarnation は空になる。

制御ハンドラは `ports.state.sends.in_transaction()` で保留中かを確認する。ネストした begin の最外側が commit または abort するまで true。session の presence 更新はこの期間だけ critical effect に登録し、party 通知をその後に処理する。トランザクションの外では即時に更新する。

切断処理や pending replacement で同じセッション個体の寿命を延ばすには `retain_by_client(peer)` または `retain_by_id(id)` を使う。通常の find が返す生ポインタは tick をまたいで保持しない。retain した shared_ptr は登録解除後もオブジェクトを保持する。適用前には対象索引の `find_by_client(peer) == retained.get()` または `find_by_id(id) == retained.get()` を確認し、両索引を必要とする操作では両方を確認する。ID の解除には `unregister_id(id, retained.get())` を使えば後任を解除しない。

RemoteGatewayAdmissionBridge.Shutdown は pending ごとに Cancel・Dispose・Release を行う。ZoneEventTransportBridge.Dispose はキャンセルして完了キュー内の permit を返し、RemoteFriendRuntime.Dispose は pending と完了を片付けて client を破棄する。いずれにも共有 worker 全体を待つ処理はない。C++ 固有の終了待ちの上限は **2 秒**（全体の停止時間ではなく join 段階に入ってから全実行器で一つの絶対期限を共有）。この時間を過ぎても仕事が残る場合は 未終了の全実行器名を stderr に出し、プロセスを終了コード 1 で終了する。旧 worker を detach せず、次世代の開始も許さない。Stop callback 自体は終了待ちをせずに取り消しを発行し、速やかに戻ること。

切断時、transport は古い接続を送信対象から外してから `peer_events` を順に通知する。ゲームプレイの双方向リンクは通知中も参照できる。client 側は session が active・pending transfer・prewarm・retiring の各 zone へ ClientLeave を送ってから unlink し、zone 側は各単位が登録と待機経路を片付ける。通知が例外を投げた場合も後続を呼び、最後に transport が切断した PeerKey のリンクを取り除く。二重解除は安全で、再接続後の incarnation のリンクは保持する。アドレス変更では同じ PeerKey を使い続け、リンクを解除しない。

## ゲームプレイ送信元の照合

gameshared はチャネル 1 の PlayerEntityBinding2Packet を受け取り、transport.hpp の on_player_entity_binding2 に渡す。Remote 専用の Gateway は zone peer と active admission の全 15 フィールドを照合し、セッション ID で一つの binding を保存する。送信前に resolve_gameplay_entity(ports, session, entity, target) を呼び、成功時の target を使う。is_current_gameplay_entity は真偽値を返す。転送先の binding が届くと、対応する transfer または binding ACK 待ちが続く間だけ旧 entity を新 entity に変換できる。

zone event runtime の担当は current_active_admission に GatewayZoneEventRuntime.TryGetCurrentActiveAdmissionSnapshot の照会を、transfer 担当は has_pending_destination_transfer にセッション ID と destination transfer ID の完全一致照会を接続する。照会はメインループで毎回行う。active admission の照会が未登録なら binding の登録と利用を拒否する。transfer の照会が未登録なら旧 entity の引き継ぎを作らない。transfer の drain-ready で直前の entity が必要な場合も同じ ports.state.sessions.gameplay_bindings を参照する。

## 辞書の列挙順とゾーン参照

送信順・sweep・候補選択から見える Dictionary と HashSet には common::DotnetDictionary / DotnetHashSet の net10 モードを使う。既存キーの更新は同じ枠、追加は直近に削除した空き枠から、列挙は生存枠の添字順。SessionTable.entries() は ID 索引、entries_by_client() は SessionsByClient のスナップショットを列挙する。ZoneTable の各索引も独立した枠を持つ。PeerManager は送信元ごと・送信先ごとに別の HashSet を持つ。RecoveryExcludedZoneManagerIds のキー順は ZoneManager へ送る除外リストにも反映する。

PendingHandoffs と PendingNpcRelays の値は C# の List なので追加順で消費する。外側の辞書は peer 検索と空リストの掃除に使う。PendingZonesByAddress と PendingZoneQueryVersions もキーで照会・削除する。これらの列挙順は外部から観測できないため通常の map を使う。この範囲の C# の共有索引に SortedDictionary と ConcurrentDictionary の列挙はない。

StarterTown の応答待ちでは ZoneTable.retain_by_peer(peer) で shared_ptr<const ZoneConnection> を保持する。ほかの索引には retain_by_id / retain_by_name / retain_by_manager / retain_by_address がある。応答時には登録が有効であり、現在の索引が返す参照と保持した参照が等しいことを確認する。旧参照は差し替え後も読み取り可能で、registration_is_current の無効化または参照の不一致により応答を棄却できる。

## peer の接続状態

ports.peer_is_connected(peer) は incarnation の一致と lnl の NetManager::connection_state が Connected であることを検査する。切断を開始すれば disconnected イベントを poll する前でも false になる。IsCurrentZoneRegistration ではこれに登録の同一性・世代・current bit の検査を組み合わせる。

- GatewayServer.cs の outbound zone 追跡（470）、fresh-auth drain（4866）、initial cleanup の再接続・制御送信（5449、5491、5503）
- zone registration / event authority / frozen source（5679、5703、5744）、lifecycle / gather recovery の接続（5987、6071）、capability の有効化（6266）、targeted forward の送信前検査（8550）
- GatewayAdventureOperations.cs の permit 回復、回復状態の送信、拒否時の切断（554、585、597、636）

C# が Disconnected と明示比較する 4866、5449、5987、6071 では peer_connection_state で状態を取得する。接続試行中と切断処理中も区別できる。同じ接続枠で incarnation が違う場合は stale、該当 peer が存在しない場合は missing を返す。peer_was_disconnected は disconnected と stale で true となる。

PendingJoin.session_reference は照会時の GatewaySession に対する弱参照。完了の適用と handoff では lock() した参照と現在の登録が同一であることを確かめる。binding の期限切れは placement 側のセッション別 sweep が retiring peer の処理後、transfer timeout の判定前に expire_binding を呼び、切断した場合は次のセッションへ進む。expire_binding は切断を通知する前に待機フラグを解除する。

Gateway の text.hpp は gameshared/dotnet_text.hpp の公開 API に転送する。dotnet_is_whitespace は .NET 10 の char.IsWhiteSpace に対応する。UTF-8 テキストには dotnet_trim と dotnet_is_null_or_whitespace を使う。IsNullOrEmpty の対応箇所には empty() を使う。

チャネル 3 の許可・予約・解放と統計は gameshared::BoundedEventChannelPolicy が所有する。gateway の EventPolicy は zone event request の型ハッシュと起動時の容量を渡し、LNL のトークンと解放理由を変換する。

イベント outbox は送信前に zone_event_capability_current(peer) を照会する。transport は zone socket と incarnation を照合し、共有ポリシーの is_current を呼ぶ。照会は capability を有効化しない。

チャネル 3 でデコードが失敗した場合と受信ハンドラが例外を送出した場合は、同じ処理で capability の無効化、LNL の fragment / reorder window の purge、切断の順に実行する。peer の切断通知を待つ間も outbox の照会は false になる。登録差し替えと RemovePeer でも無効化し、停止時は socket を閉じる前に purge する。通常の client 切断は zone event capability を持たない。受信の 2 経路は実 UDP の ChannelThreeReceiveErrorRevokesBeforeDisconnectEvent で検証する。

direct ghost の中継には ZoneTable.for_each_by_id(visitor) を使う。for_each_by_manager / for_each_by_address / for_each_by_peer / for_each_by_name も各索引を .NET 順で走査し、const ZoneConnection& を渡す。SessionTable.for_each_by_id / for_each_by_client は GatewaySession& を渡す。これらは live 列挙で、新しいキーの追加は次の列挙操作で logic_error になる。.NET 10 と同じく既存キーの値の更新・削除は列挙を無効化しない。行の参照は callback 中だけ借用する。

C# の SessionsByClient.Values.ToArray() には entries_by_client()、Sessions.AllSessions の写しには entries() を使う。ZonesByPeer.Keys.ToArray() には peer_keys() を使い、停止時の capability の無効化もこの写しを順に処理する。ZonesByManagerId.Values.Where(...).Distinct() の条件判定と重複除去は呼び手が行う。

targeted reliable gameplay の送信元が PendingTransferZonePeer で、現在の ZonePeer と異なるときは、PendingTransferSequence が一致する場合だけ buffer_pending_zone_binding_payload を呼ぶ。現在の nonce が ACK 済みでも送信せず、payload のコピーを追加する。送信元が current にもなった後は通常の send_zone_payload を使う。バッファ追加は既存の期限を延ばさず、新しいゾーンの send_binding が ACK の 5 秒期限を開始する。対応する ACK で新しい nonce を付けて FIFO 順に送る。両方の入口で 128 件・合計 1 MiB の上限と、超過時のキュー破棄・切断処理を共有する。

### 共通部分の検証記録（2026-11-23 JST）

- 開発コンテナの専用コピーで `seamless_gateway_tests` が 48/48（GatewayBindingBuffer の 2 件を含む）、`SessionDirectory.ReusesRemovedEntryBeforeLaterLiveSessions` が 1/1 通過。共有ポリシーの C# 参照ベクタ（`*BoundedEventPolicy*:*EventChannel*`）は 4/4。
- 実 HttpClientPool の停止では実行中と待機中の HTTP が各 1 回取り消された。実 UDP でチャネル 3 のデコード失敗・ハンドラ例外の両方について、切断イベントの前に capability と reorder window が消えることを確認した。
- 共有ポリシー置換前の境界 E2E は 18/19。配置単位の登録が client-port 拒否ログのハンドラを上書きしていた。起動の packets 段階で transport の境界を設定した後、README 記載の 3 フィルタで 19/19。専用コピーの TRX は `/build/e2e/results/_7965785f24cc_2026-11-22_16_03_41_net10.0.trx`。共有ツリーの `/build/gateway/seamless-gateway` でも 19/19（`/build/e2e/results/_5d21813751b3_2026-11-22_16_21_22_net10.0.trx`）。
- `/build/gateway-ref/white` の .NET 10 コンソールで全 char を列挙し、char.IsWhiteSpace が真の 25 値を採取した。WhiteSpaceMatchesNet10CharTable は U+0000–U+10FFFF を照合する。空白集合、Trim、設定値の OrdinalIgnoreCase 比較と UTF-16 長の実装は gameshared が所有する。ZonesByName の索引は GatewayServer.cs の StringComparer.Ordinal に従い、大文字と小文字を区別する。

共有ツリーで文字列 API の切り替え直前に `cmake --build /build/gateway --target seamless-gateway seamless_gateway_tests -j2` を実行し、`seamless_gateway_tests` は 66/66 通過した（`/build/gateway/task06-limited-tests.log`）。

共有ツリーの host・transport に空の単位登録をつないだ試験は、索引の列挙と強制バッファの反映後に 32/32（/build/gateway/hooks-isolated/final-published-tests.log）。

### Redis 例外と Gateway の呼び出し元

公開型は `StoreRedisServerError`（`std::runtime_error` 派生）。確立した接続へのアプリケーションコマンドが Redis のエラー返信を受けたときに使う。`code()` は返信先頭のエラーコードを返す。接続確立時の AUTH・PING・SELECT の失敗、時間切れ、切断、プロトコル異常はこの型に含めない。session と topology の既存の広い catch は引き続き両方を捕捉できる。

| 単位・到達性 | C# の根拠 | 分岐と結果 |
|---|---|---|
| stores / social、実運転 | GatewayExecutableRun.cs:148 → GatewayComposition.cs:189、GatewayServer.cs:3932 → RemoteGuildGatewayBridge.cs:732 → RedisGuildInviteStore.cs:78–79 | 発行 Lua の RedisServerException は TryIssue が false を返す。他の例外はこの catch を通らず呼び出し元へ伝わる。RemoteGuildGatewayBridge の最外層も失敗を false に変換する。 |
| stores / topology、実運転 | GatewayComposition.cs:191 → TargetedForwarding.cs:157–158、448–451 | consumer の XGROUP CREATE で RedisServerException の本文に BUSYGROUP が Ordinal で含まれる場合だけ、既存 group の初期化を続行する。他のエラーは伝播する。 |
| social の周期処理、実運転 | GatewayServer.cs:711 → 8568–8605 | party、guild の順に個別に sweep する。各 catch (Exception) は失敗計測とログ記録後に空配列を返す。Redis 例外の型による分岐はない。 |
| social の独立ヘルパー、本番からの呼出 0 件 | InviteSweepMaintenance.cs:8–24。テストの別名と呼出は GatewayServer.Tests/InviteSweepMaintenanceTests.cs:4、16 ほか | RedisTimeoutException と RedisConnectionException の UnableToResolvePhysicalConnection / SocketFailure / SocketClosed / UnableToConnect / Loading を警告にする。他は伝播する。公開の timeout / transient 型を追加する必要はない。 |

GatewayServer 配下の C# ソースで Redis 例外型の catch、when、FailureType の参照を調べた結果、型による分岐は上の TryIssue、EnsureGroup、独立ヘルパーの 3 箇所。GatewayComposition.cs:177 は起動失敗を包む catch (Exception)。LifecycleRecoveryProgressClient.cs:655 の TimeoutException は待機中のタスクの期限で、Redis の分岐には該当しない。

LOADING の扱いは受信した段階で決まる。通常コマンドへの返信は RedisServerException（C++ の code() は LOADING）、接続確認のトレーサーが受けた返信は接続障害の Loading。読み書きで返信を得られなかった場合も、サーバー返信として TryIssue の catch が飲み込むことはない。応答を失ったコマンドは再送しない。[StackExchange.Redis 2.10.1 ResultProcessor](https://github.com/StackExchange/StackExchange.Redis/blob/2.10.1/src/StackExchange.Redis/ResultProcessor.cs)

### 転送パケットのメトリクス

transport が `gateway_packets_total` と `gateway_packet_bytes_total` を direction・socket・channel 別に、`gateway_route_packets_total` と `gateway_route_bytes_total` を from・to・category・outcome 別に記録する。単位は `SendPort::enqueue` を呼ぶだけでよい。

- 受信は LiteNetLib が渡したデータグラムの全長を 1 回数える。control / gameplay は先頭の型 hash、movement は movement、zone event は zone に分類する。無視する経路も正常復帰なら ok、デコードまたはハンドラが失敗した場合は error。型別 control カウンタは各デコード済みパケットの dispatch 時に増える。先頭が binding ACK の専用経路は型別カウンタを通らない。
- クライアントへの ZoneFramePayload（gameplay または movement）は、中身の長さと先頭 hash を使う。nonce と包みの分は計上しない。ACK 後の FIFO の flush も同じで、バッファに積んだ時点では増えない。raw relay は送信した長さ、zone event は全長と zone を使う。
- Remote の control 送信では全長と型名によるカテゴリを使う。送信成功時だけパケット数・バイト数・型別カウンタが増える。送信失敗時は route の error と realtime effect failure を記録する。
- 中身の hash の辞書は C# の SubscribeControl 登録型と、MoveInput・MoveUpdate・AttackRequest・DodgeRequest・CombatActionAccepted の 5 型。未登録または 8 バイト未満は other。送信専用 control 型のカテゴリは型名から直接判定する。LiteNetLib のソケット統計は実際の通信量を表示する。

### 直列化と送信の失敗

`Ports::send_control` の戻り値は、トランザクションの内外とも即時送信の成否を示す。パケットを表現できない場合（孤立サロゲートを含む文字列など）は、送信・保留・送信メトリクスの前に `PacketSerializationError` が発生する。直送の binding、gameplay の frame と ACK 後の flush も同じ直列化関数を使う。既存の bool 判定は送信失敗の処理として残し、Party など C# が例外を捕捉する受信ハンドラでは同じ位置で例外を捕捉して計測する。外まで伝播した場合は control transaction が abort する。

個別の単位で writer を組み立てる場合は `send.hpp` の `write_packet_or_throw` を使う。C# の SerializeControlPacket、SendControl、SendControlImmediately は Write を送信の catch の外で行う。Party/Guild の broadcast は個々の SendControl の規則に従う。raw gameplay relay は既存バイト列を転送する。例外を受けて retry する targeted forward や、capability を無効化して切断する SendZoneEvent では、C# と同じ try の内側でこの関数を呼ぶ。

### Remote の control transaction

| 場面 | 公開 Gateway の動作 |
|---|---|
| 受信開始 | TryBeginArtifactControlReceive は false。通常の control batch は depth を増やす。ResetArtifactControlTransactionState と Party/Guild/Progress handler を記録する artifact フックは何もしない。 |
| control の直送・broadcast・直列化済み projection | TryDeferArtifactControlSend は常に false。各送信時に相手へ渡し、成功時に計上する。後続パケットが失敗しても送信済みの返信は残る。 |
| Party / Guild chat | ローカルの control 送信が先。Party ハンドラ内の Party publish と Guild publish は即時。Global / Say の ChatPublish と PartyPublish は、transaction 中かつ Party ハンドラ外のときだけ保留する（GatewayServer.cs:1174–1210,1391–1411）。 |
| PresenceRefreshAfterCommit | transaction 中は PresenceUpsert と Party の PresenceChanged を保留する。transaction 外は presence 成功後に通知する。 |
| 最外側の commit | CompleteArtifactControlTransaction は flush。保留した critical presence を登録順に適用し、全件成功したら残りの effect を登録順に適用する。critical の失敗で後続は破棄する。 |
| 最外側の abort | 未実行の effect を破棄する。AbortArtifactControlTransaction は追加処理なし。内側の commit / abort は depth を戻す。 |
| 明示的な保存・Legacy フック | Remote の EnqueueProgressSave は同じ flush（必要な呼出点用に DeferredSends::flush_effects を公開）。pending save はゼロ。ProcessCompletedProgressSaves、DrainLegacyProgressPersistence、dirty / refresh / unload は追加処理なし。Legacy の load、refresh と persistence の有無は false。Legacy persistence の初期化は例外。 |
| Adventure フック | permit epoch はプロセス内の連番。ローカル ledger の両 CommitAdventureOperation は AdventureUnavailable で拒否する。 |

Legacy の保存完了まで control フレームを保持する経路は GatewayLegacyProofServer の構成に限られる。公開 Gateway は Remote 専用なので deferred control sends の gauge はゼロ。各単位は commit が必要な effect だけを登録し、C# がその場で行う publish や切断はハンドラ内で実行する。

単位別の移行箇所は gameshared の game_control（Ports::send_control に統合可能）、topology の frame（write_packet_or_throw を使用）、recovery の send_zone_event（既存 try の内側で同関数を使用）、placement の登録拒否（ACK の直後に切断）。progress の projection が使う直列化済み enqueue も Remote では即時に送る。
