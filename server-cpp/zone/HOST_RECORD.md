# seamless-zone host 実装・検証記録

## 配備と起動

実行ファイルは CMake の `seamless-zone`。Linux の開発コンテナでは `/build/zone-host/normal/zone/seamless-zone` に生成した。world pack のディレクトリを読み取り専用でマウントする。実行ファイルと同時に配る pack の manifest・world.json・geometry.bin を一組として管理する。複数のゾーンを同じホストで動かす場合は UDP・HTTP ポートと `-zoneIntId` を分ける。例は次のとおり。

~~~~sh
seamless-zone -batchmode -nographics -worldPack /world -zoneName StarterTownEast -zonePort 10001 -metricsPort 11001 -zoneManagerAddress http://zonemanager:7060 -zoneAdvertiseHost zone-east
~~~~

`-worldPack` を省略すると `ZONE_WORLD_PACK` を読む。開発 pack は `P:\Temp\cstocpp-zone-pack\v1-a`。StarterTown、East、South、West はそれぞれの scene GUID と serialized layout を使う。StarterTown の指定 layout は placements 0、East は meadow slime の配置を持つ。host は Gateway の UDP 接続を待ち受ける。Remote V2 は Gateway と揃えたハンドオフ鍵、lease の active/recovery credential、書き込み可能な outbox root、skill catalog、placements・peers・journal 容量の設定を必要とする（OPERATIONS.md、PERSISTENCE.md）。接続キー・サーバー間シークレットは環境から渡せる。build のログとテストには実値を記録しない。

## 移植元と呼び出し順

| C# の責務 | C++ の入口と時点 |
|---|---|
| LaunchArgs.cs:19–75、NetworkEndpointConfig.cs、Server.cs:25–93、GatewayConnector.cs:728–815 | main.cpp の起動。pack の論理名と scene の ID を選び、origin 補正と build_scene、LNL、UDP、metrics listener、各サービスを構成する。boot lifecycle は Guid.ToString("N") と同じ32桁。 |
| Zone.cs:1–1191、ZoneGrpc.cs:1–197、ZoneManagerRegistrar.cs:52–236 | registration.cpp が同じ zone.proto の生成型を使う。Register の timeout は10秒、UpdateStatus は5秒。status の sequence・zone generation・zone-id header と session ID 一覧を送る。拒否は登録情報の失効、transport の失敗は次周期に再試行。 |
| AgonesBridge.cs:1–133 | agones.cpp の health・ready 独立の状態。SDK HTTP ポート指定時に有効になり、登録後 ready。停止時 shutdown。 |
| ZoneFrameSpanProbe.cs:1–88、ZoneFramePhase.cs:1–67、ZoneFrameSpan.cs:1–55 | zone_loop.cpp。上限 0.33333334 秒の scaled delta と経過実時間を分け、0.02秒ごとに FixedUpdate を処理してから Update・LateUpdate に進む。main.cpp の定常ループは目標30 FPS。 |
| GatewayConnector.cs:816–897,2232–2293、ZoneBoundaryTrigger、StarterTownZoneRouter、StarterTownEnemyOwnershipGuard | FixedUpdate の順は bounded metrics、admission（host の drain_completions を含む）、respawn、vitals、guardian 再送、退避波、interest、境界、router、敵の所有判定。 |
| Server.cs の poll、ServerMovementSystem、EnemyFieldDirector、ServerCombatSystem、ServerSkillCombatSystem、ProjectileMovement、ZoneDrainController | Update の順は敵の戦闘登録、入力保持、poll_events、AI、移動、spawn、戦闘、スキル、投射物、drain。入力と制御の混在データは1つの processor が受信順に読む。 |
| ServerMovementSystem.LateUpdate、NpcDirector.LateUpdate、GhostEntitySystem.LateUpdate、NetworkSendQueue | LateUpdate は移動配信、NPC、ghost、送信キューの flush。 |
| ZoneDrainController.cs:1–336、GatewayConnector.cs:545–558 | drain.cpp。管理側の drain を3秒周期で確認。SIGTERM による開始、退避波、残人数ゼロまたは60秒超過で outbox を停止、最長5秒 pump、Agones shutdown、peer の無効化、socket・HTTP の停止。 |
| ZoneServerMetricsHttpServer.cs:1–130、ZoneServerMetrics.cs:1–469、ZoneSourceRetirementDiagnostics.cs | metrics.cpp が HTTP と Prometheus の系列を所有する。所有スレッドの結果を snapshot にし、HTTP から gameplay の辞書を読まない。retirement event は09の atomic snapshot を使う。 |
| EnemyBase.cs:254,608–630、GatewayConnector.cs:4200–4246 | 敵ダメージの予約・commit・cancel。placement runtime の二段階 API を使い、完了時の ticket、イベント、kill 元 entity/session と lifecycle を照合する。 |
| AdminWorldRuntime.cs:110–124,947 | admin_world.hpp は担当10の暫定の入口。管理データのロード・変更・scene binding の実装は担当10。 |

## Unity での順序確認

同じ優先度で結果が変わり得る組は、poll と入力保持（受信した入力を適用するフレーム）、AI と移動（追跡開始と攻撃の到達距離）、spawn と戦闘登録（生成フレームに対象に入るか）、戦闘・スキルと投射物（防御・死亡の先着）、移動・NPC・ghost の配信と flush（snapshot の sequence と可視集合）、物理同期と境界判定（prewarm、転送の初回）である。

ZoneHostOrderRecordingTests.RecordMainThreadCallbacks を既定の batchmode PlayMode で実行する。各シーンごとに ZONE_HOST_ORDER_SCENE と未使用の ZONE_HOST_ORDER_OUTPUT を設定する。テストは PlayerLoop の FixedUpdate・物理・Update・LateUpdate の直前直後を24フレーム記録し、実在する有効なサーバーコンポーネントの callback、MonoImporter と DefaultExecutionOrder の値を別行に保存する。declaredCallback の列挙順は同順位 callback の実行順を表さない。旧版は通常起動で profiler sample が不足し、Deep Profile 付き batchmode は PlayMode 移行時にクラッシュしたため、採取方式を変更した。

## 実行証拠

通常構成の対象ソースはビルドボリュームに固定した写し。共有ツリーへの反映前に対象をリンク。フル pack は読み取り専用。次は実行したコマンドと出力末尾。
~~~~sh
cd /build/zone-host
cmake --build normal --target seamless-zone zone_host_test zone_gateway_session_test zone_visibility_test zone_visibility_replay zone_progress_lifecycle_test enemy_combat_test combat_order_test enemy_graph_test behavior_replay -j2
ctest --test-dir normal -R '^(GatewayPeer|GatewayAdmission|ZoneVisibility|ZoneHost|LegacyRetirement|ZoneEnemyCombat)[.]' --output-on-failure -j1
100% tests passed, 0 tests failed out of 80
Total Test time (real) = 1.70 sec

normal/zone/zone_visibility_replay /records/visibility/v1.json
matched 5 boundary frames and 9 packets on 2 ordered channels
normal/zone/zone_visibility_replay /records/visibility/v2.json
v2 extension matched; total 9 boundary frames, 42 packets
~~~~

通常の四つの ZoneHost 試験は fixed/update/late の全段と長いフレームの時刻、C# 起動時の metrics 出力全体、退役 snapshot の出現と消去、SIGTERM から60秒・5秒の境界を照合する。metrics の期待値は元の C# Metrics/*.cs と LaunchArgs.cs をコンパイルして得た。実 Unity 6000.3.21f1 linux64_server_nondevelopment_mono の libmonobdwgc-2.0.so で GetPrometheusText を実行すると131行、GC.MaxGeneration は0である。期待値ファイル metrics_startup.prom は heap と collection の計2個の値だけを設計どおり0にした。Editor や Unity Zone の HTTP listener は起動していない。

実 C# ZoneManager・Gateway・Auth・Progress と Redis/PostgreSQL を使う E2E は、C++ host 自身の登録を待ち、Gateway にログインして所有者 spawn を受け、Unity 型 MoveInputPacket を送り、同じ entity で移動方向の速度と座標の増加を channel 2 の snapshot から確認した。最初の移動の結合確認は1/1（16.9807秒）。テストの引数と環境は tests/zone_loop_reference.cs にある。

## 配備と検証範囲の補足

- `Server.cs:1–213`、`NetworkManagerBase` の listen・poll・stop は main.cpp と GatewaySession が受け持つ。Gateway 接続先の `-gateway`、`-gatewayHost`、`-gatewayPort` および `SEAMLESS_GATEWAY*` はクライアント側の resolver の設定で、ゾーンは UDP の接続を待つ。接続キーと共有 secret の解決は `NetworkEndpointConfig.cs:1–255` に対応する。運用時は Gateway と同じ値を注入する。
- `SeamlessEventLog.cs:1–490` の対象プレイヤー配信は main.cpp の FullTargets、common/log と MovementSystem::late に接続した。5秒周期、10人上限、24時間の有効期限上限。配備側が生成する ISO 8601 UTC・オフセット付きの期限を読む。ロケール依存の手書き日時は照合していない。`ThrottledLog.cs:1–62` の Unity Console の警告文、スタック、同一メッセージ抑制は比較対象にしていない。
- `GhostEntitySystem.cs:112–219` の配信周期、epoch と player/NPC 件数を反映し、プレイヤー・NPC・投射物の位置と速度、他ゾーンの表示用 ghost を供給する。`GatewayConnector.cs:4357–4457`、EnemyBase の撃破時の経路は remote の durable 完了と legacy の報酬通知を分けている。guardian は journal に append して既存の再送経路を呼ぶ。legacy guardian の実 Gateway での撃破・ACK は今回の2ゾーンの E2E の対象外。
- 担当07 の追加はゲームパケットを同一 decoder へ登録する hook、通信・bounded channel の値渡し snapshot、退役診断の16分岐、置換済み entity ID の写像、実 source retirement の UDP 試験。詳細は GATEWAY_SESSION_RECORD.md。担当08 の読み取り口 InterestGrid::visible_count は VISIBILITY_DELIVERY.md に記載した。
- 担当09 の admission、gather、source retirement、normal close、transfer drain、recovery transport、event sender は具象型で構成する。outbox host は総 worker slot 数を 3×placements＋1 とし、lease と配置 root の lock を runtime が取得できなければ remote join を成立させない。FixedUpdate で worker 完了から各 coordinator を drain し、その後に送信する。07の実退役試験と09の ColdRecovery は今回の対象に含む。C++ host プロセスを強制終了して実 DB から Switch・Takeover を再開する横断試験は未実施。担当09からの別証拠は PERSISTENCE.md にある。担当10の `-adminWorld` のサービスと管理シーンの反映は実装待ち。
- 配備イメージは Linux ビルドの実行ファイルとリンク先のランタイムを含める。pack は読み取り専用、各配置の outbox は再起動後にも残る書き込み可能なストレージとしてマウントする。Agones の SDK ポートを環境に渡し、SIGTERM から退避60秒と停止 pump 5秒を使える終了猶予を設定する。

## 最終構成の確認

|試験|観測した内容|
|---|---|
| 担当07・08、戦闘、退役、ColdRecovery を含む CTest | 通常と ASan/UBSan に同じ選択条件を使用。HTTP listener を port 0 で起動し、実 GET で `/` と `/healthz` の 200・本文、`/metrics` の全本文、未知のパスの404も照合。 |
| 実 ZoneManager・Gateway・Auth・Progress（C#、PostgreSQL、Redis） | 2シーン。C++ host が自ら登録、client は Accepted、チャネル2の権威位置・速度・入力順、攻撃と回避の通知を確認した。実 SDK の代わりに HTTP listener が Agones の POST /health、登録後 /ready、終了時 /shutdown を受けた。指定プレイヤーの full-targets ファイルを更新し、実 host が management.full_targets_changed と Zone.TickPosition を出力した。 |
| 失効・再登録と管理側 drain | 実行ファイルに試験用 gRPC-Web・HTTP サーバーを指定。status の HTTP 503 の次は同じ A、accepted=false の次は再登録した B で status。B の管理側 drain により空のゾーンが SIGTERM 無しで終了コード0。 |
| Unity | 順序 recorder のコンパイル、Unity 配布物の Mono と C# ソースでの metrics のテキスト照合まで。PlayMode の実順序、Unity ZoneServer の HTTP scrape、同じ入力での2つのサーバーの全フレーム一致は未確認。 |

再実行コマンド（コンテナの /src がリポジトリ、/world は pack の読み取り専用マウント、/build は開発用ボリューム）。

~~~~sh
cd /build/zone-host
cmake -S src -B asan -G Ninja '-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;zone' -DSEAMLESS_SANITIZE=ON -DCMAKE_BUILD_TYPE=Debug
for config in normal asan; do
  cmake --build "$config" --target seamless-zone zone_host_test zone_gateway_session_test zone_visibility_test zone_progress_lifecycle_test enemy_combat_test enemy_graph_test combat_order_test behavior_replay zone_visibility_replay -j2
  UBSAN_OPTIONS=halt_on_error=1 ctest --test-dir "$config" -R '^(GatewayPeer|GatewayAdmission|ZoneVisibility|ZoneHost|LegacyRetirement|ColdRecovery|ZoneEnemyCombat)[.]' --output-on-failure -j1
done
cd /src
dotnet test backend/gateway/E2ETests/E2ETests.csproj --no-restore --artifacts-path /build/zone-host/ref -m:1 -p:CustomAfterMicrosoftCommonTargets=/src/server-cpp/zone/tests/zone_loop_reference.targets --filter 'FullyQualifiedName~NativeZoneHostTests' --logger 'console;verbosity=normal'
~~~~

dotnet の初回は同じ artifacts の場所で restore してから使う。E2E のコンテナには Docker socket と `TESTCONTAINERS_HOST_OVERRIDE=host.docker.internal`、`--add-host host.docker.internal:host-gateway` を渡す。E2ETests の既存 C# 共有ソースの nullable 警告はある。HTTP 応答の再試行試験は Windows の Python から実行した。

~~~~powershell
python server-cpp/zone/tests/registration_probe.py --bind 0.0.0.0 --advertise host.docker.internal --pack /world docker run --rm --add-host host.docker.internal:host-gateway -v P:/Temp/cstocpp-zone-pack/v1-a:/world:ro -v seamless-cpp-build:/build seamless-cpp-dev:latest /build/zone-host/normal/zone/seamless-zone
~~~~

出力末尾は `Register x2, status A/503 -> A/rejected -> B/accepted, B drain -> exit 0`。サニタイザの初回は CTest の選択に含まれる補助バイナリ4本をビルドから漏らし、4件が Not Run だった。上のターゲット一覧に加え、同じ選択で実行し直した。

### 最終結果

~~~text
通常 CTest
100% tests passed, 0 tests failed out of 84
Total Test time (real) = 1.69 sec

ASan / UBSan CTest（-fsanitize=address,undefined、UBSAN_OPTIONS=halt_on_error=1）
100% tests passed, 0 tests failed out of 84
Total Test time (real) = 5.30 sec

実 Gateway E2E、通常の seamless-zone
Total tests: 2
     Passed: 2
 Total time: 45.2625 Seconds

実 Gateway E2E、SEAMLESS_TEST_ZONE_BINARY=/build/zone-host/asan/zone/seamless-zone
Total tests: 2
     Passed: 2
 Total time: 47.4086 Seconds
~~~

最終のログは /build/zone-host の death-{normal,asan}-tests.log、operations-e2e.log、death-asan-e2e.log。C++ の通常・サニタイザのビルドログにコンパイラ警告なし。両構成とも East では spawn された slime を実クライアントから攻撃し、同一 entity の HP 0、killer が自分である死亡通知、despawn の順序を検証した。EnemyBase.cs:553–592,637–648 の退役を実行し、shape、combat・NPC・interest の登録、entity と本体を解放する。remote の EnemyKilled の永続化結果を確認するまで死亡を公開しない。StarterTown の無配置シーンと East の有配置シーンをどちらも SIGTERM で正常に停止できた。
### Unity 実行順の採取結果

Unity 6000.3.21f1 の batchmode PlayMode でコーディネーターが4シーンを採取し、JSONL を C++ の zone_loop.cpp と照合した。Core は host-order-v2/Core.jsonl、残りは host-order-v3/{East,South,West}.jsonl。Core の recorder との差はシーン固有の既知の visual/audio エラーの収集で、フェーズ計測と実行順メタデータのコードは同じ。

|シーン|完結した描画フレーム|フェーズの begin / end 行|宣言された callback 行|シーンエラー行|
|---|---:|---:|---:|---:|
|Core|24|316|11|0|
|East|24|288|11|9|
|South|24|284|11|8|
|West|24|288|11|9|

全96フレームで begin/end は対応し、FixedUpdate がある場合は各回の直後に PhysicsFixedUpdate、描画フレーム末尾は Update の後に LateUpdate だった。C++ の fixed 反復→update→late の順と一致する。C++ では Unity の物理ステップと同じ動的シミュレーション全体を再現せず、コントローラーが依存する明示的な physics query と pose 更新を行う。ServerMovementSystem の Update/LateUpdate の DefaultExecutionOrder は -1、ZoneFrameSpanBegin は3メソッドとも int.MinValue で、確認した各 MonoImporter の設定値は0。East/South/West で記録した既知のシーンエラーは AudioSource の依存フィルタと ToonBlobShadow の破棄済み MeshRenderer に由来する。別の error は採取試験を落とす。値の同じ個々の callback の実相対順、起動後に生成されるすべてのコンポーネントの順、Unity の実フレーム費用との数値一致はこの記録では確定していない。

### 実 HTTP の /metrics 同士の照合

Unity 6000.3.21f1 の PlayMode が StarterTownCore の実 Server を起動し、HTTP 200 の本文を保存した（ScrapeZoneServerMetrics 1/1、P:/Temp/cstocpp-zone-records/host-metrics/unity.prom）。C++ も実行ファイルを StarterTown で起動し、curl で HTTP 200 の本文を取得した（/build/zone-host/native-http.prom）。両方131行。順番を保って22行の HELP・22行の TYPE は本文まで完全一致し、87個のサンプルは名前・ラベル名・ラベル値・ラベル順・行順がすべて一致した。ヒストグラムの系列は元の出力にはない。

87値中67値が同じだった。18値は、Unity の起動直後（0 tick）と C++ の4 tick目の採取時点・過ごした実時間の差である。tick、frame interval、poll、各 frame phase と span、interest 更新の実時間が該当する。残る2値は設計上の違いで、Unity Editor の GC heap は898248704バイト、generation 0 の収集回数は186、C++ の互換系列はどちらも0。実行順96フレームの採取とは別の計測である。

### 実 PostgreSQL での Switch と Gateway Takeover

C# の Gateway・Auth・Progress・ZoneManager、Redis、PostgreSQL、StarterTown と StarterTownEast のネイティブ host を起動した。管理操作で転送を開始し、Gateway が移動元へ退役要求を渡した時点で gdb から移動元プロセスに SIGKILL を送り、同じ runtime ID、ポート、outbox root で新規プロセスを起動した。試験は DB への書き込みと lease の偽装を行わない。

* Switch 単独では実 peer で owner binding、claim ACK、lifecycle command を受け、PostgreSQL の Main/Switch claim が Confirmed に到達した。wire の分類 RecordedSwitchHistorical も受信時に観測した。元の placement は Closed が 1 件、移動先は Active が 1 件。
* Takeover では古い Gateway が lifecycle command を届けた時点で処理を保留し、別 ID の Gateway を同じ実サービスに接続した。既存 claim の recovery_epoch 1 から 2 以上に進み、DB の owner が新 Gateway に変わり、Confirmed に達した。両試験で reward_event_result は 1 行、移動先 placement の ZoneVisited は event_sequence=1 の 1 行で重複は無かった。
* 到達時の結果は completion 0 件、移動元の sidecar が 1 ファイル。C# Progress の LifecycleRecoveryClaimService.cs:411–412 は、そのユーザーに Prepared または Active の placement がある間、完了トランザクションを PlacementStillOpen でロールバックする。移動先が生きている条件で元の sidecar が消えるという初期の期待は誤りだった。同じ実験で移動先のクライアントだけを切断しても、50 秒以内にはその Active が閉じなかった。移動先の正規退役後の DB 完了およびファイル削除はこの試験の実測範囲外。
* 通常の退役から Confirmed を書いた後、apply_retirement 直前で SIGKILL した対照条件では、Redis に Recovery lease があり、新 peer で bind・discover が呼ばれても、75 秒時点で claim 0、completion 0。PlacementOutboxRuntime::prepare_recovery は recovery_id のない通常 Confirmed を terminal として開き、PlacementRecoveryTransportCoordinator::drive が送信を停止する。これは LifecycleIntent からの再起動と異なる。

/build/zone-host/normal/zone/seamless-zone と StarterTown の v2-a を使い、E2ETests へ host_recovery_reference.targets を注入した。dotnet test のフィルタは FullyQualifiedName~NativeSwitchRecoveryTests。末尾は Test Run Successful、Total tests: 2、Passed: 2、1.9534 Minutes。対象ソース・設定の詳細は zone/tests/host_recovery_reference.cs。

通信層の差し替え後にも同じ手順を実行し、Switch / Takeover は 2/2（1.9530 分）成功した。実験用バイナリは /build/zone-host/normal/zone/seamless-zone。ログは /build/zone-host/admin-switch-kill.log。

### 独立レビュー後の実 UDP と運用の試験（中間記録）

`zone_host_combat_reference.cs` は実行中の seamless-zone に C# の LiteNetLib で接続する。DebugScene_PP pack のプレウォームを 10/20 HP で受け、同一 ID の本参加で 40/70 HP を受け取った。TrailGuardian の予告中に参加した別の閲覧者に同一 action の snapshot が届き、解放後は攻撃値 18・防御 5 に対して EntityDamaged の残 HP が 27、被害量が 13 だった。本人の heal、直近の X 入力を使った dash の閲覧者への Dodge、退出者への Despawn も照合した。`dotnet test backend/gateway/E2ETests/E2ETests.csproj --no-restore --artifacts-path /build/zone-host/ref -m:1 -p:CustomAfterMicrosoftCommonTargets=/stage/zone_host_combat_reference.targets --filter FullyQualifiedName~NativeZoneCombatTests` は 1/1（5 秒）。ログは `/build/zone-host/review-combat-e2e.log`。

`cmake --build /build/zone-host/normal --target seamless-zone zone_host_test -j2` と `ZONE_ADMIN_TEST_PACK=/admin ctest --test-dir /build/zone-host/normal/zone -R ZoneHost --output-on-failure` は 8/8。実 HTTP で HEAD / POST のパス判定、SDK が応答を保留している間に Agones の shutdown と破棄が完了すること、実 pack の Enemy01 の負の mask、probe、傾斜、scale、capsule を検証した。通常生成・転送先生成は同じ prefab の設定を読む。

### Host callback の出力と配送先

以下の行は main.cpp の callback 名。値の確定と外部への配送を区別した。C# のメソッド名は同名システムの呼び出し元を示す。

| callback | 部品の返り値・イベント | host の消費先と移植元 |
|---|---|---|
| bounded_metrics / measure_span | 物理照会の累積数、Gateway の受信量、channel policy の current/peak、phase の経過秒数 | ZoneMetrics へ加算・設定。Server.cs:175–179 の PollEvents の時間に admin の完了処理を含めない。 |
| admission | worker 完了・admission result・proof・coordinator の outbound、退役の診断有無と 16 段の件数 | session.pump_admission が coordinator を drain して現行 peer へ送信。診断が無ければ snapshot unavailable を設定（GatewayConnector.cs:816–897,1939–2051）。 |
| respawn | 保留中の health と復帰期限 | 逆順で期限を比較し、現在の同じプレイヤーだけを移動・全快して HP と強制 movement を送信。退出時に予約を取り消す（GatewayConnector.cs:4545–4604）。 |
| vitals / guardian | HP の変化、再送すべき guardian kill | forced vitals を含め Gateway へ送り、送信済み HP を保存。guardian は proof の ACK まで再試行（GatewayConnector.cs:613,4166,4357–4457）。 |
| drain_wave / router | prewarm、cancel、transfer の順序付き RouteAction | HP と現在の位置・速度を添えて request_transfer、cancel_prewarm へ渡す。StarterTown は原点適用後の transform.position で所有判定（StarterTownZoneRouter.cs:75,88,113,135,201–204）。 |
| interest | 可視追加・可視解除・付随 snapshot | Spawn→管理 pose→HP→進行中 telegraph の順で viewer へ。解除は Despawn。GatewayConnector.cs:5164–5171。 |
| boundary | overlap 結果と exit 判定、NPC transfer の送信成否 | 死亡プレイヤーの prewarm を取り消す。転送成功の NPC は移動・可視・スポナーから外し、ID は非回収。ZoneBoundaryTrigger.cs:394–399,449,465–470。 |
| enemy_ownership / enemy_registration | owner 外、pending death、現在の生存敵 | owner 外は Return または pending に遷移し現在の target を解除。戦闘の health 登録を更新（StarterTownEnemyOwnershipGuard.cs:41–45、ServerCombatSystem.RegisterHealth）。 |
| movement_input / poll | 次フレームの入力、接続・受信・切断、管理生成の完了 | 入力を mover に反映。単一 processor が control と MoveInput の到着順で配送。poll の後に管理の生成結果を適用する（ServerMovementSystem.cs:274–277、Server.Update）。 |
| ai | EnemyEvent の start/end/attack、impact、telegraph/release/cancel | start/end/attack は brain 内の branch enter/exit・windup の記録。通常敵の windup を guardian 通知として送る C# の経路はない。impact は authoritative damage または射出物生成、guardian の 3 通知は viewer へ配送。TrailGuardianEnemy.cs:92,109,157,184、ServerCombatSystem.cs:680–706。 |
| movement | 座標・回転・速度・接地の変更 | PlayerMovement を更新して prefab の物理姿勢を stage。転送先の下降中は snap し、先行参加を落下回復から除く（GatewayConnector.cs:3663–3673、ServerMovementSystem.cs:428）。 |
| spawn | 完了待ち生成、敵の配置座標、ID / prefab 生成の成功・失敗 | success は NPC、管理辞書、interest、spawner の所有に反映。失敗は割り当てを解放し spawner に失敗を返す（EnemySpawner、EnemyFieldDirector、NpcDirector.cs:80–95）。 |
| combat | windup 完了、HealthEvent の damaged/died、pending_death/commit/cancel、heal | damaged/died は該当 viewer へ送り verified origin を監査へ渡す。pending は敵停止、commit/cancel は保存先に渡し完了を照合する。heal はスキル側が本人へ送る。消費済みベクトルを破棄（EntityHealth.cs:159,191、ServerCombatSystem.cs:310–375）。 |
| skill | 実行の理由コード、heal/regen、dash、状態効果 | reason は ExecuteSkillResult へ。heal/regen は本人だけ、dash は直近入力で移動し Dodge を可視者へ。guard/barrier/counter は受傷フィルタで消費（ServerSkillCombatSystem.cs:106–129,330–343,400、PlayerCombatState.cs:199–240）。 |
| projectiles | sphere cast の命中、寿命終了 | owner/self の区別、受理した被害で消費。寿命・消費時は NPC / interest / entity を除去。ProjectileMovement.cs:63,120–156。 |
| drain | Register/UpdateStatus 結果、退避開始・完了・強制期限、SDK ready | lineage 変更を Gateway に反映。退避、outbox 停止、Agones shutdown、socket teardown の順（ZoneManagerRegistrar.cs:52–236、ZoneDrainController、AgonesBridge.cs:53–57）。 |
| movement_publish | MoveUpdate または full tick position | MoveUpdate は grid の tier/sequence を通して channel 2 へ、full tick は対象を選んで監査ログへ（ServerMovementSystem.LateUpdate）。 |
| npc | NpcFrame.movement、unregister_owned | 更新を grid.publish へ、寿命の終わった所有 NPC を辞書から削除（NpcDirector.LateUpdate）。 |
| ghost | stream の update / remove / sweep、current epoch と前回集合 | update/remove を認証済み Gateway へ転送。primitive を含む NPC に movement が無ければ速度ゼロ（GhostEntitySystem.cs:153–158,185–216）。 |
| flush | OutgoingPacket の destination、channel、method、area 未対応 | peer / broadcast / except を LNL へ。area は NetworkSendQueue と同じ未対応診断。 |

| Gateway・管理 callback | 値の受け渡し |
|---|---|
| admin_client_scene / ghost_source_instance / adventure_node | active world の client scene、登録 lineage、layout の nodeId 候補を返す。受信側が session と permit を確認して ACK / result を返信。 |
| spawn / spawn_remote / spawn_transfer | main thread の完了時に世代を再照合。legacy は binding、本人 Spawn と HP、interest、scene、Ready の順。prewarm は binding と Ready、本参加で同じ ID の stats を更新。remote は durable admission と skill handoff の照合を経由。GatewayConnector.cs:3529–3617,3663–3687。 |
| live_local_position / fill_source_motion | 実在する entity の移動・速度を drain/handoff の返信へ渡す。 |
| before_normal_leave / destroy_player | 退出者が見ていた全 ID に Despawn を送ってから route を破棄。転送時の旧 ID は非回収。通常退出では復帰待ちも破棄。GatewayConnector.cs:3708–3715,3776。 |
| register_gameplay / execute_skill / control | movement・attack・dodge・admin の各受信を登録。skill 成否・reason を元 peer に返す。health 更新、NPC 転送、interest 設定、ghost 制御を対応する owner に渡す。 |
| admin.prepare_npc / stage / activate / release | loading 結果、予約 ID、構築した primitive / prefab、物理 shape と世界配置を commit または解放。activate は指定 scale で構築・登録して強制 movement を発行。AdminWorldRuntime.cs:403–422,493–502,734。 |
| admin.tune / transfer / observe | 配置・個体・型の tuning、既存 session の vitals/transfer、観測中心・期限を対応する実体に適用する。 |

v6 の実 UDP 再試験は NativeZoneCombatTests 1/1（12 秒）。防御 5 のほか、Barrier が 6 を吸収 → Guard が残り 7 を半減して 4 ダメージ、Counter は元の攻撃者に 12 ダメージを返すところまで両側の EntityDamaged で照合した。ログは /build/zone-host/review-combat-v6.log。新設定の近・中・遠境界と frame divisor は SerializedInterestDistanceTiersAndIntervalsUseUnityBoundaries 1/1。固定順序の ZoneHost.FixedUpdatePrecedesUpdateAndLateUpdateAcrossLongFrames 1/1。movement-v2-a の注入、behavior-v2、visibility-v1（5 frames / 9 packets）および v2（9 frames / 42 packets）はすべて再生成功（/build/zone-host/review-scenes-replay.log）。

### 独立レビューの補足と最終検証

指摘 35 は LaunchArgs.cs:49、Server.cs:55,82–87、ZoneManagerRegistrar.cs:59 の Int32.TryParse に合わせた。UDP は pack の Server.listenPort を読んでから起動引数を適用する。メトリクスは UDP のポート + 1000、引数、環境の順に、Int32 として読める値で上書きする。OverflowingLaunchPortsFallBackToSceneAndListenPortOffset は v6 の試験用コピーの listenPort と manifest の検査値を更新し、引数に 2147483648 と -2147483649、環境に 2147483648 を渡した。実プロセスの UDP の bind と /healthz の HTTP 200 を確認（1/1）。元の pack と配備設定は変更しない。

| 実プロセスまたは比較記録 | 結果 |
|---|---|
| NativeZoneCombatTests、実 LiteNetLib ↔ v6 DebugScene_PP | 昇格時の HP、予告と遅延 viewer への snapshot、解放、被害量・残 HP、Barrier / Guard / Counter、本人回復、入力方向 Dodge、ghost の解決失敗と世代更新、通常・転送退出の ID と Despawn、HP 下限と死亡後の ID 再利用を検証。20 秒で 1/1。 |
| NativeZoneHostTests、v6 StarterTown、C# Gateway と DB | 2/2（43 秒）。EntityDamaged の attacker・remaining=0、死亡→Despawn、Combat.Damage / Combat.Death と停止を確認。 |
| NativeAdventureHostTests、adventure-v6-a | C# Gateway 1/1（14 秒）、C++ Gateway 1/1（9 秒）。NPC の非同期ゾーン照会と転送先の Spawn、採集 permit、報酬と再送の結果を確認。 |
| 担当 09 の不安定だった /3、/10 | 試験の観測が control permit を消費していた。担当 09 が placement FIFO を観測する形に変更。担当 09 の再試験で sanitizer の関連 4 件×5 周は 20/20。 |

パケットの配送を上表で観測した。単体の AI 記録ではキャンセルや分岐の順序を確認できるが、全 35 項目の全分岐を実クライアントで単独に起動したものではない。とくに生成失敗時の projectile と既定値警告はソースの条件分岐、管理 collider は PhysX の照会、metrics の HTTP verb と Agones の遅い応答はループバック試験による。

| 指摘番号 | 実装した分岐と検査位置 |
|---|---|
| 1–4、7、13、14 | 受傷フィルタ、予告・解放・取消／遅延 snapshot、EntityDamaged、Combat.Damage / Death と HealthEvent 消費、攻撃と最大 HP の下限、本人回復。上表の実 UDP と監査ログ。 |
| 5、6 | 退避／router／管理転送の直前に強制 vitals、skill dash の直近入力と可視者への Dodge。router の部品試験と実 UDP。 |
| 8、9、15、16 | 転送 NPC を登録、成功時に転送元の登録・スポナー所有を解除。layout から採集ノードを供給し、layout と scene spawner が無い場合は NpcDirector の初期散布を呼ぶ。前二経路は両 Gateway の実 E2E、初期散布は NpcDirector の部品試験と host の呼び出しの照合。 |
| 10–12、17–19 | 昇格時の stats・HP・下降接地、転送時の ID 非回収、退出時の復帰予約取消、死亡中の境界取消、先行参加の落下回復除外、通常退出者自身の Despawn。移動・router の試験と実 UDP。 |
| 20–23 | 可視追加時の pose→HP→予告、PollEvents のみの計測、HTTP の path による応答、SDK の shutdown 応答待ちを除去。ループバックの HEAD / POST と遅延応答の試験。 |
| 24–27 | prefab 移動設定、管理 root scale と collider、管理登録時の強制 MoveUpdate、pack の復帰位置・時間・最大 HP。実 pack、WorldScene、管理 world の Unity 記録。 |
| 28–31 | 入力破棄と ID 補正の抑制付きログ、書込み・同期・削除による保存先 probe、原点適用後の所有判定、射出時の prefab 解決と projectile の速度・寿命・mask。probe は読み取り専用マウントと書込み可能なディレクトリを比較。 |
| 32–35 | 管理 primitive の ghost 配送、未解決 prefab の stream 退役、起動時の既定接続設定の診断、Int32 のポート fallback。ghost は実 UDP で世代と Spawn の有無を確認。 |

指摘 36（障害状態の placement の保存イベント再送）は担当 09 の OutboxEventSender に属し、コーディネーターから担当 09 に修正と回帰試験を依頼済み。

最初の ASan 全件では 446/447。HEAD / POST の既存テストで、metrics.cpp の長さ付き path の比較が確保領域の末尾を越えて読んだ。path を標準の string_view に切り出し、長さを確認する ranges::equal で ASCII の大文字小文字だけを等価として比較するように修正した。再リンク後の ASan/UBSan は 447/447（36.33 秒）。通常再実行時に /src の読み取りマウントが欠け、WorldScene.ReferencePack の入力を開けなかった回がある。マウントを戻した単独試験で 1/1。ビルドと最終結果のログはいずれも /build/zone-host/ に保存した。

```sh
cmake --build "$b" --target zone/all -j2
ZONE_ADMIN_TEST_PACK=/admin UBSAN_OPTIONS=halt_on_error=1 ctest --test-dir "$b/zone" --timeout 90 --output-on-failure -j1
for f in /records/movement-v2-a/*.json; do "$b/zone/movement_replay" inject "$f"; done
for f in /records/behavior-v2/*.json; do "$b/zone/behavior_replay" "$f"; done
"$b/zone/zone_visibility_replay" /records/visibility/v1.json
"$b/zone/zone_visibility_replay" /records/visibility/v2.json
```

両構成とも movement 78 本と behavior 20 本を全件照合し、visibility v1 は 5 frames / 9 packets、v2 は 9 frames / 42 packets が一致した。管理 world の Unity 記録との比較は AdminRuntime.ColliderLifetimeMatchesUnityAdminWorldRecording と StartupEditAndSaveMatchRecordedUnityDocument に含まれる。見ている値の範囲は MOVEMENT_RECORD.md、BEHAVIOR_COMBAT_PORT.md、VISIBILITY_DELIVERY.md、ADMIN_WORLD_RECORD.md の各記録を参照。

修正後の通常構成の全件を正しいマウントで再実行した結果は `100% tests passed, 0 tests failed out of 447`（9.84 秒、verified-normal-final.log）。ASan/UBSan は verified-asan-http-tests.log、両構成の再生は verified-{normal,asan}-{movement,behavior,visibility}.log。さらに、通常構成の実行ファイルを成果物とし、実 C++ Gateway と v6 DebugScene_PP の AdminUnityArtifactTests を再実行した。末尾は `Failed: 0, Passed: 1, Skipped: 0`（6 秒、verified-artifact-native.log）。

### 実体化した prefab の Collider（独立レビュー指摘 25 の再検査）

従来の register_prefab は asset の activeInHierarchy=false を PhysX へ渡していた。シーンから独立した prefab の実体は自身と祖先の activeSelf に従うため、通常生成・管理 scale 指定の両方で修正した。従来の手製 fixture は active と active_in_hierarchy がともに真で、この差を通らなかった。実 pack 用試験を先に旧コードへリンクすると全 3 pack で失敗。修正後は 3 pack × 10 キー × 2 登録の計 60 登録で、Collider を持つ 54 登録で ray が命中し、Arrow の 6 登録では shape が無かった。詳細とコンポーネント別の点検結果は WORLD_PACK.md。

| 検査経路 | 結果と以前の試験が検出できた範囲 |
|---|---|
| Guardian の予告・解放、防御、Counter | TrailGuardianEnemy.cs:55–56,107 は水平距離と対象の health を使う。受傷後の防御と通知は Collider を引かない。旧 UDP 試験が成功した理由。修正後も同じ 18−5=13 ダメージ、Barrier と Guard で 4、Counter で 12 を確認。 |
| 通常の近接 | ServerCombatSystem.cs:483,511–524 は距離と正面角で候補を判定。実 host へ AttackRequest を送り、範囲内の Enemy01 に対する EntityDamaged の被害者 ID と攻撃者 ID を確認。 |
| 投射物 | ProjectileMovement.cs:150–176 に対応する sphere_hits は登録した player の shape を引き、その ID から health を解決する。敵 faction、damage 17 の Arrow を player の手前から発射。防御 5 を引いた被害 12・残 HP 88 を受信。 |
| 敵の接地、移動と同一 layer の交差 | 高さ 4 から Enemy01 を生成し、閲覧者向け MoveUpdate の高さが 1.5 未満、鉛直速度の絶対値が 0.1 未満になることを確認。近接の後、移動入力を続け、移動者が静止 player（x=2）と敵のいる区間を通って x>4.5 になることを別の player の snapshot で確認。layer 6 は両 mover の mask 外。ここで相互のカプセルを固体として押し返す動作は C# にもない（PlayerMovement.cs:682–710）。 |
| 境界 | DebugScene_PP の origin 適用後、ToMP の中心は x=−48。x=−44 からプレイヤーを歩かせると、Physics.OverlapBoxNonAlloc に対応する shape → session 解決を経て Debug_MP の IsPrewarm=true が届いた（ZoneBoundaryTrigger.cs:166–188）。NPC の境界走査には zone_router.cpp で position による別判定がある。 |
| 記録再生の限界 | movement_replay の inject は記録済み query 結果、physics モードは build_scene と任意の記録 box（movement_replay.cpp:322,342）を使う。どちらも register_prefab を通さない。behavior_replay.cpp:11 の Floor は床 ray と空の sweep / overlap を与える。両方の再生はアルゴリズムの比較であり、今回の prefab 登録を検査するのは実 pack と実 UDP の追加試験。 |

実 UDP は C# LiteNetLib を Gateway の位置に置き、export 済み DebugScene_PP を読む seamless-zone に接続した。試験は channel 2 の TargetedMovementSnapshotPacket を復号し、実装が発行した位置・速度を照合する。以前の攻撃と Dodge の経路も同じ pack で再実行した。

実行条件は ZONE_TEST_STARTERTOWN_PACK=/packs/v6-a、ZONE_ADMIN_TEST_PACK=/packs/admin-debug-pp-v6-a、ZONE_TEST_ADVENTURE_PACK=/packs/adventure-v6-a。各 pack の manifest に記録された 10 prefab の dependency hash は 3 pack 間ですべて一致した。

```sh
cmake --build "$b" --target zone/all -j2
ctest --test-dir "$b/zone" --timeout 120 --output-on-failure -j1
dotnet test backend/gateway/E2ETests/E2ETests.csproj --no-restore --artifacts-path /build/zone-host/ref -m:1 -p:CustomAfterMicrosoftCommonTargets=/stage/zone_host_combat_reference.targets --filter FullyQualifiedName~NativeZoneCombatTests
```

CTest は通常 451/451（11.72 秒）、ASan/UBSan 451/451（43.55 秒）。movement-v2-a 78 本と behavior-v2 20 本は両構成で全件一致。実 UDP の fixture は通常・ASan/UBSan の host でいずれも 3/3（各 22 秒）。/build/zone-host/prefab-before.log、prefab-after.log、prefab-{normal,asan}-{build,tests,movement,behavior}.log、prefab-udp.log と prefab-asan-udp.log に保存した。
追加で v6 StarterTown / East の C# Gateway・ZoneManager・Progress と実 DB を使う NativeZoneHostTests を再実行した。末尾は Passed 2, Failed 0, Skipped 0（43 秒）。/build/zone-host/prefab-starter-e2e.log。

### 直置き EnemySpawner の駆動

EnemySpawner.cs:107–136 は有効な各 component 固有の初回時刻、生成間隔、空き枠を使う。EnemyFieldDirector.cs:75–108 から作る layout の子とは寿命と設定が別である。host が以前は直置き Spawner を legacy 散布抑制のフラグとしてしか参照していなかったため、DebugScene_PP の3基が更新されていなかった。起動時に対象 zone の node と component.enabled を確認し、definition、maxAlive、spawnRadius、initialSpawnDelaySec、spawnIntervalSec、groundMask の全6フィールドを読む。中心は原点補正済みの transform.position。個体生成時は EnemySpawner.cs:182,241 と同じく実カプセルの SnapToGround を行う。撃破では生成元を引き、definition.respawnDelaySec を使う（:260–273）。zone を出た場合の枠解放は既存の left 経路を使う。

SceneSpawnersRespectStartupCapsAndIndependentRefillDeadlines は DebugScene_PP の v6 pack を読み、別 zoneIntId（42）で layout に該当する配置を外し、シーン直置きの3基だけを観測する。3種類の Spawn の受信時刻と中心 (5.6849,0,-1.28848) からの距離、1秒の連続生成間隔、上限に達した後の1.4秒間の個数、全6体の EntityDied、各種類の初回補充期限の直前と直後、最終個数を検査する。半径は Slime / Archer / Guardian の順に6 / 8 / 5、初回遅延は0.5 / 1 / 1.5秒、上限は3 / 2 / 1、補充待ちは10 / 15 / 30秒。Guardian という scene オブジェクトが指定した定義は Entity/Enemy03。別の Entity/TrailGuardian に置き換えない。中心や時間は UDP 配信周期を含むため、実数の比較にはテストに明示した許容幅を使う。

従来の防御と Collider の実 UDP 試験は、テストが自ら送り込む敵に限定するため、pack の試験用コピーで直置き3基だけを無効化する。物理試験では ToMP は有効、ToPM は無効として、両境界に歩いて入る。前者の prewarm と後者の実移動 snapshot を照合する。配布済みシーンで、この無効フラグを見落としていたロード箇所も修正した。配置数と駆動先は WORLD_PACK.md の全7シーンの表を参照。

```sh
cmake --build "$b" --target zone/all -j2
ctest --test-dir "$b/zone" --timeout 120 -j1 --output-on-failure
dotnet test backend/gateway/E2ETests/E2ETests.csproj --no-restore --artifacts-path /build/zone-host/ref -m:1 -p:CustomAfterMicrosoftCommonTargets=/src/server-cpp/zone/tests/zone_host_combat_reference.targets --filter FullyQualifiedName~NativeZoneCombatTests
```

通常・ASan/UBSan とも CTest は 451/451 成功（12.89 / 48.15 秒）。CTest の新しいケース数ではなく、別プロセスの .NET 試験が直置き Spawner の UDP 検査を含む。通常 host の .NET は 4/4（57 秒）。実行環境は上記 3 種の v6 pack、.NET 側の /admin は DebugScene_PP。ログは /build/zone-host/placed-spawner-{normal,asan}-{build,ctest}.log と placed-spawner-udp.log。
ASan/UBSan host の同じ実 UDP 試験も Failed 0, Passed 4, Skipped 0（57 秒、placed-spawner-asan-udp.log）。追加の実 C++ Gateway と修正後の seamless-zone の AdminUnityArtifactTests は未変更の v6 DebugScene_PP pack で 1/1（7 秒、placed-spawner-artifact.log）。
