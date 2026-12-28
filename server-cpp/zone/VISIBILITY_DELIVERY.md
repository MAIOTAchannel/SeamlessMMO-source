# 担当 08　可視性・境界・配送

## 移植元と入口

C# のパスは `unity/Assets/_Server/Scripts/` 基準。行数は SOURCE_MAP.md の対象版。

| C# | 行数・対象 | C++ | 戻り値または副作用 |
|---|---|---|---|
| System/SpatialGrid.cs、System/SpatiallyDistributedSelector.cs | 83、147 | interest_grid.hpp/.cpp | XZ セルを X→Z の昇順で列挙。セル内は登録順。現在可視の候補を優先し、残り枠は最寄りの一体、それ以後は選択済みの全体から最も離れた一体 |
| GatewayConnector.cs | 全 5660、主に 566–727、3407–3825、3826–4501、4502–5274 の可視性・配送処理 | InterestGrid、GatewayInterest、DrainWaves、dispatch_route | 自分の Spawn、退出の Despawn、可視範囲、距離 tier、再送、スナップショット sequence、計画停止の退避波 |
| ZoneBoundaryTrigger.cs | 522 | ZoneBoundary::process_boundary、BoundaryBox | 03 の oriented_box_overlaps と前回集合から prewarm・取消・転送を順に deliver |
| StarterTownZoneRouter.cs、StarterTownEnemyOwnershipGuard.cs | 319、69 | StarterTownZoneRouter::route、enemy_should_return | 半開の所有範囲と共有辺、30 m 先の prewarm、3 秒後の再要求。敵は呼出側で同一シーンの生存個体に絞って EnterReturn |
| System/GhostEntitySystem.cs | 756 | GhostSystem、GhostPresentation | manager と世代、entity lifecycle、heartbeat、tombstone、期限、表示位置、更新・破棄パケット |
| NetworkSendQueue.cs、Packets/QueuePackets.cs | 113、35 | SendQueue、dispatch_gameplay | Broadcast、Peer、ExceptPeer の値を FIFO で処理。Area は unsupported コールバックで対象を報告 |
| Npc/NpcDirector.cs | 308 | NpcDirector::resolve_spawn_area、spawn_legacy、late、destroy | 旧配置の候補地、順次生成、管理 NPC の移動、初回静止または消失の通知 |

## 07 と 11 の接続

1. `GatewayHooks::control` の `PlayerInterestSettingsPacket` は `GatewayInterest::set_settings` に渡す。最大距離 50 m、他プレイヤー上限 30 が既定。設定を受け取ったセッションだけが再計算対象。設定変更時は前回構築したグリッドを検索し、距離の判定には現在位置を使う。管理観測は該当セッションに `observe` で登録する。登録時の半径は 1–500 m、有効期限は unscaled time + 2 秒。
2. join では 07 の binding 成功後、通常参加なら `GhostPresentation::remove_session` → `InterestGrid::join` で所有者の Spawn・任意の Health を返し、`send_targeted` → `GatewayInterest::refresh_interest`。管理シーンと TransferReady は元の join 種別に沿って 07 から送る。prewarm 中は所有者 Spawn と興味登録を保留する。退出では `GatewayInterest::leave(session, id)`。可視性用の actor lookup は entity の現在位置と、存在する場合に限り admin state、health、guardian telegraph の順のペイロードを返す。戦闘などが閲覧者へ配信する場合は `InterestGrid::to_viewers` を使う。
3. FixedUpdate は bounded metrics → admission → respawn → vitals → guardian 再送 → `DrainWaves::tick` → `fixed_refresh_due(unscaled_time)` が真なら `GatewayInterest::refresh_interest` → 各境界の `process_boundary` → `StarterTownZoneRouter::route` → 生存中の同一シーンの敵に所有権判定、の順。退避波には prewarm 除外後のセッション辞書順の全 ID を渡す。所持数は位置取得失敗も含む。静止中も既定 0.5 秒ごとに interest を更新する。
4. 境界の box は transform の local/world 行列、rotation、lossyScale、collider の local center/size を渡す。動的な姿勢は 03 の `stage_pose` とシーンの固定同期点を使う。`resolve_hit` は shape の親を辿った entity/session と **ヒットした子 collider の Transform.position** を返す。出口の lookup は現在の root の位置・速度を返す。NPC span は gateway の NPC 辞書順で、collider のない矢も含む。プレイヤー抑止集合は境界間で共有し、転送到着時に session を追加する。NPC の到着時は各境界の `suppress_npc` に渡す。転送成功時のみ 11 が敵の離脱通知、NpcDirector と gateway の登録解除、非リサイクルでの entity 解放を実施する。
5. `dispatch_route` は 07 の request_transfer/cancel_prewarm を使う。NPC 転送は最初の認証済み Gateway を選び、生成済み NpcTransferPacket を送る。BoundaryVitals には現在 HP、弾なら残寿命・ダメージ・陣営を渡す。StarterTown の active span は元の FindObjectsByType(None) と同じ PlayerMovement 順。05/06 の攻撃候補順は引き続き GatewayEntities の active session 辞書順、続いて Player prefab の ghost 辞書順。NPC は NPC 辞書キー順。
6. LateUpdate は **MovementSystem::late → NpcDirector::late → GhostPresentation::sweep と publish → SendQueue::flush**。`MovementEmission::update` は `InterestGrid::publish` に渡し、その戻り値を `send_targeted` で送る。full_tick_position は 04 の全量位置処理。距離 tier は 15/30 m、divisor は C# が 1/3/10、C++ の既定は 2/4/10（自分自身は常に 1、OPERATIONS.md 参照）。移動は閲覧者ごとに `MovementBatcher` でまとめ、npc 段の終わりに送る。初回配送の予約と force は C# の短絡評価順。整数 frameCount と uint entityId を加算して剰余を取る。
7. Ghost の認証は 07 の GatewayHello 済み peer に限定する。control の EntityGhostUpdatePacket / EntityGhostRemovePacket を `GhostPresentation::receive` に配送する。自ゾーンの packet、active な地元 session への自己複製は除外する。表示 ghost は EntityRegistry と gateway.ghosts にだけ登録し、移動、AI、物理の shape は作らない。破棄は recycle=false。送信側は `GhostSystem` の初期値と `observe_source` に UTC ticks を渡す。manager 名は registrar の ZoneId。publish の actor lookup は EntityRegistry の割当世代を lifecycle として返す。速度は PlayerMovement 優先、次いで INpcVelocitySource。既定 0.1 秒間隔、最終更新から **3 秒を超えた** ghost が期限切れ。
8. 移動スナップショットは 07 の session 宛 channel 2 Sequenced、興味通知と境界・ghost の制御は channel 1 ReliableOrdered。通常ゲームキューは channel 0、既定 ReliableOrdered。`flush` の dispatch に `dispatch_gameplay` と Server の接続イベント順の peer 列を渡す。ゲームキューの broadcast は未認証も含む Server.peers と同じ対象。ghost の宛先列には認証済み Gateway だけを使う。

07 ヘッダへの追加は `ZoneControlRequest` の `EntityGhostUpdatePacket` と `EntityGhostRemovePacket`、`GatewaySession::visibility_gateway_peers() const`、`GatewaySession::send_visibility_payload(peer, payload, channel, method)`。後二者の実装は 08 所有の send_queue_gateway.cpp。07 の既存の variant 購読で ghost も処理される。

## 実装上の対応と照合範囲

- 辞書・集合から外部に見える列挙には DotnetRuntime::unity_mono を使う。検索専用の逆引きは C++ の map でも順番を外へ出さない。セッションごとの snapshot sequence と entity ごとの snapshot sequence は別に管理する。
- C# の `await InstantiateAsync` は C++ の同期割当で置き換える。描画用 GameObject のロード時間は再現しない。NpcDirector の旧配置は spawn ごとに insideUnitCircle を一度取得し、割当が成功した id だけを登録する。Unity の乱数との一致には同じサンプル列を渡す。
- キューは enqueue 時点の値を所有する。C# の参照型パケットを enqueue 後に書き換える使い方は値渡しに移行する。Unity の異なるチャネル間には受信順の保証がない。記録照合は各 ReliableOrdered チャネル内で packet の個数、順序、全バイトを比較する。

## Unity の実測手順

PlayMode の `VisibilityRecordingTests.Record` は既存の C# を呼び、loopback 上で実際に受信したバイトを採る。fixture のための session と binding はテストが設定する。出現直後の所有者 packet、静止中の RefreshAllInterests、NPC 登録解除、二つの子 collider を持つプレイヤーの境界往復、Broadcast/SendExcept/SendTo の flush を含む。境界は本体と同じ Physics.OverlapBoxNonAlloc を同期後にもう一度呼び、結果順を保存する。測定対象は明示同期した fixture で、実シーンの PlayerLoop における自動同期のタイミングはこの記録の対象外。

```powershell
$repo = (Get-Location).Path
$env:ZONE_VISIBILITY_RECORD = 'P:\Temp\cstocpp-zone-records\visibility\v1.json'
$editor = 'C:\Program Files\Unity\Hub\Editor\6000.3.21f1\Editor\Unity.exe'
& $editor -batchmode -nographics -projectPath "$repo\unity" -runTests -testPlatform PlayMode -testFilter VisibilityRecordingTests.Record -testResults 'P:\Temp\cstocpp-zone-records\visibility-test.xml' -logFile 'P:\Temp\cstocpp-zone-records\visibility-unity.log' | Out-Null
docker run --rm -v "seamless-cpp-build:/build" -v "P:\Temp\cstocpp-zone-records:/records:ro" seamless-cpp-dev:latest /build/zone-08/zone/zone_visibility_replay /records/visibility/v1.json
```

Unity の出力は XML の passed 1 と schema version 1 の JSON。frame は X オフセットと実際の shape ID 順、message は channel、LiteNetLib DeliveryMethod 値、wire 全体の hex。C++ は固定された同じ形状の場面に二つの sphere を登録して再生する。成功時は `matched 5 boundary frames and 9 packets on 2 ordered channels`、不一致はフレームのヒット列またはチャネルの最初の packet 番号と両方の hex を表示して exit 1、形式エラーは exit 2。

単体テスト用 `tests/zone_router_analytic.json` は手計算の wire と fixture の探索順による基準データで、Unity 実測は上の手順で別途採取する。


## 検証に使ったコマンド

リポジトリ直下の PowerShell から順番に実行する。CMake の出力と一時ファイルは開発コンテナのビルド用ボリュームに置く。

```powershell
$modules = '-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;zone'
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/zone-08 -G Ninja $modules -DCMAKE_BUILD_TYPE=Debug
./server-cpp/tools/dev.ps1 cmake --build /build/zone-08 --target zone_visibility_test zone_visibility_replay zone_gateway_session_test -j2
./server-cpp/tools/dev.ps1 ctest --test-dir /build/zone-08 -R '^(ZoneVisibility|GatewayPeer)\.' --output-on-failure
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/zone-08/asan -G Ninja $modules -DSEAMLESS_SANITIZE=ON -DCMAKE_BUILD_TYPE=Debug
./server-cpp/tools/dev.ps1 cmake --build /build/zone-08/asan --target zone_visibility_test zone_visibility_replay zone_gateway_session_test -j2
./server-cpp/tools/dev.ps1 ctest --test-dir /build/zone-08/asan -R '^(ZoneVisibility|GatewayPeer)\.' --output-on-failure
```

通常構成の結果は `100% tests passed, 0 tests failed out of 26`（0.30 秒）。担当 08 は 17 件で、07 の GatewayPeer 回帰が 9 件。08 には実際の 07 の packet dispatcher に serialized ghost を入力して、未認証 peer の除外、表示登録、既存 sequence の維持、期限切れ、再登録と remove までを検査する試験を含む。

ASan/UBSan の結果も `100% tests passed, 0 tests failed out of 26`（2.32 秒）。担当 08 のソースと試験は両構成で同一。並行作業中の 07 では、両ビルドの間に join2 回帰のテスト名と条件が更新された。

手製 JSON に対して通常構成の再生器は `matched 5 boundary frames and 9 packets on 2 ordered channels` を出力した。同じ JSON の frame 0 のヒット順だけを逆にして `/build/zone-08/negative.json` に置いた結果は `frame 0 Unity hits [2,1] C++ hits [1,2]`、終了コード 1。

Unity 6000.3.21f1 の Editor 参照 DLL と、この checkout の Library/Bee が持つ Seamless.Server・Seamless.Shared・LiteNetLib・NUnit 等の参照を用い、コンテナ内 Roslyn で記録ツールをコンパイルした。プロジェクト同様に CS1701/1702 の参照アセンブリ版警告を抑制した実行は exit 0、出力は `/build/zone-08/recorder/VisibilityRecordingTests.dll`（14,848 バイト）。Unity は起動していない。実際のヒット順と loopback の Unity wire は採取後に上記 replay で照合する。Fixed と Late の同じ実行順位の component 間の自然な順序は担当 12 の PlayerLoop トレースで確認する。

## Unity 実測 v1 の照合と v2 の再採取

Unity 6000.3.21f1 の PlayMode が出力した `visibility/v1.json` と `visibility/v1-repeat.json` は各 1,927 バイト。両ファイルの SHA-256 は `E19DD62930DA017A46A775985887E70400D2C34DFDBA3605C0558A3C10634AEA`。次のコマンドで読み取り専用マウントから順に再生した。

```powershell
foreach ($name in 'v1','v1-repeat') {
    docker run --rm -v seamless-cpp-build:/build -v 'P:\Temp\cstocpp-zone-records:/records:ro' seamless-cpp-dev:latest /build/zone-08/zone/zone_visibility_replay "/records/visibility/$name.json"
}
```

| Unity 記録 | 境界フレーム | ゲームパケット | 最初の不一致 | 終了コード |
|---|---:|---:|---|---:|
| v1 | 5/5 | 9/9 | なし | 0 |
| v1-repeat | 5/5 | 9/9 | なし | 0 |

両回の出力は `matched 5 boundary frames and 9 packets on 2 ordered channels`。同じ fixture の再採取なので、確認した入力系列は 1 種類。C++ の物理・移動・辞書実装に修正を要する差は、この実測では出なかった。

| 経路 | v1 の JSON と wire に残った内容 | v1 で判断できる範囲 |
|---|---|---|
| OverlapBox | 同一 player の子 sphere 2 個。X が 0, 0, −2, 0, +2 の順で、ID 列は [1,2], [1,2], [], [1,2], [] | 明示的な Physics.SyncTransforms 後の単一 box のヒット順。別 session 同士の順、回転した box、大数の結果、実シーンの同期時点は未測定 |
| 前回集合・出口 | channel 1 の後半 4 通が prewarm → cancel → prewarm → transfer。最初の滞在は二重 prewarm を出さず、−X と +X で出口判定が分かれた | 一つの session の往復と子 collider の重複排除。複数の同時離脱時の辞書順は未測定 |
| 興味の join / exit・静止中の再計算 | channel 1 の先頭 3 通が 730001 の所有者 Spawn、730002 の NPC Spawn、同 NPC の Despawn。fixture は NPC 登録後に 2 回再計算し、その後登録解除 | 所有者 Spawn はテストが明示送信。実際の join プロトコル、距離での exit、各呼出し直後の集合、2 人の閲覧順は記録にない |
| ghost 期限・NPC 位置 | NPC の spawn 座標は格納。ghost 通知と移動 snapshot は 0 通 | ghost の寿命と NpcDirector の LateUpdate 配信は未測定 |
| flush・同一フレームの配送 | channel 0 に Despawn ID 11, 13 の 2 通。唯一の peer を除外した 12 は受信 0 通。channel 0/1 とも ReliableOrdered | 同一チャネル内の FIFO は一致。別チャネルをまたぐ受信順、複数 peer 間の配信順、同値候補での辞書列挙順は立証しない |

### コーディネーターへの再採取依頼

記録ツールを schema v2 に拡張した。これまでの 5 フレーム・9 通を維持し、同一 Unity フレームに以下を加えた。受信側は channel 1 の ReliableOrdered マーカーで呼出しを区切る。マーカーはゲームパケット数から除く。C++ は各区間の全バイトと順番、ゼロ件の区間も比較する。

- 同じ境界へ 2 session・3 collider が進入し、左右へ同時退出して、再進入後に出口を交換する 4 フレーム。3 個のヒット順と、再利用された辞書スロットが転送・取消順へ与える効果を照合する。
- 2 人目の interest 登録、同じセル内で NPC の中間キーを削除して新しい ID を登録、2 視聴者への同時 Spawn、静止中の再計算、片方だけを 100 m 移動したときの Despawn を記録する。5 時点で両 viewer の実際の可視 ID 集合を保存する。集合はソートし、送信順は別途 wire のまま比較する。
- NpcDirector.LateUpdate が送った 1 通の TargetedMovementSnapshotPacket を channel 2 Sequenced で採取し、宛先、sequence、位置、速度と payload を比較する。異なるチャネルの到着順は判定に使わない。
- 既に表示中の ghost を 3 体用意し、最終受信から 4/2/4 秒の状態で本体の SweepTimedOutGhosts を呼ぶ。消える 2 体の順序、残る 1 体、閲覧者への Despawn を調べる。生成済みレコードの投入は fixture の準備で、Addressables の非同期生成と受信時の世代判定はこの記録には含まれない。
- StarterTown から West → East → South の共有辺に順に近づき、最後に South へ越える。本体の Route が出した prewarm・切替時の cancel・本転送を記録する。隣接先は論理ルーティング上の 3 地域であり、4 サーバー間の引継ぎは別の試験になる。

**v1 の 2 ファイルを保持し、v2 は別名で 2 回採取してください。** 上の「Unity の実測手順」の `ZONE_VISIBILITY_RECORD` を順に `P:\Temp\cstocpp-zone-records\visibility\v2.json` と `P:\Temp\cstocpp-zone-records\visibility\v2-repeat.json` に設定し、同じ `VisibilityRecordingTests.Record` を実行する。XML と Unity ログも別名を使う。上記 foreach のファイル名を `'v2','v2-repeat'` に変えて再生する。差は境界フレームのヒット順、区間の packet 番号と hex、または可視集合の採取点で表示する。

改訂版は Unity 6000.3.21f1 のプロジェクト参照 DLL を用いた Roslyn コンパイルで exit 0。手製の v2 入力では `v2 extension matched; total 9 boundary frames, 42 packets`。2 回目の同時退出で誤った順序を与えると `boundary-3 row 0` で exit 1 を確認した。この 42 通は C++ と手製入力での結果で、Unity v2 の実測数は再採取後に確定する。

**担当 03 への確認事項。** sanitizer 版を直接実行すると v1 と手製 v2 の照合結果は同じだが、既定の回復モードで stderr に UBSan の `invalid vptr` が出る。`docker run --rm -e UBSAN_OPTIONS=halt_on_error=1 -v seamless-cpp-build:/build -v 'P:\Temp\cstocpp-zone-records:/records:ro' seamless-cpp-dev:latest /build/zone-08/asan/zone/zone_visibility_replay /records/visibility/v1.json` は exit 1。最初の診断は `physx_scene.cpp:266:46` の PxPhysics 呼び出しで、OverlapBox の実行前に発生する。前節の CTest 26/26 は終了コードの集計であり、PhysX の sanitizer 診断ゼロは確認できていない。SDK と呼出側の RTTI・sanitizer ビルド条件を担当 03 で切り分けてほしい。

### Unity 実測 v2 の照合結果

Unity PlayMode が出力した `visibility/v2.json` と `visibility/v2-repeat.json` は各 11,345 バイトで、両ファイルの SHA-256 は `030F09B46B67981B0D2B44EF09EDF6EE2CE51FA29698BEF9A47D619990E28CC0`（2 回の採取が全バイト一致）。通常構成（`/build/zone-08`）と ASan/UBSan 構成（`/build/zone-08/asan`、`CMakeLists.txt` の `seamless_zone_physics` に対する `-fno-sanitize=vptr` 適用後の再ビルド）の双方で、CTest（`ZoneVisibility.*` / `GatewayPeer.*`）および `v1` / `v1-repeat` / `v2` / `v2-repeat` の再生を実行した。

```powershell
# 通常・ASan/UBSan 両構成のビルドと CTest（それぞれ -j2 で順次実行）
./server-cpp/tools/dev.ps1 cmake --build /build/zone-08 --target zone_visibility_test zone_visibility_replay zone_gateway_session_test -j2
./server-cpp/tools/dev.ps1 ctest --test-dir /build/zone-08 -R '^(ZoneVisibility|GatewayPeer)\.' --output-on-failure
./server-cpp/tools/dev.ps1 cmake --build /build/zone-08/asan --target zone_visibility_test zone_visibility_replay zone_gateway_session_test -j2
./server-cpp/tools/dev.ps1 ctest --test-dir /build/zone-08/asan -R '^(ZoneVisibility|GatewayPeer)\.' --output-on-failure

# 再生照合（通常構成 / ASan+UBSan 構成で各記録を実行）
foreach ($name in 'v1','v1-repeat','v2','v2-repeat') {
    docker run --rm -v seamless-cpp-build:/build -v 'P:\Temp\cstocpp-zone-records:/records:ro' seamless-cpp-dev:latest /build/zone-08/zone/zone_visibility_replay "/records/visibility/$name.json"
    docker run --rm -e UBSAN_OPTIONS=halt_on_error=1 -v seamless-cpp-build:/build -v 'P:\Temp\cstocpp-zone-records:/records:ro' seamless-cpp-dev:latest /build/zone-08/asan/zone/zone_visibility_replay "/records/visibility/$name.json"
}
```

| 記録 | 構成 | 境界フレーム | パケット・集合 | 最初の不一致 | 終了コード |
|---|---|---:|---|---:|---:|
| v1 / v1-repeat | 通常 / ASan+UBSan (`halt_on_error=1`) | 5/5 | 9/9（2 ordered channels） | なし | 0 |
| v2 / v2-repeat | 通常 / ASan+UBSan (`halt_on_error=1`) | 9/9 | 42/42（基本 9 + 13 区間 32 + channel 2 snapshot 1）・可視集合 5 時点 | なし | 0 |

- CTest は通常構成で `100% tests passed, 0 tests failed out of 26`（0.16 秒）、ASan/UBSan 構成で `100% tests passed, 0 tests failed out of 26`（1.33 秒）。
- `v2` / `v2-repeat` の出力は通常・ASan/UBSan（`UBSAN_OPTIONS=halt_on_error=1`）とも `v2 extension matched; total 9 boundary frames, 42 packets`、exit 0、C++ 実装側の修正は不要だった。
- 2 session・3 collider の境界交差順と退出同時処理（`boundary-0`〜`boundary-3`）、2 viewer の interest 登録と距離 100 m 退出（`viewer-join`〜`viewer-exit`）、`DotnetRuntime::unity_mono` による NPC 削除スロット再利用順（`730011, 730014, 730013`）、`NpcDirector.LateUpdate` の channel 2 Sequenced snapshot、`GhostEntitySystem.SweepTimedOutGhosts` の期限切れ順と残存確認、`StarterTownZoneRouter` の West→East→South 遷移と cancel のすべてで Unity 実測の wire バイト列・集合と完全一致した。
- 担当 03 の `-fno-sanitize=vptr` 対応により、`zone-08/asan` でも `UBSAN_OPTIONS=halt_on_error=1` で全 4 記録がエラーなし・exit 0 で完了することを確認済み（Addressables 非同期生成、実シーンの PlayerLoop 実行順、4 サーバー間引継ぎは本 fixture の範囲外）。

- 担当11の /metrics 用に InterestGrid::visible_count(session) を追加した。未登録・退出済みは 0、既存 viewer は current の件数を返す。設定受信前の所有者も 1 件と数える。通常の ZoneVisibility は 18/18。実記録 v1 は境界5フレーム・9パケット、v2 は境界9フレーム・42パケットが一致した。

### 転送された ghost の prefab 解決（独立レビュー 32・33）

GhostEntitySystem.cs:153–158,185–216 と同じく、管理 primitive も実体の座標と速度ゼロで送信する。受信時は :369–378 と同じ地点で、受理した新規 stream の prefab を pack から解決する。見つからなければ stream を retire し、entity / 興味集合に追加しない。同じ世代の再送は型を変えても失効済みで、新しい世代は再び生成できる。GhostPresentation の任意の可用性関数を省略した既存部品試験の動作は維持した。変更前後の ZoneVisibility / AdminRuntime は 29/29。v6 DebugScene の実 host と C# LiteNetLib 間で、未登録キー→同一世代の既知キー→新世代の既知キーを送り、独立した有効な ghost の到着を基準に前二者で Spawn がなく、新世代で同じ ID の Spawn が届くことを確認した（NativeZoneCombatTests 1/1、13秒）。
