# Gateway recovery 移植の検証記録

## 受信登録

GatewayServer.cs の登録 16 件は次のとおり。通常の control はチャネル 1、zone event の要求は zone ソケットのチャネル 3。transfer の先行判定は、同じパケットを二重登録せず、recovery のコールバックから同期的に呼ぶ。

|C# 登録行|パケット|C++ の登録ファイル・処理|
|---:|---|---|
|910|ZoneInitialAdmissionResult2Packet|recovery_admission.cpp / ready|
|911|ZoneInitialAdmissionCleanupProof2Packet|recovery_admission.cpp / cleanup proof|
|912|ZoneInitialAdmissionCleanupAckReceipt2Packet|recovery_admission.cpp / cleanup ACK receipt|
|913|ZoneAdmissionCommittedReceipt2Packet|recovery_admission.cpp / receipt|
|914|ZoneProgressEventRequest2Packet|recovery_event_bridge.cpp / register_event_bridge|
|915|ZoneGatherPermitGrant2Packet|recovery_gather.cpp / receive_gather|
|916|ZoneGatherPermitReleaseReceipt2Packet|recovery_gather.cpp / receive_gather → accept_recovered_gather_receipt|
|917|ZoneGatherPermitRecoveryOffer2|recovery_gather_recovered.cpp / accept_gather_recovery_offer|
|918|ZoneLifecycleRecoveryBootstrapHello2Packet|recovery_lifecycle.cpp / accept_bootstrap|
|919|ZoneLifecycleRecoveryOffer2Packet|recovery_lifecycle.cpp / accept_offer|
|920|ZoneLifecycleClaimRecoveryOffer2Packet|recovery_lifecycle.cpp / accept_claimed|
|921|ZoneLifecycleRecoveryCheckpointRequest2Packet|recovery_lifecycle.cpp / accept_claimed|
|922|ZoneLifecycleRecoveredEventOffer2Packet|recovery_lifecycle.cpp / accept_recovered_event|
|923|ZoneNormalCloseReady2Packet|recovery_fresh.cpp / on_ready|
|924|ZoneSourceRetireReceipt2Packet|recovery_fresh.cpp / on_receipt|
|925|ZoneNormalRetirementApplied2Packet|recovery_fresh.cpp / on_applied|

## 実装の対応

|SOURCE-MAP の C# ファイル・範囲|実装の所在|
|---|---|
|GatewayServer.cs 223–399、6402–6611|recovery.cpp、recovery_disconnect.cpp、recovery_gather.cpp の所有状態と切断処理|
|GatewayServer.cs 3716–3844、4784–4907|recovery_gather.cpp、recovery_gather_recovered.cpp、recovery_fresh.cpp の refresh、successor、診断|
|GatewayServer.cs 5086–5883|recovery_admission.cpp、recovery_ready.cpp、recovery_disconnect.cpp、recovery_fresh.cpp の入場・cleanup・退役|
|GatewayServer.cs 5884–6307|recovery_event.cpp、recovery_event_bridge.cpp、recovery_gather.cpp、recovery_gather_recovered.cpp、recovery_connections.cpp、recovery_lifecycle.cpp|
|GatewayFreshAuthPlacementDrainCoordinator|recovery_fresh.cpp|
|GatewayGatherPermitCoordinator、GatewayGatherPermitHostBinding、GatewayGatherPermitWireDispatch|recovery_gather.cpp|
|GatewayGatherPermitRecoveryCoordinator|recovery_gather_recovered.cpp|
|GatewayNormalReplacementCoordinator、GatewayNormalReplacementLocalRuntime、GatewayNormalReplacementWireAdapter|recovery_gather.cpp、recovery_disconnect.cpp、recovery_fresh.cpp|
|GatewayLifecycleRecoveryBootstrapCoordinator、GatewayLifecycleRecoveryHostAuthoritySource、GatewayLifecycleRecoveryVerifiedAuthorityFactory|recovery_lifecycle.cpp、recovery_lifecycle_operation.cpp、recovery_connections.cpp|
|LifecycleRecoveryProgressClient|recovery_lifecycle_http.cpp|
|GatewayZoneEventRuntime、ZoneEventTransportBridge、ZoneProgressEventDecoder|recovery_admission.cpp、recovery_event.cpp、recovery_event_bridge.cpp、recovery_validated_event.cpp と gameshared の codec|
|ProgressEventClient、ZoneOutboxLeaseValidationClient|recovery_event_http.cpp、recovery_lease.cpp|

## 過去の受け入れ実行

いずれも Gateway だけを C++ に差し替えた。結果ファイルは開発コンテナの /build/e2e-gw-recovery/results/ にある。

|フィルタ|結果|TRX|
|---|---|---|
|DisconnectingNotifiesTheZoneAndReconnectingRestoresProgress|1/1、7 秒|_82bd858f241f_2026-11-22_21_54_06_net10.0.trx|
|AdventureTrailRemoteE2ETests|1/1、18 秒|_181fd7f4251f_2026-11-22_21_53_00_net10.0.trx|
|RedisOutageFailsClosedForGhostDeliveryAndRecoversAfterOwnedContainerRestart、stores 修正前|0/1、10 秒。停止中の ghost が届かないことを確認した直後に両 Gateway が終了|_bb97324c5c16_2026-11-22_22_42_58_net10.0.trx|

Redis 停止中の終了は同じバイナリでも再現した。例外の経路は StopSessionAfterOwnershipLoss → handle_party_disconnect → remove_invite → RedisSocket::connect。C# の PartyService.HandleDisconnect もこの位置で RemoveInvite を呼ぶ。stores 担当が C# の同期呼び出しの待ち時間を実測し、再接続を修正した。

## 再接続試験

stores 修正中の 23:13 UTC の実行は 48 秒で復旧後の ghost 71003 の受信に失敗した。最終反映後に共有ツリーから Gateway を再リンクした（出力末尾は `[135/135] Linking CXX executable seamless-gateway`）。次のコマンドを一回ずつ、計三回実行した。

```powershell
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-recovery/seamless-gateway -ArtifactsName e2e-gw-recovery -Filter 'FullyQualifiedName~RedisOutageFailsClosedForGhostDeliveryAndRecoversAfterOwnedContainerRestart'
```

|開始時刻（UTC）|結果|/build/e2e-gw-recovery/results/ の TRX|
|---|---|---|
|23:29:05|1/1 成功、12 秒|_1102cd5d90ca_2026-11-22_23_29_05_net10.0.trx|
|23:29:25|1/1 成功、12 秒|_9740276d0e23_2026-11-22_23_29_25_net10.0.trx|
|23:29:47|1/1 成功、13 秒|_4584d2dc071c_2026-11-22_23_29_47_net10.0.trx|

いずれも Redis 再起動後の ghost 配送を検査して成功した。再起動後に SCRIPT LOAD、EVALSHA、XPENDING、XREADGROUP と二つの Gateway のストリーム上の配送を観測した（/build/gw-recovery/next/ghost-watch-repeat-{1,2,3}.log）。

## セッション試験のリンク

既存の session_packets_test.cpp をそのまま使用した。session_dependencies.cpp から recovery ほかの代替実装を外し、実ライブラリとリンクした。fixture は個別に作る二つのホストそれぞれに実カタログを初期化する。試験が観測する呼び出しだけは fixture の記録先へ渡す。共有ツリーの出力は `[ PASSED ] 10 tests.`。

## C# 原本と比較

```powershell
./server-cpp/tools/dev.ps1 --docker-socket bash -lc 'export NUGET_PACKAGES=/build/e2e-gw-recovery/packages; dotnet test backend/gateway/GatewayServer.Tests/GatewayServer.Tests.csproj -c Release -m:2 --artifacts-path /build/gw-recovery-ref --results-directory /build/gw-recovery-ref/results --logger trx --filter "FullyQualifiedName~GatewayLifecycleRecoveryActualHostAcceptanceTests|FullyQualifiedName~GatewayLifecycleRecoveryBootstrapCoordinatorTests|FullyQualifiedName~GatewayGatherPermit|FullyQualifiedName~GatewayNormalReplacement"'
```

C# の対象 154 件は全件成功した（6 秒、/build/gw-recovery-ref/results/_5a5f73902f0c_2026-11-22_23_43_11_net10.0.trx）。この数は参照元の試験数であり、C++ の実行数とは独立している。tests/compare/recovery のジェネレータは元の coordinator と LiteNetLib の writer から受信バイト列、各 HTTP 要求と返答、ACK の全バイトを採取する。C++ の比較 fixture では host generation を原本と同じ 1 に設定する。ホストが発行した ACK はフィールドの一部を抜き出さず、シリアライズした全バイトで比較する。

## 他の単位との接続

|呼出元または契約|実際の接続|
|---|---|
|progress の生成・破棄|create_progress_gather_permits、dispose_progress_gather_permits を RemoteProgressRuntime の段階から呼ぶ。begin_gather_permit は実 consumer の fence を確保して凍結した要求を保持する。|
|progress の完了|expire_remote_ready_deadlines、drain_gather_projection_candidates、drain_gather_permit_recovery_projections。通常と回復の投影は prepare_gather_projection、begin_progress_projection_refresh、再照会は replay_recorded_progress を使う。|
|session の置換・fresh auth|try_begin の両 overload、try_reauthenticate、try_reauthenticate_incoming、resolve・retain・remove の各処理で、元の session オブジェクトと retirement ID を保持する。staged successor を残して admission_started を戻す。|
|transfer が借りる処理|reserve_transfer_destination、activate_transfer_destination、retire_transfer_source、resolve_transfer_combat。通常の Ready2 と SourceRetireReceipt は受信側の照合後に transfer の try_handle 分岐を先に実行する。|
|event の完了|Scoped な ValidatedEventCompletion を同期的に try_accept_transfer_visit_durable に渡す。terminal の ACK は戻り値と保持中の送信権限を検査してから送る。|
|切断と退役|consume_transfer_obligation_for_disconnect、has_lost_transfer_session_owner、remove_skill_execution_session、cancel_progress_commands。退役済み gather の同一性を照合し、drain を解放してから retire_progress_consumer を呼ぶ。拒否された場合は次の tick で再試行する。|
|Ready2 の成功|presence、session の batch/HP、ownership の renew、送信の順。peer の link → record_zone_join_event → poll 期限 → begin_admitted_guild_reads → ready フラグ。|
|共有 host / transport|current_active_admission は recovery_admission.cpp に設定。トポロジーからの接続開始は recovery_lifecycle.cpp の pump から ensure_recovery_connection を呼び、試行中の接続は維持する。send_zone_event は capability と queue を先に確認し、write_packet_or_throw の例外を C# と同じ送信側で扱う。|
|共有 gameshared|lifecycle_wire_name と lifecycle_correlation_id、authority codec / validator、gateway_control_validation の検証関数を使用する。|

Redis 外部障害時の例外と再接続は stores の責務。退役済みの consumer を指す旧 session がメモリ上に残っていても、コマンド発行や投影には現在の Progress の consumer と fence の照合が要る。退役専用 drain は source が強参照で所有し、専用の投影だけが弱参照で借りる。

## ライフサイクルと gather の比較で修正した点

Progress の型付き応答に対する検査位置を C# に合わせた。HTTP client は不正な wire DTO を Unavailable に変換し、同じ凍結済みの要求を再送する。coordinator は検証済み応答の outcome と classification に従う。checkpoint ACK の後に close または completion の結果を送る経路、recovered gather と recovered event の InvalidLease によるリースの再発行には、それぞれ C# 原本の fixture から採取した要求列と ACK の比較がある。

C# の FifoSlotGate と同じく、HTTP リクエストが全枠を占有していても、待機中の要求はキュー期限で Busy を返し、次の要求がその待機枠を使える。輸送用 FIFO の同期は HTTP ジョブと期限だけに限った。session・placement・recovery の台帳はホストのメインスレッドが所有する。

C# の 22 種の grant 項目を一つずつ変更した受信、古い consumer、二重 grant、100 ms の初回 control 再送、2 s の上限、HTTP 要求のバイト単位の再送、異なる receipt と正確な receipt、terminal の送信後に fence が解放されることを C++ で検査した。試験では実際の NetPacketProcessor の受信登録を使用する。

比較ベクタのうち checkpoint、takeover、located-known、located-current-owner、located-new-owner はローカル HTTP サーバーを介している。confirmed、intent-close、recovered-gather、recovered-event は原本の FakeProgress が返す型付き DTO を同じ位置で注入し、全要求とパケット列を比較した。二つ目の event offer は、最初の ACK が実際に送信された後に投入する。別途、型付きの takeover 応答の epoch・version・owner・record を各々一項目だけ変更し、再送された同一 offer に ACK が出ないことも検証した。

C++ のコマンド例（開発コンテナ内、ビルドの並列数は最大 2）:

```sh
cmake --build /build/gw-recovery --target seamless-gateway seamless_gateway_tests seamless_session_packet_tests -j2
cmake --build /build/gw-recovery/work-build --target seamless_gateway_tests -j2
ctest --test-dir /build/gw-recovery/work-build -R '^Recovery' -j1 --output-on-failure
dotnet build tests/compare/recovery/RecoveryReference.csproj -c Release -m:2 --artifacts-path /build/gw-recovery-ref -p:RestoreConfigFile=/src/NuGet.Config -p:RecoveryReferenceRoot=/src
dotnet /build/gw-recovery-ref/bin/RecoveryReference/release/RecoveryReference.dll tests/compare/recovery/lifecycle-vectors.json
```

Redis 実機の試験では、各実行用の redis:7-alpine のアドレスを GW_STORES_TEST_REDIS に設定し、実行後に起動したコンテナを停止した。参照プロジェクトは tests/compare/recovery 配下だけにあり、GatewayServer.Tests と Unity の既存ファイルには変更を加えていない。

2026-11-23 00:25 UTC の共有ビルドでは、切断後の進捗回復と AdventureTrailRemoteE2ETests を同じ Gateway 差し替えで再検証し、2/2 が成功した（21 秒、_e49dabcf57da_2026-11-23_00_25_23_net10.0.trx）。この版の共有 C++ recovery 試験は 71/71、session は 10/10。同じユーザーで二度所有者が替わり、最初の読み取り専用 replay の完了が遅れても、新しい所有者向けに再照会した。NotRecorded を受けた terminal には、その送信時点の session の ProgressRevision を設定している。

## 対象テスト群と観測点

|C# テスト群|C++ で確認した観測点|
|---|---|
|GatewayLifecycleRecoveryActualHostAcceptanceTests|topology に列挙された Zone へ Gateway が接続し、実 UDP の hello に応じ、登録・所有者を照合して owner binding を返す。|
|GatewayLifecycleRecoveryBootstrapCoordinatorTests|owner・登録・lease の検証、世代の切り替え、同一 owner の再登録、前後の lease 検証、claim の create / lookup / checkpoint / takeover、retained control と backoff、容量と再送、回復済みの event・gather、close と completion の ACK 順。|
|GatewayGatherPermitCoordinatorTests|begin での fence の取得・競合・破棄、異なる grant と二重 grant、HTTP 実行前の照合、凍結した本文、2 秒までの control 再送、release / receipt、現在・過去の consumer の区別、読み取り専用 replay、投影と revision。|
|GatewayGatherPermitRecoveryCoordinatorTests|別 auth の拒否、zone ごと・全体の容量、lease の更新と拒否、登録の代替、exact receipt、複数の definitive / uncertain outcome、破損した Recorded 応答、owner を失った状態からの再開。|
|GatewayNormalReplacementCoordinatorTests / LocalRuntimeTests|置換と切断の競合、元 C2 を保持する wire tuple、Ready と receipt の各項目の差し替え、段階別の stall 通知、失敗した detach だけを再試行、Applied 後の consumer 退役と drain の解放。|

C# との比較で確認した差は、旧 C++ の「HTTP 枠を取得できるまで Busy も返らない」「古い readonly replay から生成した terminal が現在の revision を失う」「owner revision 上限でも takeover を発行してしまう」だった。共有の HTTP スロットは三つの client ごとに個別に生成し、枠の待ちと各 HTTP 要求の期限を別に扱う。Dictionaries や状態台帳を worker の共有状態へ移していない。

設計書から参照した接続の入口と C# の順序を優先した。照合時刻、再送、プロセス世代や on-wire の不変条件を検査した個々の範囲は上表のとおり。C# の private な排他実装や test-only な診断戻り値をすべて一対一に照合したという結果は得ていない。サーバー外のパケット、HTTP、実ストアの判定を優先した。既存の Unity または C# の変更、未解決の共通ヘッダ変更の依頼はない。

共有ツリーのこの版では、通常のビルドログ /build/gw-recovery/next/vectors/queue-shared.log の末尾は `[99/99] Linking CXX executable gateway/seamless_gateway_tests`。コンパイラの warning / error はなかった。共有での ctest は `100% tests passed, 0 tests failed out of 78`（6.96 秒、/build/gw-recovery/next/vectors/shared-tests.log）。C# が生成した lifecycle-vectors.json の SHA-256 は `02154d7c5cb5717b474e85f9d87bee7cbbfa7de3e740ebe6238555fa1209397e` で、作業用と共有ツリーは一致した。

```powershell
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-recovery/seamless-gateway -ArtifactsName e2e-gw-recovery -Filter 'FullyQualifiedName~DisconnectingNotifiesTheZoneAndReconnectingRestoresProgress|FullyQualifiedName~AdventureTrailRemoteE2ETests'
```

上記の共有ビルドでの出力末尾は `Passed! - Failed: 0, Passed: 2, Skipped: 0, Total: 2, Duration: 21 s`、結果は /build/e2e-gw-recovery/results/_95e94dd700ab_2026-11-23_00_36_19_net10.0.trx。この記録は lnl の新しい NetPeer 型を反映する前の版に対するもの。

凍結直前の写しで ASan と UBSan を有効にしてビルドし、Redis を用意して以下を実行した。

```sh
cmake --build /build/gw-recovery/asan --target seamless_gateway_tests -j2
ASAN_OPTIONS=detect_leaks=1:halt_on_error=1 UBSAN_OPTIONS=halt_on_error=1:print_stacktrace=1 ctest --test-dir /build/gw-recovery/asan -R '^Recovery' -j1 --output-on-failure
```

出力末尾は `100% tests passed, 0 tests failed out of 78`、21.03 秒。ログは /build/gw-recovery/next/vectors/asan-tests.log。実行時の sanitizer 診断は 0 件。最適化付き sanitizer ビルドでは GCC 14 の atomic_base.h:641 から Boost.JSON の storage_ptr::release に関する -Wstringop-overflow が出た。Gateway のコードを含まない 126 バイトの Boost.JSON プログラムでも同じ警告が再現した（同ディレクトリの boost-warning.cpp と boost-warning.log）。

## SOURCE-MAP の割り当てと照合の範囲

「照合済み」は右欄に示した振る舞いについての判定。C# の元試験 154 件と C++ の各テストケースとの一対一の網羅率は未照合。受信登録の対応は冒頭の 910–925 行の表を参照。

|割り当て|実装状態|照合済みの経路・証拠|未照合の範囲|
|---|---|---|---|
|GatewayServer.cs 223–399|実装済み|実 host の起動、登録、gather の生成と停止、所有者照合|全初期化ステップの逐次比較|
|3716–3844|実装済み|retired / recovered gather の refresh、drain の排他と投影|全候補が同時に完了した際の全順列|
|4784–4907|実装済み|置換の stall 診断、retired gather の完了、古い consumer の拒否|全診断メッセージの文字列比較|
|5086–5883|実装済み|Ready2 の fence ごとの停止、期限境界、切断 E2E、retirement receipt の再送|cleanup tombstone 全状態の C# トレース比較|
|5884–6307|実装済み|gather grant/release、回復用接続、UDP の authority、terminal 送信前の capability、transfer への同期完了|全イベント種別の全バイト比較|
|6402–6611|実装済み|transfer と切断の優先順位、retirement の retry、consumer の退役|診断用カウンタの値の逐次比較|
|GatewayFreshAuthPlacementDrainCoordinator|実装済み|同一認証と transfer source の拒否、別認証の受付|全 fresh-auth 成功系列の C# トレース比較|
|GatewayGatherPermitCoordinator|実装済み|fence・grant フィールド・retry・release・置換後の再照会|すべてのスレッド間順序|
|GatewayGatherPermitHostBinding|実装済み|現行 registration と consumer、旧 consumer の拒否|各内部呼出し単独の差分トレース|
|GatewayGatherPermitWireDispatch|実装済み|grant、release receipt、実 HTTP へ渡る固定要求本文|全制御パケットの全バイト比較|
|GatewayGatherPermitRecoveryCoordinator|実装済み|offer の順序、容量、照会と再試行、元の fence と release の照合|全順列での全バイト比較|
|GatewayNormalReplacementCoordinator|実装済み|CloseReady、SourceRetireReceipt、Applied のフィールド置換、重複と retry|キャッシュ最大件数での全 eviction 順序の差分|
|GatewayNormalReplacementLocalRuntime|実装済み|detach 例外後の再開、置換／切断の競合、lease 解放後の退役再試行|全ローカル処理失敗の組合せ|
|GatewayNormalReplacementWireAdapter|実装済み|実パケットで開始、ready、retire、receipt、applied を照合|全送信 packet のバイト比較|
|GatewayLifecycleRecoveryBootstrapCoordinator|実装済み|C# 参照ベクタ、容量、rebind、厳密な proof 更新と retry|本表の比較対象以外の全順列|
|GatewayLifecycleRecoveryHostAuthoritySource|実装済み|実 UDP で routing owner と registration fence を検証|全 store 障害の組合せ|
|GatewayLifecycleRecoveryVerifiedAuthorityFactory|実装済み|元世代と新しい登録を区別し、無効／更新済みの proof を識別|内部戻り値の全件比較|
|LifecycleRecoveryProgressClient|実装済み|実 HTTP の DTO、分類、immutable retry、queued timeout と停止|全ルートに対する破損応答の直積|
|GatewayZoneEventRuntime|実装済み|active admission の登録・退役、Ready2、validated transfer visit 完了|全イベントのトレース比較|
|ZoneEventTransportBridge|実装済み|zone 切断後に terminal が UDP で送れないことを検査|例外発生位置を網羅する障害注入|
|ZoneProgressEventDecoder|実装済み|共有 decoder に委譲、受信から outbox への接続を照合|全壊れた wire 入力の差分|
|ProgressEventClient|実装済み|イベント要求と完了の接続、共通 HTTP 枠の待機・停止|全 event outcome の独立した HTTP 差分|
|ZoneOutboxLeaseValidationClient|実装済み|lease の検証からの完了処理、共通 HTTP 枠の待機・停止|全 HTTP 失敗値の独立した差分|

割り当て済みの受信ハンドラに未登録はなく、上の 17 ファイルと 6 行範囲に単位ごと未実装のものは見つからなかった。

## NetPeer 移行後の最終確認

共有ツリーの移行済みのファイルを取り込み、試験では同一性を表す handle を test_peer fixture から取得した。退役 Applied ACK の試験を切断と別認証への通常置換の両方に適用した。正しい ACK の重複は受理し、session・zone・consumer・retirement の各識別子、source retire receipt、applied ID、最終 event sequence の不一致は拒否することを確認した。別認証への置換は、正しい ACK の後も successor を待つ。

開発コンテナで以下を実行した。ctest は専用の redis:7-alpine を起動し、GW_STORES_TEST_REDIS を設定して実行した。

```sh
cmake --build /build/gw-recovery --target seamless-gateway seamless_gateway_tests seamless_session_packet_tests -j2
ctest --test-dir /build/gw-recovery -R '^Recovery' -j1 --output-on-failure
/build/gw-recovery/gateway/seamless_session_packet_tests
```

ビルドの末尾は `[217/217] Linking CXX executable gateway/seamless_session_packet_tests`。通常版は `100% tests passed, 0 tests failed out of 78`（8.87 秒）、session は `[  PASSED  ] 10 tests.`（133 ms）。ログは /build/gw-recovery/next/freeze の shared-migration.log、final-normal.log、final-session.log。

```powershell
./server-cpp/tools/run-e2e.ps1 -GatewayExe /build/gw-recovery/seamless-gateway -ArtifactsName e2e-gw-recovery -Filter 'FullyQualifiedName~DisconnectingNotifiesTheZoneAndReconnectingRestoresProgress|FullyQualifiedName~AdventureTrailRemoteE2ETests'
```

出力末尾は `Failed: 0, Passed: 2, Skipped: 0, Total: 2, Duration: 20 s`。TRX は /build/e2e-gw-recovery/results/_3602adc0812f_2026-11-23_01_44_31_net10.0.trx。

最終の sanitizer 版は SEAMLESS_SANITIZE=ON、コンパイルとリンクの flags は -fsanitize=address,undefined、回復試験の実行時はリーク検査と両 sanitizer の即時停止を有効にした。専用 Redis を使用した。

```sh
cmake --build /build/gw-recovery/asan --target seamless_gateway_tests -j2
ASAN_OPTIONS=detect_leaks=1:halt_on_error=1 UBSAN_OPTIONS=halt_on_error=1:print_stacktrace=1 ctest --test-dir /build/gw-recovery/asan -R '^Recovery' -j1 --output-on-failure
```

末尾は `[101/101] Linking CXX executable gateway/seamless_gateway_tests`、`100% tests passed, 0 tests failed out of 78`（20.05 秒）。スキップ、ASan、LSan、UBSan の実行時診断はなかった。ログは /build/gw-recovery/next/freeze の final-asan-build.log と final-asan.log。ビルド時は Boost.JSON だけの最小例でも再現した GCC 14 の atomic_base.h の警告が 31 箇所で出た。

NetPeer の移行後、通常ビルドで stack 上に作った GatewaySession の初期化に GCC が警告を出した。recovery_fresh.cpp の fixture を既定初期化へ変更した。この版は上記の sanitizer 一式に含まれる。通常版の追加確認は `cmake --build /build/gw-recovery --target seamless-gateway seamless_gateway_tests -j2` → `[27/27] Linking CXX executable gateway/seamless_gateway_tests`、`/build/gw-recovery/gateway/seamless_gateway_tests --gtest_filter=RecoveryAdmission.*` → `[  PASSED  ] 1 test.`。担当の通常ビルドの警告は解消した。共有のリンクに含まれる別単位の tests/admin_store_test.cpp:266 に同種の警告が 1 件残る。ログは fresh-normal.log、fresh-shared.log、fresh-shared-test.log。

## 独立レビューの再確認用記録（重要 B・軽微 D）

### B　イベント転送の 3 秒期限

指摘を再現した。C# の ZoneEventTransportBridge.RunAsync は、bridge のキューから実行枠を得たあとに 3 秒の operation を開始し、同じ token を lease 検証と Progress HTTP に渡す。旧 C++ は検証後に 3 秒を取り直していた。現在は steady_clock の絶対期限と停止 token を OutboxLeaseClient に渡す。lease の実行枠待ちと検証 HTTP を外側の期限内に収め、Progress HTTP にはその残り時間を渡す。bridge の枠待ちの 1 秒、独立に開始する lifecycle / gather の lease 検証の設定は C# のまま。期限切れの完了は terminal ACK を持たず、メインスレッドで完了を drain した後に同じ要求を再受付する。

C# の元の bridge、authority、lease、progress をテストアセンブリから呼んだ結果は以下のとおり。時間は単調時計での実測値。

|元の C# で止めた場所|Progress 開始|ACK なしの完了|Progress 呼出数|完了の解放前／解放後|
|---|---:|---:|---:|---|
|2 秒後に lease を通して Progress で待機|2009 ms|3033 ms|1|Duplicate／再送を受理し ACK|
|lease の検証中|呼出なし|3005 ms|0|Duplicate／再送を受理し ACK|

比較コマンドは `dotnet build tests/compare/recovery/RecoveryReference.csproj -c Release -m:2 --artifacts-path /build/gw-recovery-ref -p:RecoveryReferenceRoot=/src -p:RestoreConfigFile=/src/NuGet.Config`、続いて `dotnet /build/gw-recovery-ref/bin/RecoveryReference/release/RecoveryReference.dll --event-deadline`。出力は /build/gw-recovery/review-bd/reference-deadline.log。C++ の RecoveryEvent.LeaseAndProgressShareDeadlineAndRetryOnlyAfterDrainingCompletion は、受信登録から実 HTTP の lease・Progress サーバーを通して両系列を検査する。初回だけ lease で 3700 ms、または lease で 2000 ms と Progress で 1700 ms 待たせる。3300 ms で完了を drain し、同じ要求の再送にだけ terminal ACK が届くことを確認した。

### D　Linux の private runtime control

指摘を再現した。C# は listening メッセージの後、最初の tick の前に設定を調べる。3 変数すべて未設定なら起動を続ける。一つでも存在すると pipe と ID を ASCII の 1–128 文字で検査し、token を .NET の UTF-8 変換後の 32–256 バイトで検査する。不正なら InvalidOperationException、有効な構成を Linux で指定すると PlatformNotSupportedException。どちらも stderr に `[FATAL] Gateway main loop terminated with unhandled exception: <例外型>` を 1 行出し、終了コードは 1 だった。C++ は main.cpp の同じ位置でこの条件を検査し、サーバーを停止して同じ終了結果を返す。

Linux の両実行ファイルを専用 Redis に向け、`bash tests/compare/recovery/private-control.sh /build/e2e-gw-recovery/publish/GatewayServer/release/GatewayServer.dll /build/gw-recovery/seamless-gateway "$GW_STORES_TEST_REDIS" /build/gw-recovery/review-bd/shared-private` で比較した。全未設定・空・欠落・名前の禁止文字・名前長 128/129・token 31/32/256/257 バイト・多バイト文字列・不正 UTF-8 の置換で下限／上限をまたぐ場合の計 13 条件で一致。未設定は両者とも listening 後 3 秒間稼働し、検査側が終了させた。残り 12 条件は両者とも自ら終了し、終了コードと stderr の全バイトが一致した。shared-private.log に各結果がある。

### 他の HTTP・Redis の待ち

- NormalProgressHttp と LifecycleRecoveryProgressClient の枠待ちとリクエストのタイマーは元の NormalProgressClient.cs:395、LifecycleRecoveryProgressClient.cs:101 と同じ独立した区間。GatherPermitRecoveryCoordinator の検証と再照会は C# も個別の Task として開始する。lifecycle の pre-validation、Progress 呼出し、post-validation も各段階で開始し、C# の shutdown token に bridge と同じ 3 秒の外側制限はない。共通 HTTP は一つのタイマーで DNS、接続、ヘッダー／本文の受信を扱う。placement の topology RPC は呼出元の remaining を使用する。確認した HTTP 経路では B と同じ期限取り直しをほかに認めなかった。
- **Redis では別の再現例がある。** stores_connection.hpp の await_connection は再接続後に SyncTimeout の残りを渡すが、初回 Lua の eval は SCRIPT LOAD の後に EVALSHA を逐次送信し、2 回目に残り時間を計算し直さない。専用 Redis とローカルの遅延プロキシで、SyncTimeout=1000 ms、初回の Lua コマンド送信ごとに 700 ms の遅延を与えた。プロジェクトの StackExchange.Redis で `ScriptEvaluate("return 17")` は **1008 ms で RedisTimeoutException**。同じ条件で C++ の実装 Connection::eval は **1400 ms で 17 を返した**。プロキシが見たコマンドは C# が SCRIPT、EVAL、C++ が SCRIPT、EVALSHA。副作用のないスクリプトで観測した結果で、永続データの重複書込みは検証していない。
- Redis の再現ソース、転送プロキシ、出力は /build/gw-recovery/review-bd/redis-audit/ の Program.cs、probe.cpp、delay.pl、cs.log、cpp.log、wire.log。今回の担当はこの経路の点検までで、stores の実装は変更していない。初回の load、NOSCRIPT 再読込、バッチの複数応答で同じ絶対期限を渡す範囲を、stores の修正時に確認する必要がある。

### 反映後の試験

`cmake --build /build/gw-recovery --target seamless-gateway seamless_gateway_tests -j2` でリンクし、専用 Redis を使った `ctest --test-dir /build/gw-recovery -R '^Recovery' -j1 --output-on-failure` は `100% tests passed, 0 tests failed out of 79`（16.31 秒）。ASan / UBSan 版でも `ctest --test-dir /build/gw-recovery/asan -R 'RecoveryEvent.LeaseAndProgress' -j1 --output-on-failure` は 1/1、7.59 秒で成功した。試験のローカル時計の型名を修正して -Wshadow を除いた後、共有バイナリで期限試験を再実行した。ログは /build/gw-recovery/review-bd/ の shared-tests.log、asan-deadline.log、shared-final-build.log、shared-deadline.log。

後続の stores 修正で、上記の初回 Lua の期限差も解消した。同期・非同期・分割応答と再接続を比較し、共有の stores 試験 18 件と Redis 障害 E2E が通った。[実測と修正範囲](stores_outage_report.md#初回-lua-の-synctimeout-と複数応答追加レビュー)
