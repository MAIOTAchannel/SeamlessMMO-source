# Gateway の gameplay 中継と接続点の点検

## 実装の対応

GatewayExecutableRun.cs:470–487 の受信振り分けを通して、Transport::bind が Ports::gameplay を設定する。GatewayServer.cs:8938–8978 の RelayGameplay と GameplaySenderValidator.cs:33–83 に対応する。MoveInput、AttackRequest、DodgeRequest、PlayerInterestSettings の連結本文を全て読み、各 EntityId と現在の admission を照合し、再符号化と元のバイト列の一致を確かめてから現在の ZonePeer への link に送る。channel と delivery method を維持する。以前の entity を許す境界は ResolveGameplayEntity と同じで、binding ACK 待ちまたは現在の転送先を照合できる場合。現在 entity の送信に一律の ACK 待ちは加えていない。

未認証・準備前・回復中・不正な本文は送信を破棄して rejection を計上する。受信元が登録済みのゾーンなら未フレームの中継を拒否する。検証後に link が無い場合は UTC と peer の数値 ID ごとに1秒間、2件目以降のログを抑え、次の出力に件数を添える。切断で抑制状態を削除する（GatewayServer.cs:9560–9561）。

## 任意の接続点の確認

gateway/include の公開ヘッダ88件と gateway/src の実装66件を対象に、std::function のフィールド・型別名、空実装・定数だけの実装、未実装を示すコメントを検索し、候補を生成・登録・使用箇所に照合した。以下はソース上の接続確認であり、全コールバックを実行したという結果ではない。

| 入口 | 本番の設定・呼び出し元 |
|---|---|
| Ports::connect_zone, peer_endpoint, peer_connection_state, peer_is_connected, disconnect | main.cpp の transport.bind → transport.cpp、lnl の manager と incarnation を参照 |
| invalidate_events, zone_event_capability_current, activate_events, reliable_queue | 同じ bind が EventPolicy と lnl の実接続に設定 |
| binding_permit | gameshared.cpp register_gameshared、binding ACK から呼ぶ |
| current_active_admission | recovery_admission.cpp で設定し、現在の admission を取得 |
| has_pending_destination_transfer | transfer.cpp が起動時に設定し、停止時に解除 |
| gameplay | 今回 transport.cpp で設定。以前は呼び出しだけだった |
| Ports::peer_events、Transport::peer_event | 複数単位が受信者を列挙登録し、main.cpp はアドレス変更の通知を設定 |
| ExecutorHooks の close_intake, request_stop, join_until、tick/start/stop のフック | 各実行器が host に登録し、host.cpp が時系列順に実行 |
| state.hpp の ZoneTable::publish_registration の invalidate_capability | フィールドではなく公開時の引数。placement 側が実際の callback を渡し、テストでは省略可能 |
| stores、session、placement、progress、topology、social、gameshared、recovery、admin、transfer の runtime | host.cpp の register_units が全単位を登録し、単位ごとの Start で生成 |
| progress_http の Transport / Completion / record_route、placement と recorded の完了 | progress_http.cpp の HTTP クライアント／完了・メトリクス処理。テスト用 transport は省略可能 |
| ProgressRefreshContext の source_current, matches_unindexed_target, stage, after_projection, target_lost、projection の send_packets | recovery_event_bridge.cpp、recovery_gather_recovered.cpp 等が要求ごとに設定。対象の再確認・送信など用途別のフック |
| recovery の ReadyAdmissionActions、gather fence、completed event、HTTP slots、lifecycle 操作 | recovery_admission.cpp が ready の actions を生成。recovery_gather.cpp が progress の実 fence を渡す。イベント・リース操作の callback は依頼ごとに生成 |
| TransferRuntime::submit | transfer.cpp が placement transport に接続。停止時に解除 |
| config の Environment、send の deferred effect、worker・RPC の job | 呼び出し・キュー要素単位の関数引数。Remote の制御送信は即送信し、遅延 effect だけを commit/abort する |
| social.cpp の remove_guild_progress_session と remove_last_guild_invite_revision | 空実装。Remote では元の Legacy ローカル辞書にエントリが作られず、公開構成で消す対象がない |
| stores の RedisInvites::sweep_expired と in-memory リアルタイムバスの定数 | C# RedisGuildInviteStore は IGuildInviteStore.cs:68 の空リスト実装を利用。テスト用 in-memory バスの ready / invalid は既定値で、本番 Redis transport への差し込み漏れではない |

今回の静的点検で、gameplay のほかに本番設定が欠落した必須のグローバルコールバックは見つからなかった。

## ビルド・試験（lnl 差し替え前）

以下の `BUILD_ROOT` は開発コンテナのビルド領域、`WORLD_MOUNT` は読み取り専用のワールドパックを表す。

- 隔離コピー BUILD_ROOT/gw-relay/work/server-cpp で seamless-gateway と seamless_gameplay_relay_tests を -j2 でビルド。3/3 通過。
- 共有反映前に transport.cpp と transport.hpp の元ファイルの SHA-256 が一致することを確認。CMake は直前の内容に試験ターゲットの3行だけを追加した。
- 共有ツリーから BUILD_ROOT/gw-relay/shared に Debug ビルド。末尾は [206/207] Linking CXX executable seamless-gateway、[207/207] Linking CXX executable gateway/seamless_gameplay_relay_tests。ctest --test-dir BUILD_ROOT/gw-relay/shared -R '^GameplayRelay\.' -j1 は 100% tests passed, 0 tests failed out of 3 (0.08 s)。
- C# の GameplaySenderValidatorTests の4種類、混合集合の拒否、不明・切断・空本文、offset、旧 ID の書き換えをテストに含めた。実 UDP では拒否すべきバッチを先に送り、同じ reliable ordered channel 0 の次の許可バッチだけがゾーンまで届いた。ログは 999ms と 1000ms の境界で件数も検査した。
- ZoneServer 担当から指定された ワールドパック admin-debug-pp-v2-a を WORLD_MOUNT に読み取り専用でマウントし、ZONE_WORLD_PACK=WORLD_MOUNT、SEAMLESS_ADMIN_SERVER_ARTIFACT=BUILD_ROOT/zone-host/admin-artifact/seamless-zone、SEAMLESS_E2E_GATEWAY_EXE=BUILD_ROOT/gw-relay/shared/seamless-gateway を設定。dotnet test BUILD_ROOT/zone-host/ref/bin/E2ETests/debug/Seamless.E2ETests.dll --filter FullyQualifiedName~AdminUnityArtifactTests は Passed: 1, Failed: 0, Skipped: 0 (7 s)。TRX は BUILD_ROOT/gw-relay/artifact/_8b3279eaf951_2026-11-23_00_44_14_net10.0.trx。修正前の失敗箇所は ZoneServer 担当提供の観測。
- ピア識別子の差し替えでは、ログのキーは .NET と同じ数値 peer ID のままにする。新しい識別子と試験の合成 peer への更新は lnl 移行担当に引き継いだ。
- Gateway だけを C++ に差し替えた実行: ./server-cpp/tools/run-e2e.ps1 -GatewayExe BUILD_ROOT/gw-relay/shared/seamless-gateway -ArtifactsName e2e-gw-relay -Filter 'FullyQualifiedName~AuthToGatewayE2ETests|FullyQualifiedName~Phase6RealtimeE2ETests'。Passed: 31, Failed: 0, Skipped: 0 (2 m 42 s)。TRX は BUILD_ROOT/e2e-gw-relay/results/_f3cb80df40ca_2026-11-23_00_45_00_net10.0.trx。

## 既存 echo 試験の回帰

Gateway.EchoHandlerPreservesFiveDeliveryMethods は ActivityLogPacket を client/zone の channel 0/1 で購読し、UDP 往復後の配送方式・channel・本文と送信計数を検査する。旧版の生データ経路は gameplay フックが空のとき購読先へフォールバックした。本番フックの接続後は最初の channel 0 の ActivityLogPacket が送信者検査で拒否され、修正前の凍結コピーでは返信待ちが 3.079 秒で失敗した。

試験で bind と echo の登録後に、生データを試験側の購読先に流す callback を明示する。本番コードの許可型や送信条件は変更しない。凍結前の写しで同じ echo 試験（5配送方式）を3回連続実行して全て合格し、GameplayRelay の3試験も合格した。

## lnl 差し替え後の全件確認

移行後の共有ソースを写し直し、世代つき NetPeer のまま echo 試験を3回連続実行して合格した。試験の4行だけを共有ツリーへ反映した後、Debug 構成で `cmake --build "$BUILD_ROOT/gw-relay/shared" --target gateway/all -j2` を実行し、全ターゲットがリンクできた。

Redis を使う試験には tests/compare/stores/errors.sh で専用の3プロセスを起動し、その環境で Gateway の CTest を `ctest --test-dir "$BUILD_ROOT/gw-relay/shared/gateway" -j1 --output-on-failure` で実行した。

```text
100% tests passed, 0 tests failed out of 359
Total Test time (real) = 21.81 sec
```

## 独立レビュー A・C・E の照合

比較用の `tests/compare/transport/TransportReference.csproj` は C# Gateway を参照する。loopback の NetPeer、binding 待ちのセッション、レベル 1 の HP 100 のスナップショットを用意し、実際の HandleControlPackets、HandleMovementSnapshotPackets、OnZoneBindingAcknowledged、OnPlayerVitalsReport を呼ぶ。受付数は Vitals のハンドラ、dispatch は Gateway の Prometheus カウンターの差分、応答数はクライアントが復号した disabled permit の数。「単独 Vitals」の送信元はそのセッションの現在 Zone。

| C# で実行した入力 | Vitals 受付 | Vitals dispatch | 応答 | 処理後 HP | 未消費 byte |
| --- | ---: | ---: | ---: | ---: | ---: |
| client channel 1、ACK | 0 | 0 | 1 | 100 | 0 |
| client channel 1、ACK と Vitals | 0 | 0 | 1 | 100 | 0 |
| Zone channel 1、Vitals | 1 | 1 | 0 | 37 | 0 |
| Zone channel 2、Vitals | 1 | 1 | 0 | 37 | 0 |

**A**　指摘を確認した。GatewayServer.cs の TryHandleZoneBindingAcknowledgementWithoutProgress と HandleControlPackets（9240–9266、9277–9306）に合わせ、先頭の型が ACK なら残り全体を ACK 専用 processor に渡す。正常な ACK の副作用はその場で発生する。別型や不完全な後続パケットで読み取りが止まると、通常の制御トランザクションには空の本文が残る。ACK 以外で始まる制御の dispatch は従来どおり型ごとに計上する。

**C**　指摘を確認した。GatewayExecutableRun.cs の 477–487 行と GatewayServer.cs の 9315–9321 行に合わせ、Zone channel 2 が Zone channel 1 の登録先を参照するようにした。channel 2 の送信元情報は保持し、通常の制御トランザクションと ACK 専用処理は channel 1 でのみ開始する。admin の 3 型も C# の SubscribeControl と同じく両ソケットに登録し、各ハンドラがセッションまたは Zone を照合する。

| channel | Gateway が受信する経路 | 実 Zone の送信を照合した箇所 |
| --- | --- | --- |
| 0 | client の認証済み gameplay。Zone のフレーム化されていない gameplay は破棄 | クライアント宛の通常 payload は Zone から TargetedPacket として channel 1 に載せる |
| 1 | 両ソケットの通常の制御。先頭 ACK は専用処理 | C# GatewayConnector.cs の 890、4166 行と C++ gateway_session.cpp の PlayerVitalsReport はともに制御送信。登録・binding・targeted payload もこの経路 |
| 2 | Zone は通常の制御の全購読型。client は gameplay の検査 | C# GatewayConnector.cs の 5472 行から NetworkManagerBase.SendMovementSnapshotPacket、C++ GatewaySession の TargetedMovementSnapshotPacket はともに Sequenced。Vitals をこの channel に載せる比較は許容する受信範囲を検証する |
| 3 | Zone の ReliableOrdered event 専用経路 | C# NetworkManagerBase.TrySendZoneEventPacket と C++ GatewaySession::send_event が durable event request を送る。先頭が event 型なら他 channel では無視する |

**E**　指摘を確認した。GatewayServer.cs の 31–39、88、504 行は既定の int.TryParse を使う。C# 実行値は `+9123` とその前後に ASCII 空白・タブ・CR を加えた入力が 9123、`-0` が 0。桁区切り、二重符号、前後の NBSP、32 bit 上限を超える値は UDP port の既定値 9050 になった。C++ は同じ解析を client/zone/metrics port と loop sleep に使う。C# が NumberStyles.None を明示するリース秒数、正の件数上限、Progress タイムアウトには符号と空白を許さない。

**認証から中継まで**　AuthToGatewayE2ETests.AuthenticatedGameplayReachesZoneAfterCurrentEntityBinding を 1 件追加した。Zone 登録前の未認証送信、ログイン・入場・ACK 完了後で entity binding 前の送信、gameplay 対象外の型の送信を各々カウンターで確認する。fake Zone が実際の ClientJoin2 の識別情報で PlayerEntityBinding2 を送り、同じ接続上の順序付き制御で処理完了を確認する。最後に受け取った channel 0 の本文が 1 件で、正規の interest の送信バイトと一致することを検査する。既存の単体試験 ReportsSuppressedRouteWarningsAtTheOneSecondBoundary は、認証済みの entity に対する Zone への link だけを取り除いた状態の生存とログの間引きを検査する。

### 再実行方法

開発コンテナのリポジトリルートで、`OUT` を専用のビルド用ディレクトリに設定する。参照プログラムの出力例は上表の通り。

```sh
ref=server-cpp/gateway/tests/compare/transport/TransportReference.csproj
dotnet build "$ref" -c Release -m:2 --artifacts-path "$OUT/csref"
ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS=8 GATEWAY_MAX_REGISTERED_ZONES=4 \
    dotnet "$OUT/csref/bin/TransportReference/release/TransportReference.dll"
cmake --build "$OUT/bin" --target gateway/all -j2
ctest --test-dir "$OUT/bin/gateway" -R 'AckBatchConsumes|LeaseAndSecurityConfiguration' --output-on-failure
```

通常 E2E は `server-cpp/tools/run-e2e.ps1 -ArtifactsName e2e-gw-review -Filter FullyQualifiedName~AuthenticatedGameplayReachesZoneAfterCurrentEntityBinding` を使う。C# の全サービスが既定。Gateway 差し替えには `-GatewayExe`、4 サーバー差し替えには更に `-AuthExe`、`-ZoneManagerExe`、`-ProgressExe` を指定する。全体の選択条件は `-Filter 'Hosting!=ManagedArtifact'`。

### 実行結果

| 実行内容 | 結果 |
| --- | --- |
| C# Gateway 実体を使った比較プログラム | 実際の Port は 9123。ACK と Vitals の 4 ケースは上表のとおり |
| Debug の作業用の写し、`gateway/all`、Redis fixture 付き Gateway CTest | 360/360 成功（21.70 秒） |
| 新規 E2E 最終版、全 C# | 1/1 成功（11 秒） |
| 同、Gateway のみ C++ | 1/1 成功（6 秒） |
| 同、Auth・ZoneManager・Progress・Gateway が C++ | 1/1 成功（5 秒） |
| 4 サーバー C++ の全体、`Hosting!=ManagedArtifact` | 追加 1 件、81 成功・0 失敗・3 スキップ（84 件、4 分 59 秒）。既存基準は 80 成功・3 スキップ |

写しでの全体実行後、認証済み entity が存在する時点でも未認証 peer の送信を拒否する観測を追加した。最終版を上記の 3 構成で個別に実行し、以下は共有ツリーへの反映後に再確認した結果。

- `cmake --build "$BUILD_ROOT/gw-relay/shared" --target gateway/all -j2` はリンクまで成功し、コンパイラ警告は 0 件。
- 共有ツリーで並行追加された RecoveryEvent の 1 件を含み、Gateway 単体は 361 件。初回は 360 成功で、Stores.LoadingHandshakeDoesNotProduceApplicationServerError の PING が期待した Redis エラーを返さず、通常の status を返した。専用 Redis を新しく起動し、同じ CTest を `-R '^Stores.LoadingHandshakeDoesNotProduceApplicationServerError$'`、続いて同名の `-E` の順で全件実行し、1/1・360/360 成功。
- 最終版の E2E assembly と共有ツリーの Gateway 実行ファイルで、4 サーバーを C++ にした全体試験を再実行した。新基準は旧基準から成功 1 件増の **81 成功・0 失敗・3 スキップ**。

```text
100% tests passed, 0 tests failed out of 1
100% tests passed, 0 tests failed out of 360
Passed!  - Failed: 0, Passed: 81, Skipped: 3, Total: 84, Duration: 4 m 52 s
```
