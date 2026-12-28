# 管理 world の移植記録

AdminBuiltinObjectFactory.cs:1–27 と AdminRuntimeTests を admin_objects.cpp / admin_world_test.cpp に移植。AdminWorldRuntime.cs の OnCommand、編集、snapshot、load、save、tuning は admin_world.cpp、物理・interest・entity registry との接続は main.cpp。AdminContracts.cs 由来の DTO と document validator は gameshared、AdminPackets.cs の型は netpacket を使用する。旧 pack 読み込みと新しい管理カタログの形式は WORLD_PACK.md 参照。

通常ビルドで AdminRuntime 6/6（0.02秒）。元の5ケースに加え、同一要求の nonce だけを更新した再生、内容違いの拒否、stale revision、2番目の placement の staging が失敗した時の元の object と revision の維持を調べた。

## 管理成果物 E2E の入力と差分

AdminUnityArtifactTests.cs の元の36–49行は Zone_Default の登録と join、60行は example-cube の存在、66–71行は zone-local transform の更新を要求する。AdminWorldBuildTests.cs:40–41 は enemy01 → Entity/Enemy01、:68–74 は DebugScene の scene pair を示す。admin_artifact_world.json は Zone_Default に persistent な example-cube を1個置いた試験 fixture。実世界の初期設定は Gateway の build queue が供給する。Enemy01 は Unity が新規に書き出した admin-catalog.json を使う。

未変更の E2E は登録後の join で失敗した。TestCluster の今回の handoff secret と lease 資格情報を他プロセスから復元できないため、成果物の ProcessStartInfo に同じ値と有効な outbox 容量、試験固有の作成済み root、Gateway 成果物と同じ skills.json を渡した。Unity の同じ環境変数の消費元は GatewayConnector.cs:192–193,1356–1358,3162–3165、ZoneOutboxAdmissionCoordinator.cs:9–11、ZoneOutboxStorageLocator.cs:11。managed/native 共通の admission の設定で、実行ごとに異なる lease secret を受け取る。従来の Unity 成果物でも remote admission が同様に拒否された可能性があるが、旧 Unity 成果物での再現は未実行。assert の条件と管理操作の検証内容は保持し、初回 join と遅れて参加する observer の join が失敗したときの理由を表示する。

実 C# Gateway＋C++ seamless-zone の AdminUnityArtifactTests は1/1成功（21.8348秒）。実 C++ Gateway＋C++ seamless-zone の独立試験 NativeAdminWorldTests は1/1成功（11.1218秒）。後者は実 Auth、ZoneManager、Progress、Redis、PostgreSQL と2つのネイティブ実行ファイルを使用し、GetSnapshot → Sphere生成→revision増加→古いrevisionの削除拒否→正しいrevisionで削除→次のsnapshotからの消失を検証した。拡張版は新しい WorldId で永続 placement を保存し、Gateway の SaveId による再読込後に scale (2,3,4) が復元されることも確認した（作業ディレクトリを成果物と別にした実行で 1/1、10.7390 秒）。ログは /build/zone-host/admin-managed.log と admin-cpp-admin-control.log。

## SOURCE_MAP 担当 10 の対応と検証範囲

|移植元|C++ の対応|実行で確認した範囲|
|---|---|---|
|AdminWorldRuntime.cs:1–162|admin_world.hpp の状態、main.cpp の configure、scene binding、起動時の load_world|実 DebugScene_PP の pack と埋め込み world から起動し、Gateway 経由で入場|
|:163–351|admin_world.cpp の apply_admin_request、cache、snapshot、更新・削除・保存・読込|編集、古い revision の拒否、nonce の再送、削除を試験。保存の応答を再読込して placement、座標、scene binding、revision を照合|
|:352–521|admin_world.cpp の SpawnNpc・Observe、main.cpp の stage / activate / release|管理 E2E は通常の生成経路を検証。非同期 prefab 準備中の他の mutation の拒否、snapshot の許可、12 秒の timeout、遅れて準備が完了しても entity が生まれないことを単体試験で照合。実 Unity Addressables の完了時刻は未照合|
|:522–609|main.cpp の tune と admin_world.cpp の snapshot|既定の tuning と Entity スコープを保存対象から除く条件を移植。既存個体、管理スポナーの子、直召喚された個体に Type / Entity / Spawner の該当する tuning を適用。実 Gateway E2E で敵調整を確認。全スコープの組合せを Unity の同一フレームで実測する比較は未実行|
|:610–806|admin_world.cpp の load_world、apply と admin_objects.cpp の検証|AdminWorldAtomicityTests.cs の未知プレハブ、存在しない enemy definition の 2 入力。revision 27 と既存 placement を維持。stage の途中で失敗した場合に未公開オブジェクトだけを解放する試験も実行|
|:807–949|admin_world.cpp の DTO 変換、snapshot_binding、admin_objects.cpp の検証|保存時の WorldId、保存時刻、placement、scene binding とロード後の再構成を検証|
|:950–1002|admin_world.cpp の結果キャッシュ、応答構築|要求 ID 競合、nonce を変えた再送を確認。Unity の非同期生成待ちでの peer 切断は未照合|
|AdminContracts.cs:1–306、AdminPackets.cs:1–69|共有 gameshared の DTO・検証、netpacket の生成パケット|C# Gateway とネイティブ Zone の同じ E2E で encode/decode。全 DTO の全フィールドについて独立した wire 照合はしていない|
|AdminBuiltinObjectFactory.cs:1–27|admin_objects.cpp の create_admin_object|Cube、Sphere、Cylinder の transform と未知キーの拒否|

Zone の SaveWorld は検証済み文書を応答に返す。ディスクに保存する主体は Gateway の world store。Zone の LoadWorld は対象ゾーンの配置を先に用意し、全件の準備ができた時点で公開する。管理済みオブジェクトを削除してから保存応答を再読込した試験では、文書 revision 26 がロード後に 27 となり、保存前と同じ座標と scene binding が復元された。

追加の通常試験は ctest --test-dir /build/zone-host/normal -R AdminRuntime --output-on-failure。末尾は 100% tests passed, 0 tests failed out of 7（0.02 秒）。

## 管理操作の追加照合

* AdminWorldBuildTests.cs:33–44 が検査する敵定義の一意性、件数、enemy01 の prefab、範囲外のキーを、実 admin-debug-pp-v2-a に対して検証した。:65–79 の DebugScene / DebugScene_PP の正しい組も照合した。元のテストの bootstrap stripping、Windows 向け build queue とパス検証は Editor / Gateway の責務で、Zone の実行経路を持たない。
* AdminRuntime の通常試験は実 pack と Unity 記録を使い 11/11（0.03 秒、warnings 0）。Npc の準備完了を所有スレッドで処理する。12 秒より前・ちょうど 12 秒・遅着の境界、待機中の MutationInFlight と snapshot、失敗結果の replay、次の要求での成功を検査した。Unity は Addressables の GameObject を遅着時に Release する。C++ は worker が pack 内の不変の定義を読み、所有スレッドが受理するまで entity を作らない。
* 同じ object ID の置き換えでは Dictionary 内の位置を維持し、削除では枠を解放する。直召喚 NPC の初期姿勢・scale・prefab と health を遅れて参加した viewer に渡し、移動後は現在の座標で interest を計算する。戦闘で消失した個体の handle を消し、後日同じ entity ID を再利用した別個体を旧管理オブジェクトの削除で解放しない。
* C# Gateway と非同期準備を含む最新 C++ Zone で元の AdminUnityArtifactTests が 1/1（18.2445 秒）。Gameplay 中継を修正した C++ Gateway /build/gw-relay/shared/seamless-gateway でも同じ E2E が 1/1（7.5581 秒）。native と managed の両方で持続配置・直召喚の保存対象区分、revision、build job、削除後の LoadWorld、遅延 observer の scale までを検証した。SEAMLESS_ADMIN_SERVER_ARTIFACT を外した同じテストは Skipped 1, Failed 0。ログは /build/zone-host/admin-final-managed.log と admin-final-native.log。
* JSON は受け手の DTO と各フィールドで照合した。Unity JsonUtility と Boost.JSON が出力する浮動小数点の文字列表記やエスケープまでのバイト列一致は未照合。


## 再実行

以下は開発コンテナ内でのコマンド。/src は checkout の読み取り専用マウント、/build は seamless-cpp-build ボリューム、/fixture は /src/server-cpp/zone/tests。Testcontainers にはホストの Docker socket と TESTCONTAINERS_HOST_OVERRIDE=host.docker.internal を渡す。

```sh
cmake --build /build/zone-host/normal --target seamless-zone zone_admin_test -j2
ZONE_ADMIN_TEST_PACK=/world ctest --test-dir /build/zone-host/normal -R AdminRuntime --output-on-failure
export SEAMLESS_ADMIN_SERVER_ARTIFACT=/build/zone-host/admin-artifact/seamless-zone
export SEAMLESS_ADMIN_ARTIFACT_RESULTS=/build/zone-host/admin-results
export ZONE_WORLD_PACK=/world
dotnet test /src/backend/gateway/E2ETests/E2ETests.csproj --no-restore --artifacts-path /build/zone-host/ref -m:1 --filter FullyQualifiedName~AdminUnityArtifactTests
export SEAMLESS_E2E_GATEWAY_EXE=/build/gw-relay/shared/seamless-gateway
dotnet test /src/backend/gateway/E2ETests/E2ETests.csproj --no-build --artifacts-path /build/zone-host/ref -m:1 --filter FullyQualifiedName~AdminUnityArtifactTests
dotnet test /src/backend/gateway/E2ETests/E2ETests.csproj --no-restore --artifacts-path /build/zone-host/ref -m:1 -p:CustomAfterMicrosoftCommonTargets=/fixture/admin_world_reference.targets --filter FullyQualifiedName~NativeAdminWorldTests
```

上記の /world は admin-debug-pp-v2-a を読み取り専用でマウントする。Zone の通常ビルドを SEAMLESS_ADMIN_SERVER_ARTIFACT のパスにコピーし、その隣の StreamingAssets/AdminWorld/world.json に admin_artifact_world.json を配置する。Gateway の隣には skills.json、items.json、quests.json を配置する。

実 DB Switch / Takeover は同じ開発コンテナで /world を StarterTown の v2-a に切り替える。SYS_PTRACE を付け、C# Gateway を選ぶため SEAMLESS_E2E_GATEWAY_EXE は解除する。gdb のブレークポイントに必要なデバッグ情報がある Zone を使用する。

```sh
export SEAMLESS_TEST_ZONE_BINARY=/build/zone-host/normal/zone/seamless-zone
dotnet test /src/backend/gateway/E2ETests/E2ETests.csproj --no-restore --artifacts-path /build/zone-host/ref -m:1 -p:CustomAfterMicrosoftCommonTargets=/fixture/host_recovery_reference.targets --filter FullyQualifiedName~NativeSwitchRecoveryTests
```


### 照合の限界と責務

* 実装・実行照合済み。AdminContracts.cs:6–107 の Zone が扱う enum、配置、調整、文書と AdminPackets.cs:16–28,40–69 のコマンド、応答、オブジェクト状態は、生成済みの型を介して実 Gateway との往復を確認した。:108–205 の build queue・管理者権限・保存版の所有者は Gateway。Zone 側では検証済み snapshot と scene binding を渡す。
* 実装済み・個別未照合。AdminContracts.cs:206–306 の共有検証のうち、Zone で使う要求サイズ・文書スキーマや重複は gameshared の関数を呼ぶ。payload の境界をすべてネイティブ host を立ち上げて再試験する比較、全タイプ・全スコープの調整を同一 Unity シーンと同時刻で比べる比較は未実施。
* 元 C# で未使用の関数。AdminWorldRuntime.cs:774–789 の TryReadWorld は宣言以外に呼び出し箇所がない。C++ の起動時読込は実際に使われる LoadStartupWorld (:610–628) に合わせた。TryReadWorld の別 API と上限を起動時読込に加える実装はない。
* Unity 固有。GameObject、Addressables と Editor のシーン生成・ビルド・bootstrap stripping はネイティブ処理に含めず、Unity exporter が出す world pack と optional admin-catalog.json を使う。既存 Engine prefab を失敗時に解放する代わりに、失敗した準備からゲーム内 entity を作らない。物理や interest への登録は所有スレッドが行う。

### Unity の保存文書と Collider の寿命

PlayMode の ZoneAdminWorldRecordingTests.RecordWorldLoadEditAndColliderLifetime は 1/1 成功した。入力ファイルから本物の AdminWorldRuntime.LoadStartupWorld を通し、persistent cube を x=3 から 8 へ置換し、削除・翌フレーム・保存文書からの復元を観測した。unity.json を tests/admin_world_unity.json として保存した（SHA-256 60824682F258E314E88F45AE5741D41256B40F6B400A3F4B5CEA713F56BE36FD）。

|Physics.RaycastAll の位置|Unity の衝突距離（明示的な SyncTransforms の前後で同値）|
|---|---|
|startup|2|
|replace|2, 7|
|next-frame|7|
|delete|7|
|next-frame-after-delete|ヒットなし|
|restore|7|

Unity の NetworkEntitySpawner.Release は PlayMode では Object.Destroy を使う。管理オブジェクトの一覧と interest からの退出はすぐに行い、ネイティブの primitive collider はフレームの最後で解放する。再利用されるネットワーク entity ID とは別に配置の handle を shape ID の入力とし、同じフレームに新旧形状を登録できる。C++ の実 PhysX scene で表の 6 点を照合する。観測が確定するのは編集直後と翌フレームの境界までで、Unity PlayerLoop 内の Destroy の内部サブフェーズは計測していない。

StartupEditAndSaveMatchRecordedUnityDocument は、同じ初期配置をファイルから読み、実コマンドによる編集・保存の応答を Unity 側の DTO 全体と照合する。保存時刻には記録した時刻を渡す。Unity の記録は TryApplyDocument を直接呼んだため revision は 26。実コマンド ExecuteUpsert は revision を 1 増やすため、C++ の応答では Revision と SourceRevision に 27 を期待する。他の文書フィールドは Unity の記録値を使う。

配備では、初期 world を実行ファイルの隣の StreamingAssets/AdminWorld/world.json に置く。Linux では /proc/self/exe から基準ディレクトリを得るため、サービスの WorkingDirectory を変えても同じ world が見つかる。明示した -adminWorld パスを優先する。pack は読み取り専用、Gateway の world store と Zone outbox はそれぞれ独立した書き込み可能な場所へマウントする。

## 通信層の差し替え後の最終試験

共有ツリーに配置された新しい LNL を読み取り専用で作業用コピーへ取り込み、通常・ASan/UBSan のそれぞれで次を実行した。範囲は担当 10 と、同じ host で接続する Gateway 受付、可視性、退役、回復、戦闘の回帰試験。ZONE_ADMIN_TEST_PACK は実 DebugScene_PP の pack、/records は Unity で採取した記録。

```sh
cmake --build "$b" -j2 --target seamless-zone zone_admin_test zone_host_test zone_gateway_session_test zone_visibility_test zone_visibility_replay zone_progress_lifecycle_test enemy_combat_test combat_order_test enemy_graph_test behavior_replay
ZONE_ADMIN_TEST_PACK=/world UBSAN_OPTIONS=halt_on_error=1 ctest --test-dir "$b" -R 'AdminRuntime|^(GatewayPeer|GatewayAdmission|ZoneVisibility|ZoneHost|LegacyRetirement|ColdRecovery|ZoneEnemyCombat)[.]' --output-on-failure -j1
"$b/zone/zone_visibility_replay" /records/visibility/v1.json
"$b/zone/zone_visibility_replay" /records/visibility/v2.json
```

|構成|CTest の末尾|再生 v1 / v2|
|---|---|---|
|通常|100% tests passed, 0 tests failed out of 101（2.65 秒）|5 frames / 9 packets、9 frames / 42 packets|
|ASan/UBSan Debug|100% tests passed, 0 tests failed out of 101（6.85 秒）|同じ frame 数、packet 数で一致|

担当 10 のコンパイル警告は 0。依存先には通常 3 件、Debug 2 件の警告がある。transfer_control.cpp:444 の NetPeer の値コピー、outbox_recovery_transport.cpp:340 の now のシャドーイングは両構成で発生した。通常構成ではさらに transfer_control.cpp:258–260 の std::optional<NetPeer> の移動時に GCC が maybe-uninitialized を報告した。両構成のログは /build/zone-host/final-{normal,asan}-{build,tests}.log。

同じ通常構成の seamless-zone で、元の AdminUnityArtifactTests は C# Gateway で 1/1（18.5406 秒）、中継修正後の C++ Gateway で 1/1（7.6115 秒）。成果物未設定では 1 件スキップ、失敗 0。独立した NativeAdminWorldTests は両端が C++ で 1/1（11.0065 秒）。実 PostgreSQL と SIGKILL を使った NativeSwitchRecoveryTests は Switch と Takeover の 2/2（1.9530 分）。移動先が Active の条件で、両方とも RecordedSwitchHistorical を受信し、Confirmed と報酬の重複がないことを確認した。詳細は HOST_RECORD.md。

凍結解除時の全体 E2E 用 Gateway /build/e2e-bin5/seamless-gateway は /build/verify-all/seamless-gateway と SHA-256 が一致（49b0e9046456f8f683d0ea37c3106a926e2d20603fe91878f1dac8c7dcefd70e）。この Gateway と同じ移行後の LNL でビルドした Zone で、上記の NativeAdminWorldTests 用コマンドの SEAMLESS_E2E_GATEWAY_EXE を /build/e2e-bin5/seamless-gateway、--filter を "FullyQualifiedName~NativeAdminWorldTests|FullyQualifiedName~AdminUnityArtifactTests" にして再実行した。末尾は Test Run Successful、Total tests: 2、Passed: 2、16.6944 Seconds。ログは /build/zone-host/admin-migrated-gateway.log。

管理 NPC の root scale を絶対値として register_prefab に渡し、子の局所姿勢・回転・scale を順に合成して collider の寸法と位置を構成する。movement capsule の lossy_scale にも同じ値を渡す。既存の 5 引数 API は従来の行列を使用する。実 PhysX の子 Box に対する ray の内外・高さを含め WorldScene 11/11 が通った。AdminWorldRuntime.cs:403–422,493–502 に合わせ、配置登録時に forceSend の movement を発行する。viewer がいない場合も entity の sequence は進む。
