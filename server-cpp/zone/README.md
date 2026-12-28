# Zone の共有契約と物理クエリ

ゲーム側のターゲットに `seamless_zone_contracts` をリンクし、実シーンを組み立てる場所で `seamless_zone_physics` をリンクする。公開ヘッダは `<seamless/zone/...>`。単一のゲームスレッドが registry と scene を所有する。

|ヘッダ|使い方|
|---|---|
|types.hpp / math.hpp|位置は m、+Y が上、+Z が前。回転は xyzw、角度は度、三角関数の入力は rad。行列配列は column-major。float 演算の縮約を CMake の interface で無効化する。|
|world_origin.hpp / world_frame.hpp|起動時は対象シーンの root だけを translate_scene_roots に渡す。全 root の有限範囲を検証してから反映する。world_frame は gameshared の ZoneCoordinateFrame に変換を委ねる。両原点が巨大な転送には translate_frame を直接使用する。ホストが baked NavMesh と非ゼロ原点の組み合わせを拒否する。|
|entity_registry.hpp|configure_zone → allocate → find → release。register_entity は先着を維持し、reassign は同じ状態・世代を移す。非同期処理には ID と generation の値を渡す。handoff 元は release(id,false)。|
|frame_time.hpp|ZoneClock を参照で注入する。ManualClock の advance_frame、advance_fixed、set_utc_ticks を別々に呼ぶ。Fixed 中は snapshot(true)、Update/Late は snapshot(false)。UTC は .NET の 100 ns ticks。|
|random.hpp|Random を注入し、試験では SeededRandom(seed) または固定値を返す実装を使う。整数 Range は通常左閉右開、逆順なら元の第1引数を含む。float は両端を含み、inside_unit_circle は正方形からの棄却法で面積一様。|
|physics_queries.hpp / physx_scene.hpp|04 は PhysicsQueries を受け取り、カプセルの両端に球中心を渡す。QueryFilter.ignore は自身の ShapeId ひとつ。方向は正規化して渡す。モデルの位置補正、skin、contact offset は sweep 距離に加えない。|

NetworkEntityManager.RemoveEntity は符号付き int を算術右シフトして発行ゾーンと照合する。上位バイト 128–255 の ID は負になり、自ゾーンでも再利用されない。0 は発行可能。設計の「自ゾーン産まれを回収」にはこの例外がある。

## シーンと同期

PhysxScene::add は box（半寸法）、sphere、capsule（円筒部半長と軸番号）、convex/triangle mesh、heightfield を登録する。頂点には非均一・負の scale を一度掛ける。shear を持つ mesh は呼出側で頂点へ焼き、登録 scale を 1 にする。set_enabled、remove は即時。stage_pose は予約し、sync_transforms または fixed_boundary でまとめて反映する。05 の生成タイミング、08 の境界更新もこの同期順に合わせる。

|入口|返り値と担当側の扱い|
|---|---|
|ray|最短の有効ヒット。プリミティブと凸形状の内部を除く。三角形裏面は既定で除外。|
|overlaps|カプセル重なりの有無。両端一致は球。|
|sweep|最短の有効ヒット。開始重なりの SDK 候補は penetration の深さで選別する。|
|sphere_hits|出力 span に入った件数。06 が候補を距離で並べ、owner・敵味方・寿命を判定する。飽和した集合は全件を意味しない。|
|oriented_box_overlaps|半寸法と xyzw で指定した箱に入る ShapeId。08 はバッファ満杯なら必要に応じ再実行し、entity/session 単位の重複を呼出側で除く。|

Hit は shape、点、法線、距離、面番号。三角 mesh は cooking の remap を使い元の三角番号を返す。面なしは UINT32_MAX。trigger と layer は shape ごとに評価する。等距離の候補は SDK 探索順。mesh recipe は cleaning、welding、距離許容値、BVH33/34、build strategy。heightfield は高さを [z,x] で受け、SDK の row=X、column=Z に格納する。高さは round(h*32766)、高さ倍率は size.y/32766。TerrainCollider の Hit.face は UINT32_MAX、SDK の三角番号は Hit.sdk_face で参照する。穴と対角線フラグはセルごとに [z,x]。

## ビルドと試験

PowerShell でリポジトリのルートから実行する。world_frame を使わない構成ではモジュールを common;zone に限定できる。

```powershell
./server-cpp/tools/dev.ps1 --build-image
$modules='-DSEAMLESS_ONLY_MODULES=common;lnl;netpacket;gameshared;zone'
$cases='EntityRegistry|WorldOrigin|WorldFrame|FrameTime|UnityMath|RandomSource|PhysicsQueries|ZoneQueryReplay'
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/zone-physics -G Ninja $modules
./server-cpp/tools/dev.ps1 cmake --build /build/zone-physics --target seamless_common_tests zone_contracts_test zone_physics_test zone_query_replay
./server-cpp/tools/dev.ps1 ctest --test-dir /build/zone-physics -R $cases --output-on-failure
./server-cpp/tools/dev.ps1 /build/zone-physics/common/seamless_common_tests
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/zone-physics/asan -G Ninja $modules -DSEAMLESS_SANITIZE=ON -DCMAKE_BUILD_TYPE=Debug
./server-cpp/tools/dev.ps1 cmake --build /build/zone-physics/asan --target zone_contracts_test zone_physics_test zone_query_replay
./server-cpp/tools/dev.ps1 ctest --test-dir /build/zone-physics/asan -R $cases --output-on-failure
./server-cpp/tools/dev.ps1 dotnet run --project /build/zone-ref
./server-cpp/tools/dev.ps1 /build/zone-physics/zone/zone_query_replay server-cpp/zone/tests/wall_recording.json
```

移動・戦闘の単体試験は PhysicsQueries を差し替えて hit とその順番を固定する。物理自体の試験は PhysxScene に手製ジオメトリを登録し、解析解を許容誤差付きで比較する。C# 参照値は UnityCsReference 6000.3.21f1 の Runtime/Export/Math にある Vector3・Quaternion・Mathf の managed 式を .NET で評価し、float のビット列を contracts_test.cpp に保存した。参照コンソールはこのマシンの名前付きボリューム /build/zone-ref に置く。

## 記録の再生

query_replay の入力は JSON。実例は tests/wall_recording.json。shapes は初期形状配列、queries は実行順の配列。shape に id、center と任意の rotation、scale、enabled、layer、trigger を置く。kind は box（half）、sphere（radius）、capsule（radius, segment_half, axis）、mesh/convex（vertices, triangles）、heightfield（resolution,size,heights,holes,diagonals）。mesh の任意の recipe は clean, weld, fast_midphase, favor_simulation, weld_tolerance を持つ。

各 query に frame, tick, kind, mask, expected を置く。記録側では dt、entity、prefab、pack digest、入力・seed も残す。動く形状には任意の poses 配列（shape, position, rotation）と sync を使う。ベクトルは xyz の配列。ignore と triggers は任意。

|kind|入力|expected|
|---|---|---|
|ray|origin, dir, length|hit または null|
|sweep|a, b, radius, dir, length|hit または null|
|overlap|a, b, radius|bool|
|sphere|origin, radius, dir, length, capacity|hit 配列|
|box|center, half, rotation, capacity|shape ID 配列|

hit の shape と face は完全一致、distance・point・normal は query の tolerance で比較する。複数件は順不同で重複数も比較する。最初の不一致で frame/tick と query を表示して終了コード 1、形式不正は 2。ワールドの実 pack を記録の shapes に対応付けるにはMOVEMENT_RECORD.md の採番契約を使う。pack 全体の対応表は pack_shape_ids、動的形状は runtime_shape_id で生成する。

## Unity での確認待ち

- SDK の版差、ray の表面開始、凸/凹の内側、初期接触と貫通の境界、等距離、稜線上の法線、飽和時の候補選択。
- mesh の weld tolerance・凸包・cook 後 face 対応、負 scale の winding、shear、穴・セル対角線の一般ケース、シーンの同期タイミング。
- native 実装を呼ぶ Euler と逆変換、LookRotation、FromToRotation、Inverse、Lerp、RotateTowards 内の Slerp。退化軸、180 度、同方向、外挿、CPU の浮動小数モードを含む。乱数分布と時刻は独立に注入可能であり、Unity の値列・PlayerLoop 順は担当12の記録待ち。
- arm64 の ABI・実行は未確認。ネイティブ Linux arm64 で同じ Dockerfile を別タグで build し、SDK のライブラリとテスト ELF のアーキテクチャ、上の通常・sanitizer・記録再生を確認する。上流の arm64 CPU preset は linux-aarch64-gcc-cpu-only。

## 担当01・03の検証記録（2026-11-22、Linux x86_64）

上のコマンドをこの作業ツリーで実行した。通常ビルドと ASan/UBSan の両方で担当01・03のターゲットのビルドログ中に `warning:` は0件。sanitizer の対象は g++ 14 でビルドしたアダプター・テスト・依存モジュール。SDK は両方で同じ release 静的ライブラリを使った。

|コマンド（dev.ps1 のコンテナ内引数）|出力末尾|
|---|---|
|cmake --build /build/zone-physics --target zone_contracts_test zone_physics_test zone_query_replay -j 4|[35/35] Linking CXX executable zone/zone_query_replay|
|ctest --test-dir /build/zone-physics -R $cases --output-on-failure|100% tests passed, 0 tests failed out of 21（0.05秒）|
|cmake --build /build/zone-physics/asan --target zone_contracts_test zone_physics_test zone_query_replay -j 4|[22/22] Linking CXX executable zone/zone_query_replay|
|ctest --test-dir /build/zone-physics/asan -R $cases --output-on-failure|100% tests passed, 0 tests failed out of 21（0.39秒）|
|/build/zone-physics/common/seamless_common_tests|[ PASSED ] 16 tests|
|/build/zone-physics/zone/zone_query_replay server-cpp/zone/tests/wall_recording.json|5 queries matched|
|/build/zone-physics/zone/zone_query_replay /build/zone-physics/bad-recording.json|距離だけを1.5から1.4に変えた入力で mismatch frame 1 tick 0、終了コード1|

SDK は Ubuntu 24.04 / clang 18 の独立 stage で CPU 静的ライブラリをビルドし、既存の g++ 14 環境へ /opt/physx をコピーした。commit、取得 URL、SHA-256 と配布条件は ../third_party_notices/PhysX-NOTICE.md と PhysX-LICENSE.md に記録した。別タグで動作確認後に既定タグを再作成した。

```powershell
docker build -t seamless-cpp-dev:physx-wip -f "$env:TEMP/seamless-zone-physx-wip.Dockerfile" server-cpp/docker
./server-cpp/tools/dev.ps1 --build-image
docker image inspect seamless-cpp-dev:latest --format '{{.Size}}'
```

最後の WIP イメージビルドは約51秒（ログファイルの生成から最終書込みまで）、うち SDK ビルド stage の RUN は45.6秒。既定タグの作成は同一 stage のキャッシュを再利用した。docker image inspect の Size は 590,164,940 → 595,003,941 バイト、増分 4,839,001 バイト。公式タグを GitHub refs API で照合し、codeload のダウンロード済みバイト列から SHA-256 を計算した。初回のイメージ検証は x86_64。StarterTown の移動記録による照合は下記「TerrainCollider と移動記録」に記載。

## world pack を物理シーンへ登録する

担当04の movement_replay 段階③、05の生成、06の命中判定、08の境界集合は `seamless_world_scene` をリンクし、`<seamless/zone/world_scene.hpp>` を使う。1つの PhysxScene が1つのシーン GUID を受け持つ。load_pack の結果は別シーンの構築にも再利用できる。

```cpp
auto pack = load_pack(directory);
PhysxScene scene;
auto world = build_scene(pack, scene, guid);
if (!world) throw std::runtime_error(world.error);
auto player = register_prefab(pack, scene, "Entity/Player", entity_id, spawn_pose);
if (!player) throw std::runtime_error(player.error);
if (!move_prefab(scene, player, next_pose)) throw std::runtime_error("invalid player pose");
scene.sync_transforms();
remove_prefab(scene, player);
```

- **04・08**　`world.ids` は prefab を含む pack 全体で担当04の `pack_shape_ids` が決めた対応表。`registered` は指定シーンに登録した ID と状態、`skipped` は対象外のシーン、生成前の prefab、Collider がないノードを示す。全シーンを同じ物理空間に重ねない。複数シーン収録時は GUID が必須。ID の衝突や登録失敗では、この呼出しで追加した actor を取り消して `error` に対象 ID と理由を返す。04の記録にある digest・表の照合は replay 側が行う。
- **05・06**　`register_prefab` は prefab の root と子の Collider を列挙し、`entity/<十進ID>/<pack内のshape.id>` に担当04の runtime_shape_id を適用する。プレイヤー・敵のカプセルは prefab の radius、height、direction と center から生成する。spawn と move の pose はエンティティの root の pose。子のオフセットと向きを保持する。無効な Collider と非アクティブ階層の Collider も ID を持ち、scene query の対象から外れる。trigger は query filter に従う。Collider のない prefab は登録0件で成功する。
- **06の矢**　Entity/Arrow の prefab に Collider はない。矢の生成で常設形状は増えない。ProjectileMovement.cs の `HitProbeRadiusMeters = 0.25f` に従い、06 が毎回の移動で `sphere_hits` を呼び、候補を距離順に処理する。
- **座標と cooking**　loader が origin を適用した行優先 local-to-world matrix をそのまま使う。形状中心はこの行列で変換し、プリミティブの向きは親子の quaternion の積、寸法は行列の列長から求める。mesh は線形部を剛体回転と対称な伸縮に分解して shear を含めて適用する。頂点・三角形・凸指定・cooking recipe が同じ mesh はシーン内で cook を共有する。負 determinant の三角 mesh は SDK の符号付き scale とその裏面規則を使用する。凸 mesh は同じ hull の座標系へ ray・対称な query 体を鏡映し、結果を戻す。これにより正負のインスタンス間でも cook は1回。統計 `meshes_cooked` はその呼出しによる新規 cook 数。Unity での負 scale の裏面挙動は記録待ち。
- **地形**　穴マスクは下位 bit から展開する。両対角線の中点高さと chunk 6 の参照高を比較し、より近い方をセルごとに採用する。同差では tessFlag=0 を選ぶ。正向きの直交軸は SDK heightfield、鏡映・shear は同じセル・穴から作った三角形へ行列を適用する。

### ビルドと実 pack の点検

リポジトリルートの PowerShell で実行する。

```powershell
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/zone-physics/bridge -G Ninja '-DSEAMLESS_ONLY_MODULES=common;zone'
./server-cpp/tools/dev.ps1 cmake --build /build/zone-physics/bridge --target zone_scene_inspect zone_scene_test zone_physics_test zone_world_pack_tests -j4
./server-cpp/tools/dev.ps1 ctest --test-dir /build/zone-physics/bridge -R 'WorldPack|WorldScene|PhysicsQueries' --output-on-failure
```

実データは `manifest.json` のあるディレクトリを指定する。次は版名が `v1-a` の例。dev.ps1 と同じイメージ・ビルドボリュームに、pack 専用の読み取り専用マウントを加える。

```powershell
$repo = (Resolve-Path .).Path
$packDir = (Resolve-Path 'P:\Temp\cstocpp-zone-pack\v1-a').Path
docker run --rm -v "${repo}:/src:ro" -v seamless-cpp-build:/build -v "${packDir}:/pack:ro" -w /src seamless-cpp-dev:latest /build/zone-physics/bridge/zone/zone_scene_inspect /pack --list --prefabs
```

既定では各シーンの種別件数、SDK の AABB、範囲内3点を上から調べたヒットを表示する。`--scene GUID` はシーンを限定し、`--point X Y Z` は local 座標の検査点を指定する（複数可）。`--list` で静的な登録・除外理由、`--prefabs` で prefab ごとの試験生成結果を表示する。prefab は個別の空シーンで生成し、実ワールドの ray に混入しない。失敗は標準エラーと終了コード1で返す。

### 橋渡しの検証記録（2026-11-23、Linux x86_64）

上記の通常構成で 35/35 件合格（1.91秒）。ASan/UBSan は次の別ディレクトリで同じ対象を実行した。

```powershell
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/zone-physics/bridge-asan -G Ninja '-DSEAMLESS_ONLY_MODULES=common;zone' -DSEAMLESS_SANITIZE=ON -DCMAKE_BUILD_TYPE=Debug
./server-cpp/tools/dev.ps1 cmake --build /build/zone-physics/bridge-asan --target zone_scene_inspect zone_scene_test zone_physics_test zone_world_pack_tests -j4
./server-cpp/tools/dev.ps1 ctest --test-dir /build/zone-physics/bridge-asan -R 'WorldPack|WorldScene|PhysicsQueries' --output-on-failure
```

通常・sanitizer の最終ビルドで警告0件。両方のテスト出力末尾は `100% tests passed, 0 tests failed out of 35`（sanitizer は2.84秒）。内訳は loader 15、基礎クエリ10、橋渡し10。担当02の C# fixture は scene に静的形状を持たないため、検査出力は `registered=0 mesh_cooks=0`、`skipped shape prefab template`、`down 1,10,3 miss`。正の ray/sweep、鏡映凸での全クエリ、terrain 両対角線と穴、子形状の移動・削除は手製データで検査した。

実データの出力先を Docker から /pack:ro にマウントして確認した時点で manifest.json は0件。実4シーンの件数・境界・ray・Unity との一致は未確認。

### 担当 07・11 から 05・06 に渡す候補 ID の順序

両一覧の所有者は担当 07 の GatewayConnector。担当 11 は受け取った順序を保持して span を渡す。攻撃可能プレイヤーは GatewayConnector.cs:361,444,3837–3860 に従い、session 辞書の値から prewarm を除き、その後に ghost 辞書から PlayerPrefabKey のキーを加える。NPC は同 :436,3826–3831 の NPC 辞書のキー列。各辞書で .NET の列挙順を再現する。既存キーの更新は位置を保ち、削除で空いた枠を後の追加で再利用するため、登録日時順とは限らない。追加・削除は session が同 :2549,2777,3582,3646,3750、NPC が :3797,3869、ghost が :3889,3899。EnemyBase.cs:720–741 は等距離なら後の候補を選び、ServerCombatSystem.cs:468–490 は NPC 列の順にダメージを適用する。

## Gateway・Zone 共通の Dictionary / HashSet 列挙順

公開型は `seamless::common::DotnetDictionary<K,V,Runtime,Hash,Equal>`、`DotnetHashSet<T,Runtime,Hash,Equal>`、`DotnetRuntime`。ヘッダは `<seamless/common/dotnet_dictionary.hpp>`。Gateway は既定の `DotnetRuntime::net10`、Zone の担当07など Unity C# から移す箇所は明示的に `DotnetRuntime::unity_mono` を指定する。

|C#|Dictionary の C++ API|HashSet の C++ API|
|---|---|---|
|Add / TryAdd|add（重複時は invalid_argument）、try_add（追加できたら true）|add（追加できたら true）|
|インデクサ|d[key] = value または insert_or_assign。読み出しは at、存在しないキーでは out_of_range|―|
|存在確認・検索|contains_key、try_get_value(key, out)|contains、try_get_value(equal_value, out)。登録済みの同値代表を返す|
|Remove / Clear / Count|remove、clear、count|remove、clear、count|
|foreach / Keys / Values|range-for で key/value ペア、keys() と values() は同じ容器のライブビュー|range-for で要素|

```cpp
using namespace seamless::common;
DotnetDictionary<std::string, int, DotnetRuntime::unity_mono> players;
players.add("A", 10);
players["B"] = 11;
players.remove("A");
players["C"] = 12;
for (const auto& [name, id] : players) { /* C, B の順で候補を調べる */ }
```

列挙は生存する枠の添字順。上書きは元のキー・位置を維持し、削除枠は LIFO で再利用する。内部の自動拡張はこの順序を維持する。ハッシュは検索にだけ使う。C# がカスタム comparer を使う場合は同じ同値関係を Equal で実装し、同値キーで同一値を返す Hash を渡す。Unity の攻撃対象などで同距離時に後勝ちなら、元の挿入・削除系列も保持する。backend、unity/Assets/_Server・_Shared の C# 内で EnsureCapacity / TrimExcess の明示呼び出しは見つからなかった。今回の API は自動拡張を対象とする。

|列挙開始後の操作|.NET 10|Unity 6000.3.21f1 同梱 Mono|
|---|---|---|
|新規追加|無効化|無効化|
|Dictionary の既存キー上書き|継続|無効化|
|Remove 成功、Clear|継続。未訪問の削除要素を飛ばす|無効化|
|TryAdd / HashSet.Add の重複、Remove の失敗|継続|継続|
|HashSet の最後の要素を Remove した後の追加|削除枠の LIFO を継続|先頭枠から再開|

iterator の無効化は比較・増分・参照時に logic_error として検出する。iterator が指す現在要素はコピー。keys()/values() は元の容器と同じ寿命内で使う。

### 実測

.NET 10.0.15（SDK 10.0.404）の実 Dictionary / HashSet と Unity 6000.3.21f1 付属 mono.exe の双方で、計33系列・3,348操作の各操作後の全列挙を取得した。140件連続追加による拡張、非連続削除、32種類の seed での更新・再追加・Clear を含む。共通ベクタ common/tests/vectors/dotnet_dictionary.txt の各行は `op key value|key:value,...|setKey,...`。op=0 は TryAdd、1 は代入、2 は Remove、3 は Add（重複例外を捕捉）、4 は Clear。両ランタイムの出力は byte 単位で同一、SHA-256 は `9690dc38205ff566f9ed10d95db647ba0d8ec3061a993d169ca985410cdcd2f9`。C++ テストは全キーの hash を意図的に同一にしてこのベクタを両モードで比較する。

別の境界試験で 1,2,3 を入れ、2,1,3 を消して 4,5,6 を追加したところ、Dictionary は両方 5,6,4、HashSet は .NET で 5,6,4、Mono で 4,5,6 だった。さらに Unity 付属の 4.5、unityjit-linux、unityaot-linux の mscorlib.dll / System.Core.dll を Cecil で照合し、対象の追加・削除・Clear・resize・MoveNext 等12メソッドの IL は両 Linux プロファイルで各12/12一致した。IL2CPP 変換後の Player 実行は未測定。公開ソースでの対応箇所は .NET 10 の [Dictionary](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/Collections/Generic/Dictionary.cs) と [HashSet](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/Collections/Generic/HashSet.cs)。

```powershell
./server-cpp/tools/dev.ps1 dotnet run --project /build/zone-ref/dotnetdict -- /build/zone-ref/dotnetdict/check.txt
./server-cpp/tools/dev.ps1 cmp /build/zone-ref/dotnetdict/check.txt server-cpp/common/tests/vectors/dotnet_dictionary.txt
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/common-dotnetdict -G Ninja -DSEAMLESS_ONLY_MODULES=common
./server-cpp/tools/dev.ps1 cmake --build /build/common-dotnetdict --target seamless_common_tests
./server-cpp/tools/dev.ps1 ctest --test-dir /build/common-dotnetdict --output-on-failure
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/common-dotnetdict/asan -G Ninja -DSEAMLESS_ONLY_MODULES=common -DSEAMLESS_SANITIZE=ON -DCMAKE_BUILD_TYPE=Debug
./server-cpp/tools/dev.ps1 cmake --build /build/common-dotnetdict/asan --target seamless_common_tests
./server-cpp/tools/dev.ps1 ctest --test-dir /build/common-dotnetdict/asan --output-on-failure
```

common 単独の全22件は通常・ASan/UBSan とも `100% tests passed, 0 tests failed out of 22`。最終ビルドの警告は両方0件だった。インデクサから値を保持する場合は `int current = players["C"];` のように値型を指定する。`auto current = players["C"];` は代入にも使うインデクサの代理オブジェクトを保持する。

## TerrainCollider と移動記録（Unity 6000.3.21f1）

**正式 recipe で軌跡は78/78本合格。** 4シーンで唯一接地が分岐した West-Player-variable は、最大位置差が 0.111756 m から 0.000003815 m に縮まり、22フレームあった接地差が解消した。同じ記録の固定引数クエリも全件一致した。

### 高さと面番号

pack の高さは TerrainData.GetHeights の正規化 float。16 bit の高さ画像の有効な高さコードは 0～32766 で、Unity 同梱のレンダーパイプラインの原典でも ushort サンプルを 32766 で割る。この pack の共有地形は 1025² サンプル。全 1,050,625 個について、pack の float を倍精度で 32766 倍した値から最近接整数までの最大差は 0.000548 コード未満だった。32767 倍では最大 0.485567 コードになる。原典は Editor 6000.3.21f1 同梱の com.unity.render-pipelines.core/Runtime/UnifiedRayTracing/Common/TerrainToMesh.cs。高さ精度の説明は [Unity TerrainEditUtility](https://docs.unity.com/en-us/engine/7000.0/script-reference/unityeditor/terraintools/terraineditutility)。

heightfield は各サンプルを round(h × 32766) で復元し、PxHeightFieldSample の signed 16 bit に格納する。非負の有効コードはすべて表現できる。PxHeightFieldGeometry の heightScale はスケール適用後の size.y / 32766。実データの size.y = 180 m なら 1 段は約 5.494 mm。32767 で割ると同じ低いサンプルコードでも標高に比例して接触位置が下がっていた。鏡映・shear で地形を三角 mesh 化する場合も同じコードを頂点の高さに使う。TerrainCollider は ray、capsule sweep、sphere sweep に共通して face = UINT32_MAX（Unity の triangleIndex = −1）を返す。診断用 sdk_face は SDK の変換前の番号。[PxHeightFieldSample](https://github.com/NVIDIA-Omniverse/PhysX/blob/fc1018a3745664a1db2b95ce03fb5e91eb585f2e/physx/include/geometry/PxHeightFieldSample.h)、[PxHeightFieldGeometry](https://github.com/NVIDIA-Omniverse/PhysX/blob/fc1018a3745664a1db2b95ce03fb5e91eb585f2e/physx/include/geometry/PxHeightFieldGeometry.h)。

### 同一引数のクエリと自由走行

記録は MOVEMENT_RECORD.md の78本、manifest SHA-256 は 5693714d6fd7477f537a96fd8e2daffbc545bfd9f68655276cdbd271c8580dc0。較べた SDK は記録側 PhysX 4.1.2、サーバー側 5.8.0。距離の絶対誤差と点の三次元距離は各 0.0001 m 以下、正規化法線のベクトル差の長さは 0.0001 以下。shape、face、ヒット有無、overlap は完全一致を要求する。

|記録|クエリ全件一致の記録|一致クエリ / 全クエリ|距離差|点差|法線差|shape / face / 有無 / overlap 差|
|---|---:|---:|---:|---:|---:|---:|
|② fixture|53/54|19,692 / 19,694|0|2|2|0 / 0 / 0 / 0|
|③ 実シーン|4/24（従来0/24）|6,225 / 6,410|157|42|82|0 / 0 / 0 / 0|

フィールド別件数は重複を含む。実シーンの正ヒットは3,056件で、2,871件は全フィールド一致。185件の差は全て terrain sweep（真下178、その他7）。両方の接触点が X/Z セル境界から 0.0001 m 以内だったものは51件、片方だけ4件、両方とも境界から離れていたものは130件。距離差の最大は0.001390 m、点差0.031065 m、法線差0.062040。全クエリ一致は Core-Enemy-fixed、Core-Player-fixed、Core-Player-variable、West-Player-variable。

自由走行は各120フレーム、C++ 自身の姿勢を次のクエリに渡した。fixture 54/54本の最大位置差は0.024581 m、実シーン24/24本は0.013262 m（South-Player-fixed）。全9,360フレームで接地、jump 消費、異階がそれぞれ0件の差だった。判定は位置差 ≤ 0.03 m、接地・jump 差0。厳密な hit の点差とキャラクターの軌跡誤差は別に集計した。

### 稜線の切り分け

- South-Player-fixed の query 74 は Z = −165.429688 の格子線で距離 0.144897208 / 0.144091323 m（Unity / SDK）。East-Player-fixed の query 162 は Z = 50.634766 で 0.002633594 / 0.002343324 m。両方とも下向きの sweep。公開4.1ソースは候補の向きで三角形を選ぶとその候補の距離を保持する。5.8の同じ経路は、選択した三角形の法線と別に、近傍候補の最短距離を保持して接触点を復元する。ビルド領域でこの距離更新だけを4.1相当に戻して同じSDKにリンクした比較版では両クエリとも全項目一致した。未変更の同一翻訳単位を同じコンパイラで再リンクした対照版では両方とも不一致を再現。South の初回差は query 122 に移り、East の同記録は全件一致した。185件すべてをこの分岐だけに帰属できる証拠はない。[PhysX 4.1](https://github.com/NVIDIAGameWorks/PhysX/blob/4.1/physx/source/geomutils/src/sweep/GuSweepCapsuleTriangle.cpp)、[PhysX 5.8.0](https://github.com/NVIDIA-Omniverse/PhysX/blob/fc1018a3745664a1db2b95ce03fb5e91eb585f2e/physx/source/geomutils/src/sweep/GuSweepCapsuleTriangle.cpp)。
- fixture の差は slope61-Enemy-long の同じ稜線を調べた query 256・257。box ローカルの (x,+0.1,+3) をワールド化した稜線の Y/Z は (4.6723401, 4.3669667)。半径0.5の下端球がそこに触れる解析解は距離0.1005446 m、法線 Y/Z = (0.9178227, −0.3969906)。Unity は解析解の許容内。5.8 の既定の capsule-box GJK sweep は距離0.100543916 m、法線 (0.9181998, −0.3961176) で、稜線から点が約0.000475 m ずれる。単体 PxGeometryQuery で ePRECISE_SWEEP を使うと距離0.100544095 m、法線 (0.9178226, −0.3969907) を得る。同一形状・同一姿勢で選ぶ接触点の近似が原因。Unity 内部のコンパイラ・フラグは特定していない。全 sweep を precise に切り替えた04の比較では fixture 軌跡が48/54本に下がったため、正式版は既定の sweep を使用する。この記録の軌跡最大差は0.000004282 m。[SDK の capsule-box sweep](https://github.com/NVIDIA-Omniverse/PhysX/blob/fc1018a3745664a1db2b95ce03fb5e91eb585f2e/physx/source/geomutils/src/GuSweepTests.cpp)。

### 再実行

通常ビルドは /build/zone-physics/terrain（common;zone、Release）。開発コンテナにはリポジトリを /src、seamless-cpp-build を /build、記録の親ディレクトリを /records:ro、pack の v1-a を /pack:ro としてマウントする。コンテナ内のコマンドは以下のとおり。

~~~sh
b=/build/zone-physics/terrain
cmake -S /src/server-cpp -B "$b" -G Ninja '-DSEAMLESS_ONLY_MODULES=common;zone' -DCMAKE_BUILD_TYPE=Release
cmake --build "$b" --target movement_replay zone_physics_test zone_scene_test zone_scene_inspect zone_query_replay -j2
ctest --test-dir "$b" -R '^(PhysicsQueries|WorldScene|.*QueryReplay)' --output-on-failure
mkdir -p "$b/audit"
for rec in /records/movement/*.json; do
  name=$(basename "$rec" .json)
  case "$name" in
    StarterTown*) set -- world "$rec" /pack ;;
    *) set -- physics "$rec" ;;
  esac
  MOVEMENT_REPLAY_AUDIT=1 "$b/zone/movement_replay" "$@" > "$b/audit/$name.json" || exit 1
done
~~~

監査 JSON の firstRaw、differences、samples を集計した。重複を除いた不一致クエリ数は /build/zone-physics/terrain/audit_counts.cpp の診断コピーで、raw 比較例外を捕捉した各 index を数えた。各記録で診断版の標準出力が正式版と一致することも確認した。PROBE_32766 は使わない。解析解・world scene・replay の通常試験、および /build/zone-physics/bridge-asan（SEAMLESS_SANITIZE=ON）で同じ ctest の末尾は双方とも `100% tests passed, 0 tests failed out of 22`。

### 修正版採取ツールによる反復

movement-v2-a と movement-v2-b の各78本も、上記のループの入力ディレクトリだけを変えて順次実行した。2回の採取で同名78組はファイルの全バイトが一致した。旧記録との比較でも78組すべてのフレーム状態・入力、クエリの引数と期待ヒットが一致した。v2 の実測 capsuleBoundsHeight を異階判定に適用しても、両回とも②は53/54本、③は4/24本の厳密一致、軌跡78/78本合格。距離・点・法線の差件数も上表と同じ。各回の監査出力は /build/zone-physics/terrain/movement-v2-{a,b}/ に保存した。

SDK の候補距離更新を4.1相当にした**原因調査用の別バイナリ**でも実シーン全24本を検査した。厳密一致19/24本、距離差32件、点差36件、法線差36件、軌跡24/24本合格（最大0.013223 m）。South の Player 3本、West-Player-fixed、West-Enemy-long に差が残る。これは SDK 内部の共有 sweep コードを差し替えた感度試験で、配布する PhysX 5.8.0 と上表の結果には含めていない。

## PhysX 境界の UBSan vptr 検査（Linux 開発イメージ）

Unity の可視性記録 v1 を担当08の既存 Debug バイナリで再生すると、`UBSAN_OPTIONS=halt_on_error=1` ではシーンの生成時、`sdk->getTolerancesScale()` で終了コード1となった。回復を許した実行では physx_scene.cpp で25箇所、インラインの PxPhysics.h で1箇所が報告された。

開発イメージが取り込む PhysX 5.8.0 の Linux CMake は clang 18 に `-fno-rtti` を指定する。SDK の NpPhysics は PxPhysics を public 継承している。gdb で最初の呼び出しの直前に SDK ファクトリから受け取ったオブジェクトを調べた結果を示す。Linux x86_64 の Itanium C++ ABI では仮想関数表のアドレスポイント直前が typeinfo ポインタである。[SDK のビルド設定](https://github.com/NVIDIA-Omniverse/PhysX/blob/fc1018a3745664a1db2b95ce03fb5e91eb585f2e/physx/source/compiler/cmake/linux/CMakeLists.txt)、[NpPhysics の宣言](https://github.com/NVIDIA-Omniverse/PhysX/blob/fc1018a3745664a1db2b95ce03fb5e91eb585f2e/physx/source/physx/src/NpPhysics.h)。

~~~text
info symbol $vp      → vtable for physx::NpPhysics + 16
p $vp[-1]            → (void *) 0x0
info symbol $vp[0]   → physx::NpPhysics::~NpPhysics()
~~~

`nm -C` でも再生器に NpPhysics の vtable と呼出側の PxPhysics の typeinfo があり、NpPhysics 自体の typeinfo は存在しない。インストール済みヘッダは固定コミットのソースと照合し、生成された PxConfig.h（この構成では空の設定）を除いて全ファイル一致。最初の診断はユーザーのコールバックを登録・実行する前に発生する。従って、この再現の原因は g++ 14 の vptr 検査が要求する動的型情報を SDK が持たないことにある。

`SEAMLESS_SANITIZE=ON` の GNU/Clang ビルドでは、SDK を直接扱う physx_scene.cpp、mesh_cooking.cpp、heightfield.cpp に限り `-fno-sanitize=vptr` を追加する。SDK のインライン関数も呼出側でコンパイルされるため、この翻訳単位が適用範囲となる。この3ファイル内は ASan と vptr 以外の UBSan を有効にし、外側の world_scene、可視性、テスト等では vptr も有効にする。通常構成のコンパイルオプションは従来どおり。

担当08の構成で修正を反映するには、VISIBILITY_DELIVERY.md の sanitizer 構成で再リンクした後、同じ記録に停止条件を付けて実行する。

~~~powershell
./server-cpp/tools/dev.ps1 cmake --build /build/zone-08/asan --target zone_visibility_replay -j2
docker run --rm -e UBSAN_OPTIONS=halt_on_error=1 -v seamless-cpp-build:/build -v 'P:\Temp\cstocpp-zone-records:/records:ro' seamless-cpp-dev:latest /build/zone-08/asan/zone/zone_visibility_replay /records/visibility/v1.json
~~~

検証では、担当08の再生器・依存ライブラリ・記録を固定し、既存リンクコマンドの物理アーカイブだけを修正版に差し替え、/build/zone-physics/vptr-visibility に出力した。`UBSAN_OPTIONS=halt_on_error=1` で v1.json と v1-repeat.json は各 `matched 5 boundary frames and 9 packets on 2 ordered channels`、手製 analytic-v2.json は `v2 extension matched; total 9 boundary frames, 42 packets`。3回とも exit 0、stderr 0 bytes。通常の /build/zone-physics/terrain と strict ASan/UBSan の /build/zone-physics/bridge-asan では前節の22件を再実行し、両方とも `100% tests passed, 0 tests failed out of 22`。修正後の物理オブジェクトには ASan と UBSan の type_mismatch ハンドラ、テスト側にはさらに vptr の dynamic_type_cache_miss ハンドラが残ることを nm で確認した。
