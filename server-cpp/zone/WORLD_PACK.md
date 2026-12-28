# Zone world pack v1.0

## 生成と確認

Unity 6000.3.21f1 でプロジェクトを開き、メニュー **Tools → Zone → Export world pack** から新しい出力ディレクトリ名を指定する。既定シーンは StarterTownCore、East、South、West の4シーン。シーン名の短縮指定は Assets/_Server/Scenes/StarterTownZones を基準とする。別フォルダでは Assets/ から始まる .unity パスを使う。出力にはリポジトリ外の新しい版別ディレクトリを指定する。

```powershell
$editor = 'C:/Program Files/Unity/Hub/Editor/6000.3.21f1/Editor/Unity.exe'
$project = (Resolve-Path unity).Path
& $editor -batchmode -nographics -quit -projectPath $project -executeMethod ZoneWorldExporter.Export -zoneScenes 'StarterTownCore,StarterTownEast,StarterTownSouth,StarterTownWest' -zonePackOut D:/ZonePacks/v1-a -logFile D:/ZonePacks/export-a.log
& $editor -batchmode -nographics -projectPath $project -runTests -testPlatform EditMode -testFilter ZoneWorldExporterFormatTests -testResults D:/ZonePacks/editmode.xml -logFile D:/ZonePacks/test.log
```

PowerShell ではシーンリストを単一の文字列として渡す。Editor の終了を待って終了コードとログを確認する。2回目は v1-b を指定し、3ファイルの SHA-256 をそれぞれ比較する。EditMode は5件成功が期待値（形式3件と preview bake のマーカー有無2件）。シーンは保存せず OpenPreviewScene で開き、元のスポーンマーカーを採取してから Build/SpawnPointBuildProcessor.OnProcessScene を実行する。例外は executeMethod の外へ送出する。既存出力は拒否し、成功したときだけ同一親の一時ディレクトリをリネームする。

## ファイルと単位

すべて UTF-8 BOM なし、バイナリ整数と浮動小数点は little endian。JSON オブジェクトのキーは ordinal 順。配列は定義上の順序を保持する。schemaMajor は必須で、非互換変更で増やす。minor 追加は既存の意味を変えない任意フィールドに限る。新しい必須 chunk 種別には対応 loader が必要。

- **manifest.json** に schemaMajor/minor、toolVersion、editor、coordinates、scenes、dependencies、settingsHashes、blobs を持つ。座標は Unity 左手系 Y-up、距離は m。各 scene の guid、logicalZone、defaultId はシーン資産と Registrar/Connector から取得する。origin は f64 XYZ、markers は bake 前の position と落下 threshold。bakedNavMesh は依存に含まれる NavMeshData 主資産の有無。nodeCount と geometryBytes はそのシーンが参照する固有形状の件数に基づく。dependencies はプロジェクト相対 path、GUID、Unity import dependency hash、settingsHashes は設定ファイルの SHA-256。blob ごとに name、type、size（byte）、count、sha256。manifest 自体の SHA-256 は配布側で保管する。
- **world.json** の nodes はシーンおよび実行時 prefab の階層。id は所有資産 GUID、local file ID、数値の sibling path を連結した値。bake により生成したオブジェクトは永続 local ID を持たない場合があり、path で区別する。components は Unity component 順の ID。parent は root のみ null。scope は scene GUID または Addressables key。active は activeSelf、activeInHierarchy は継承後の状態。layer は 0–31。position、rotation、scale は親基準 XYZ、単位 quaternion XYZW、無次元 XYZ。matrix は行優先の 4×4 local-to-world。
- shapes は id、type、enabled、trigger、contactOffset（m）、material（資産参照または null）、data。box は center/size、sphere は center/radius、capsule は center/radius/height/direction（X=0、Y=1、Z=2）。mesh は mesh ID、convex、Unity cooking flags、terrain は terrain ID。MeshFilter の有無にかかわらず sharedMesh と TerrainCollider.terrainData から読む。Renderer、Terrain 描画、音声、入力などはシミュレーションに含めない。
- scripts は component id、完全型名、enabled、fields。fields のキーは SerializedProperty.propertyPath。参照値は reference を含むオブジェクト、未割当は null。components は参照同一性のため剥離対象を含む。実行するスクリプトと形状には scripts と shapes を使う。境界の転送先、方向、NPC 許可、閾値は ZoneBoundaryTrigger の fields。運用上の接続設定を除き、GatewayConnector は playerRespawnPosition、zoneIntId、adventureWorldLayout を出力する。
- assets は ID→定義。EnemyDefinition、EnemyFieldLayout、AdventureWorldLayout の fields、メッシュと地形の chunk 参照を含む。StarterTownTopology には StarterTownZoneTopology のゾーンと隣接、StarterTownGameplayCatalog の採集・サービス座標と fingerprint。VerificationAreaLayout には床、境界、spawn。prefabs は Entity/ キー→root ID。Player、Enemy、Arrow は必須で、個別の敵、guardian もグループの登録から取得する。各 prefab の子 collider、PlayerMovement や戦闘・寿命のゲームスクリプトは同じ nodes 形式を使う。external は graph、material 等の永続資産 ID。依存 GUID と組にして参照先を識別する。
- **geometry.bin** は先頭から ASCII SZWD、u16 major/minor、u32 chunkCount。続いて 28 byte × count のディレクトリ。各 entry は u32 kind、u64 ファイル先頭からの offset、u64 byteLength、u32 elementCount、u32 stride。payload はディレクトリ直後から順番に連続し、padding なし。JSON の chunk 番号は 0 始まり。

|kind|stride|要素|
|---|---:|---|
|1|12|mesh 空間の f32 XYZ 頂点|
|2|12|三角形の u32 頂点番号3個、元の winding 順|
|3|8|submesh ごとの先頭三角形・三角形数（u32）|
|4|4|地形の正規化高 f32、z 行・x 列、n² 個|
|5|1|穴マスクの byte。セル z×h+x、下位 bit から、1 が穴|
|6|4|各セル中央の TerrainData.GetInterpolatedHeight の参照値（m）、z 行・x 列|

mesh 定義の vertex、triangle、submesh は対応 chunk。terrain 定義の n は heightmapResolution、h は holesResolution=n−1、size は地形の XYZ 寸法。height、holes、centerHeight は各 chunk。物理の三角分割・edge/face の一致は担当03の実機比較で検証する。CPU/SDK 固有の cooked mesh は派生成果物。

バイナリ容量は 12 + 28×chunk数 + Σ(12V + 12T + 8S) + Σ(4n² + ceil(h²/8) + 4h²) byte。V/T/S は固有メッシュの頂点・三角形・submesh 数。各シーンの geometryBytes は参照分の payload 合計で、全体の共有形状は一度だけ保存する。JSON は manifest の blob.size で実測する。

## 敵・ガーディアン・スポーンの参照

|フィールド|未設定時の C# の動作と pack での表現|割当済みの場合|
|---|---|---|
|EnemyFieldLayout の各 placement.definition|CopyPlacementsForZone は該当配置を飛ばす。fields の値は JSON null のまま保持し、担当05の load_enemy_placements が対象ゾーン内でもその配置を返さない。別ゾーンの未設定配置は他の配置の読み込みに影響しない。|reference の対象は pack 内の EnemyDefinition。|
|EnemyDefinition.behaviorGraph|EnemyBase.InitializeBehaviorGraph はその個体の graph agent を停止する。exporter は定義名つきの警告を出し、定義を保持する。担当05は fields.at("behaviorGraph").is_null() で分岐できる。|reference が external に登録済みであることを検査する。|
|EnemyDefinition.prefabKey|EnemySpawner は InstantiateAsync にキーを渡す。未設定・空白・登録なしは出力またはロード失敗。|prefabs のキーに完全一致すること。|
|EnemyDefinition.projectileKey|RangedEnemy は String.IsNullOrWhiteSpace なら発射を見送る。null、空文字、Unicode 空白だけの値を受理する。|空白以外を含むキーは prefabs から解決する。|
|EnemySpawner / EnemyBase 派生型の definition|EnemySpawner は未割当なら生成を見送り、EnemyBase の初期設定も未割当なら return する。|EnemyDefinition への参照を検査する。|
|TrailGuardian|AdventureTrailWorldConfigurator.CreateEnemyLayoutAsset が通常の placement に guardian 定義を渡す。guardian 固有の必須配置は設けず、未割当は同じスキップ条件。|割当時は通常の敵と同じ定義・prefab キー検査。|
|EnemyFieldDirector.layout|未割当なら ResolveLayout が Resources の Enemy/EnemyFieldLayout を検索し、そこにも無ければ NpcDirector の既定散布を使う。manifest.defaultEnemyLayout は既定資産 ID または null。旧版ではフィールドが無い。|明示参照と既定資産 ID は EnemyFieldLayout に解決する。|
|ServerMovementSystem の _spawnPoint|SpawnPointBuildProcessor はシーン内のマーカーを検索する。ゼロ個なら焼き込みをクリアし、manifest の markers は空。フィールドが未割当でもシーンに1個あればそれを bake する。|既存 processor が他シーン参照や重複マーカーを検査する。preview 内で bake 完了後に AssignSpawnPointForEditor(null) を呼び、消費済みポインタをクリアする。|

割当済み参照は JSON の reference に識別子を持つ。識別子が見つからない場合は pack を拒否する。Editor では SerializedProperty が null かつ objectReferenceInstanceIDValue が非ゼロのときに未解決として扱う。グラフ有無の読み取りは SerializedObject.FindProperty を使う。

### 4シーンの spawn bake と参照の照合（2026-11-23）

|シーン|Systems の _spawnPoint 行|参照先 PlayerSpawnPoint の YAML 文書開始行|EnemyFieldDirector.layout|
|---|---:|---:|---|
|StarterTownCore|50755|11380|StarterTownEnemyFieldLayout.asset|
|StarterTownEast|18024|4332|StarterTownEastEnemyFieldLayout.asset|
|StarterTownSouth|151|948|StarterTownSouthEnemyFieldLayout.asset|
|StarterTownWest|4477|1905|StarterTownWestEnemyFieldLayout.asset|

4つとも Systems の ServerMovementSystem が同じシーンの component fileID 406944047（GameObject 406944045）を指していた。SpawnPointBuildProcessor が BakeSpawnPointForBuild で World 座標・落下閾値を保存し、その後 DestroyImmediate でマーカーを削除する。修正前の exporter はこの順序で破棄された参照も Fields で検査したため、コーディネーターが記録した Core の例外は、前回の null 許容修正を適用した版でも起こり得た。修正版は隔離したシーンで既存の bake が成功した後、ポインタだけを消す。JSON の _spawnPoint は null、_hasBakedSpawnPosition、_bakedSpawnPosition、_fallThresholdY および PlayerSpawnRuntimeConfiguration は bake 後の値になる。マーカー有無で値を確認する preview scene テストを追加した。

シーン YAML の MonoBehaviour フィールドと prefab instance の非ゼロ objectReference override を照合した。4シーンに直接記録されたゲーム側の参照は上表の2種類と、全シーンで未設定の GatewayConnector.adventureWorldLayout。各 layout の GUID に対応する .asset.meta を確認した。参照先のローカル fileID が存在しない例は0件。4シーンからたどった prefab YAML は39個（別にインポートモデル69個）。Entity/ の10エントリからたどった prefab YAML は14個（別にモデル4個）。Entity 側ではシーン・prefab 内のローカル参照253件、stripped 文書を指す参照65件、資産165件、null 21件を数えた。ゲーム側の明示的な非ゼロ参照には MeleeEnemy、RangedEnemy、TrailGuardianEnemy の definition がある。これらは YAML 上の参照数で、import 後の展開オブジェクト数は Unity で確認する。

- 有効なゲーム参照は同一階層の子・コンポーネントも先に index して stable ID を付ける。永続資産は GUID/local ID を使う。ゲーム定義、敵の definition、director/冒険マーカーの layout、Gateway の adventureWorldLayout に割当済みの未解決参照があれば、所有者・型・フィールド名つきで失敗する。
- 描画、Editor 専用、spring 等のスクリプトはシミュレーション用 scripts から除外する。ゲーム側にある非ゲーム用オブジェクト参照は出力対象から外し、失われているものは警告して null にする。Missing Script のスロットは警告して飛ばし、後続コンポーネントの番号を保つ。必須の registrar/connector の検査と collider の幾何取得は引き続き行う。
- dotnet 参照 producer はクリアした参照、割当済み stable ID、非ゲーム用の失効参照（警告）、ゲーム用の失効参照（失敗）の4分岐を検査する。前回の Unity 実測はコンパイル成功、形式テスト3件成功、Core の bake 後で停止。今回の exporter とテストは 6000.3.21f1 DLL / NUnit 2.0.5 参照の静的コンパイルに成功した。実際の再出力は新しい空きディレクトリを指定し、上記4シーンと5件の EditMode テストを再実行する。

## 読み込み

CMake target seamless_world_pack をリンクし、seamless/zone/world_pack.hpp と prefab_catalog.hpp を include する。seamless::zone::load_pack(directory) は検査済み world_pack を値で返す。失敗時はパスと理由を持つ std::runtime_error。lookup_prefab(pack,key) は root への const ポインタ、不明キーは nullptr。ポインタ寿命は pack に従う。nodes の layer、active、matrix、shapes は値型。個別のゲーム設定は properties.scripts および assets の JSON 値。geometry[i].bytes は元の LE payload。

ロード時に blob 型・件数・サイズ・SHA-256、major、ディレクトリの積・範囲・重複、有限性、index と submesh、穴サイズ、階層の循環と参照欠落、prefab root、敵キーと配置先を検査する。blob のファイルサイズ上限は各 512 MiB。非ゼロ origin と bakedNavMesh の組は拒否。シーンの実効行列と root の position、Gateway の respawn、ServerMovementSystem の bakedSpawnPosition と fallThreshold は loader が zone local に変換する。manifest の markers とカタログの広域配置は authoring world 座標のまま。各担当が変換済み matrix に二度目の origin 減算を適用するとずれる。

## 検証の再現

リポジトリルートの PowerShell で実行する。

```powershell
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/zone-pack -G Ninja '-DSEAMLESS_ONLY_MODULES=common;zone'
./server-cpp/tools/dev.ps1 cmake --build /build/zone-pack --target zone_world_pack_tests zone_world_pack_peer -j2
./server-cpp/tools/dev.ps1 ctest --test-dir /build/zone-pack -R WorldPack --output-on-failure
./server-cpp/tools/dev.ps1 bash -ec 'mkdir -p /build/zone-pack-ref; cd /build/zone-pack-ref; cp /src/server-cpp/zone/tests/world_pack_reference.csproj .; dotnet run --project world_pack_reference.csproj -- one; dotnet run --no-build --project world_pack_reference.csproj -- two; diff -rq one two; /build/zone-pack/zone/zone_world_pack_peer one Entity/Test'
```

開発コンテナでの実測末尾は以下。ローダと両テスト target のビルドで警告出力はなかった。

```text
100% tests passed, 0 tests failed out of 20
80e9a3790655fa7f0eb81edbee322cfba9fc62a74ef985a785218b81f0e47dc0
80e9a3790655fa7f0eb81edbee322cfba9fc62a74ef985a785218b81f0e47dc0
loaded 1 nodes, 5 chunks
broken-graph: missing serialized reference
broken-placement: missing serialized reference
```

未解決参照の相互運用試験は上記の正常 pack 生成後に実行する。2つの peer 呼び出しがそれぞれ失敗し、理由が出力される。

```powershell
./server-cpp/tools/dev.ps1 bash -ec 'cd /build/zone-pack-ref; for mode in broken-graph broken-placement; do dotnet run --no-build --project world_pack_reference.csproj -- $mode $mode; if /build/zone-pack/zone/zone_world_pack_peer $mode; then exit 1; fi; done'
```

Editor スクリプト全体の再コンパイルでは Seamless.Editor.asmdef と照合し、Unity.Behavior、Unity.Collections、Unity.Addressables（runtime）、Unity.ResourceManager を Roslyn の明示参照から外した。結果は Editor-source-compile-with-asmdef-refs-OK。Coordinator による対象 checkout での Unity import と実データ再出力が実行確認になる。

Unity API はインストール済み 6000.3.21f1 の UnityEditor.CoreModule、UnityEngine の Core/Physics/Terrain/TerrainPhysics/AI モジュールと、既存 checkout の Seamless.Server/Shared/Editor、Addressables Editor 等のビルド済み DLL を参照し、開発コンテナの Roslyn で ZoneWorldExporter*.cs をコンパイルした。結果は exit 0。API 群は AssetDatabase の GUID/local ID・依存・import hash・型検索・読み込み、GlobalObjectId、OpenPreviewScene/ClosePreviewScene、SerializedObject/SerializedProperty、メニュー・ダイアログ、Scene/Transform の階層・行列、Collider 各型、Mesh.vertices/GetTopology/GetTriangles、TerrainData.GetHeights/GetHoles/GetInterpolatedHeight。Addressables 2.9.1 のキャッシュソースでも Settings、groups、entries、address、guid、AssetPath を確認した。対象 checkout に Library/PackageCache はない。

実シーンの import、preview での spawn bake、prefab override と組み込み mesh 読み取り、フィールドの網羅性、2回の Editor 実行での同一性、EditMode 実行はコーディネーターの Unity 検証対象。Loader の実データ確認にはコンテナから読める版付き pack のディレクトリを zone_world_pack_peer に渡し、第2引数に Entity/Player を指定する。設計書の StarterTownTopology に対応する実クラスは StarterTownZoneRouter.cs 内の StarterTownZoneTopology。外部の world.json の管理編集、SKILL_CATALOG_PATH、PhysX cooking はそれぞれの利用担当の処理となる。

### 管理 world の追加カタログ

Exporter は `admin-catalog.json` を manifest と同じディレクトリに UTF-8 BOM なしで出力する。既存 v1 の manifest、world.json、geometry.bin の形式と書き出しは同じ。追加ファイルの version は 1。enemies は Resources/Admin/EnemyCatalog の配列順に、各要素の enemyId と EnemyDefinition の assetId（GUID/local/asset）を持つ。null の定義は EnemyCatalog.TryGet と同じく飛ばす。scenes は Resources/Admin/WorldScenes の配列順に zoneName、clientScene、serverScene を持つ。どちらも先頭一致なので、並べ替えや重複の除去はしない。

通常の world pack の読み込みには追加ファイルは不要。管理 world の起動には同じ exporter で書いたカタログを添付する。独立ファイルの SHA は配布時に manifest.json、world.json、geometry.bin の SHA とともに記録する。EditMode の AdminCatalogRetainsFirstMatchOrderAndProducesTheSameBytes は配列順・重複と同じ入力での SHA を照合する。

v1-a と v2-a の manifest を再帰的に照合すると、異なる値は dependencies[13]（ZoneWorldExporterFormatTests.cs）、[14]（ZoneWorldExporter.cs）、[15]（ZoneWorldExporterFormat.cs）の hash の3個だけだった。この配列は書き出しに使用したソース自体の Unity 依存ハッシュを記録する。カタログを manifest に追加していないが、書き出しコードを変更したことがこの3値に現れる。元のハッシュを固定するとビルドの来歴が誤るため、そのまま記録する。geometry.bin と world.json は v1-a とバイト一致。新 exporter の同一入力2回については StarterTown、DebugScene_PP とも4ファイルすべての SHA-256 が一致し、EditMode の ZoneWorldExporterFormatTests は6/6成功（コーディネーターの Unity 実行）。
既存 WorldPack 単体20件は全件通過した（0.08秒）。同じ zone_world_pack_peer に Entity/Player の必須キーを渡し、v1-a と v2-a はともに1806 nodes / 867 chunks、admin-debug-pp-v2-a は318 nodes / 3 chunks の実 pack を読めた。

### AdventureTrail 2 シーンの実測

Unity の AdventureTrailVillage / AdventureTrailGrassland を合わせた `adventure-v1` は再書き出しと4ファイルの SHA-256 が一致した。world.json は 61,227,962 バイト、geometry.bin は 42,541,444 バイト。ローダの実プロセスで、同じコンテナから各 pack を1回開いた。時計は CLOCK_MONOTONIC、ピーク常駐量は wait4 の ru_maxrss。OS のファイルキャッシュ状態は統制していない。物理シーン構築とサーバーの稼働分は含まない。

| pack | コマンド（通常構成） | ノード / チャンク | 読み込み・検証・破棄を含む時間 | ピーク常駐量 |
|---|---|---:|---:|---:|
| StarterTown 4 シーン | zone_world_pack_peer /packs/v1-a | 1,806 / 867 | 0.230 秒 | 61,248 KiB |
| Adventure 2 シーン | zone_world_pack_peer /packs/adventure-v1 | 93,697 / 297 | 1.614 秒 | 600,224 KiB |

Adventure では shape を持つノードが 22,009、shape は無く script を持つものが 11、両方とも無いものが 71,677。草の SM_WildGrass_S_03_LOD0 と LOD1 だけで各 8,918 個あり、全 17,836 個で shape と script はいずれも 0。これらの描画用 LOD 自体からサーバーは衝突形状も採集ノードも生成しない。一方、衝突形状やゲームプレイスクリプトを持つ子の親は、階層の参照と変換に必要な場合がある。pack 全体のサイズの主要因はシーン階層の繰り返しで、採集の定義は単一の AdventureWorldLayout asset の配列にある。既存形式は階層を保持する。

### GatewayConnector の直列化フィールドと pack の範囲

7 シーンを含む v2-a、admin-debug-pp-v2-a、adventure-v1 の world.json で出現したスクリプト型と、C# 宣言および ZoneWorldExporter.Fields の分岐を照合した。新形式は HP・復帰の 2 設定、可視性・退避・outbox の 17 設定、および配備設定の有無 2 項目を常に直列化する。省略した旧形式では 100 HP と 3 秒を使う。playerRespawnPosition は従来から書き出す。world_pack.cpp の local_fields が原点を引き、host は起動引数による原点変更分だけを追加補正する。落下回復マーカーは別途 ServerMovementSystem に渡す。

| 対象フィールド | pack の扱い・C# の参照箇所 |
|---|---|
| zoneIntId, adventureWorldLayout, playerRespawnPosition | 従来から出力。GatewayConnector.cs:734–739,3332,4575–4577。 |
| playerMaxHealth, playerRespawnDelaySec | 追加。GatewayConnector.cs:67–72,4510,4545,4579。非既定の 237 HP・1.25 秒は EditMode の ConnectorExportsConfiguredRespawnDelayAndMaximumHealth で検証する。 |
| serverSecret | pack へ格納しない。GatewayConnector.cs:746–747 が使用する配備用の秘密。host は引数・環境変数で受け取る。シーン固有の secret を fallback にする C# の使い方はこの範囲では再現されない。 |
| zoneOutboxStorageRoot, zoneOutboxLeaseAddress | 実値は配備時に環境変数から渡す。GatewayConnector.cs:3184–3185,3225–3226 に従い、空白を除くシーン値の有無だけを各フィールド名 + Configured に記録する。true のとき環境変数が空なら host は変数名を示して起動を拒否する。 |
| zoneOutboxMaximumActivePlacements, zoneOutboxMaximumPendingEvents, zoneOutboxMaximumPendingPayloadBytes, zoneOutboxMaximumOldestAgeSeconds, zoneOutboxMaximumJournalBytes | 5 値を常に出力。GatewayConnector.cs:672–679,3190–3191,3231–3242 に合わせ、後の 4 上限は正のシーン値を優先する。active placements は正の環境値が必須で、非ゼロのシーン値と不一致なら起動を拒否する。 |
| maximumPlayerVisibilityDistance, maximumVisibleOtherPlayers, maximumVisibleGhosts, visibilityHysteresis | 4 値を常に出力。GatewayConnector.cs:4792,4796,5071–5077,5234 に従って viewer の上限、再可視化の距離、ghost 数へ適用する。 |
| interestRefreshIntervalSec, nearTierMaxDistance, midTierMaxDistance, nearTierDivisor, midTierDivisor, farTierDivisor | 6 値を常に出力。GatewayConnector.cs:827,4762–4764,4776–4778 が興味更新周期と頻度を決める。 |
| drainWaveIntervalSec, drainWaveMaxIntervalSec | 2 値を常に出力。GatewayConnector.cs:571,625–626 が退避の初期周期と最大周期を決める。 |
| ServerMovementSystem._spawnPoint | シーンのエディタ参照は BakePreviewScene で消費し、null を格納する。実行時の座標と閾値は同コンポーネントの baked フィールドに残る（ServerMovementSystem.cs:143–172）。 |
| ScriptableObject の参照、AdventureTrailNodeMarker / EnemyFieldDirector の layout、EnemySpawner / EnemyBase の definition | UsesGameplayReference が出力を要求し、参照 ID の不整合を検出する。GatewayConnector の adventureWorldLayout も同じ。 |
| Unity の m_ 接頭辞のプロパティ | Fields の対象から外す。MonoBehaviour の enabled、型名・component ID、親子参照・active・layer・ローカル姿勢・matrix は Node が独立に格納する。Unity オブジェクトの hide flag、Prefab/MonoScript の内部参照は C++ 実行時に復元しない。 |
| Generic のコンテナ | コンテナ自身の二重出力を避け、配列長および個々のシリアライズ済み子プロパティを Fields が格納する。 |

同じ 3 pack の各型で C# の明示的な SerializeField 宣言と出力されたフィールド名を比較したところ、GatewayConnector 以外で宣言名がまるごと消える型は無かった。これは 7 シーンとその prefab・資産についての照合で、将来追加される型や全 Unity 内蔵コンポーネントへの保証ではない。

#### 配備シーンの確認

各 .unity の GatewayConnector を MonoScript GUID で特定し、root と address の空白判定、17 個の数値の宣言既定値との差を調べた。計 119 個の数値はいずれも YAML に明示されている。

| シーン | root 設定あり | address 設定あり | 既定値と異なる数値 |
|---|---|---|---|
| StarterTownCore | false | false | なし |
| StarterTownEast | false | false | なし |
| StarterTownSouth | false | false | なし |
| StarterTownWest | false | false | なし |
| DebugScene_PP | false | false | なし |
| AdventureTrailVillage | false | false | なし |
| AdventureTrailGrassland | false | false | なし |

旧版との比較は各 pack の組で `python tests/world_pack_connector_diff.py BASELINE CANDIDATE` を実行する。21 項目が全 connector に存在すること、設定有無が JSON の真偽値であることを確かめ、その 21 項目だけを除いて world.json 全体を比較する。

#### フィールドを出力する型の一覧（7 シーンと参照 prefab・定義資産）

Fields は Serializable な配列・構造体の子まで走査し、未対応の型は例外で報告する。表は配列の子を親フィールド名にまとめた。GatewayConnector は上表の 24 キー。ScriptableObject の参照は UsesGameplayReference によりすべて格納する。敵のグラフと物理形状は別の専用形式を持つ。

| コンポーネント・定義資産 | 出力するシリアライズ済みフィールド |
|---|---|
| AdventureTrailNodeMarker | layout, nodeId, questContentIds |
| AdventureWorldLayout | nodes, zones |
| CombatIdentity | faction |
| EnemyDefinition | arrivalDistance, attackCooldownSec, attackDamage, attackKind, attackRange, attackRecoverySec, attackWindupSec, behaviorGraph, chaseSpeedMultiplier, deaggroRadius, detectionRadius, displayName, enemyId, experienceReward, leashRadius, level, maxHealth, maxRetargetIntervalSec, meleeHalfAngleDeg, minRetargetIntervalSec, moveSpeed, prefabKey, projectileKey, respawnDelaySec, wanderRadius |
| EnemyFieldDirector | layout |
| EnemyFieldLayout | placements |
| EnemySpawner | definition, groundMask, initialSpawnDelaySec, maxAlive, spawnIntervalSec, spawnRadius |
| EntityHealth | currentHealth, maxHealth |
| MeleeEnemy | definition, fallRecoveryY, groundMask |
| NetworkSendQueue | ゲーム固有のシリアライズ済みフィールドなし |
| PlayerMovement | acceleration, collisionMask, coyoteTime, deceleration, gravity, groundProbeDistance, groundStickVelocity, jumpBufferTime, jumpSpeed, maxSlideIterations, maxSlopeAngle, moveSpeed, skinWidth, sprintSpeed |
| PlayerSpawnRuntimeConfiguration | _fallThresholdY, _hasConfiguration, _spawnPosition |
| ProjectileMovement | hitMask, lifetimeSec, speed |
| RangedEnemy | definition, fallRecoveryY, groundMask |
| Server | connectionKey, listenPort |
| ServerMovementSystem | _bakedSpawnPosition, _fallThresholdY, _hasBakedSpawnPosition, _spawnPoint |
| ServerZoneCoordinateOrigin | _originX, _originY, _originZ |
| StarterTownEnemyOwnershipGuard | logicalZoneName |
| StarterTownZoneRouter | logicalZoneName, zoneIntId |
| TrailGuardianEnemy | definition, fallRecoveryY, groundMask |
| ZoneBoundaryTrigger | allowNpcTransfer, minExitDistance, targetZoneName, transferExitDirection |
| ZoneDrainController | drainDeadlineSec, pollIntervalSec |
| ZoneManagerRegistrar | listenPort, statusIntervalSec, zoneManagerAddress, zoneName |

Server.connectionKey はクライアントにも配布する接続プロトコルの共通値。7 シーンを個別に検査すると、全て Server.cs:13 の C# 既定値と一致した。Server.cs:58 と NetworkEndpointConfig.cs:103–107,245–253 が指定する順に、host は空白を除いた -connectionKey、GATEWAY_CONNECTION_KEY、pack の Server.connectionKey を選ぶ。シーンの fallback 自体は trim しない。古い pack も同じプロパティを持つ。GatewayConnector.serverSecret は秘密のため出力しない。active/recovery credential と handoff 鍵はシーンからの書き出し対象に存在せず、配備の環境から受け取る。3 pack の全 script の出力キーを credential・secret・token・password・connectionKey・privateKey で照合し、該当したのは Server.connectionKey のみだった。最終 exporter と旧版の world.json の差は GatewayConnector 当たり 21 キーの追加のみ。

Unity で確定 exporter を 6 回実行した結果（コーディネーター採取）。v6-a/b、admin-debug-pp-v6-a/b、adventure-v6-a/b は各 4 ファイル全 SHA-256 一致。geometry.bin と admin-catalog.json は旧版と一致し、world.json は順に 1,360,783 / 243,082 / 61,229,224 バイト。比較スクリプトは 4 / 1 / 2 connectors とも「21 added fields per connector, all other content equal」、EditMode は 7/7。現行の標準 pack は v6。

### Prefab asset と生成済み Collider の有効状態（v6）

pack の node.active は GameObject.activeSelf、activeInHierarchy は書き出し時の GameObject.activeInHierarchy（ZoneWorldExporter.cs:253）。シーンの build_scene は後者を使用する。NetworkEntitySpawner.cs:105 の実体化に相当する register_prefab では、通常・管理 scale 指定とも、そのノードから prefab root までの全 active と Collider.enabled の論理積を使う。inactive な祖先配下は、子の activeSelf が真でも query に現れない。データ形式の変更と再出力は不要。

| 対象 | 実 prefab と host の照合 |
|---|---|
| CapsuleCollider / layer | v6 StarterTown、DebugScene_PP、Adventure の各 10 キーのうち 9 キーが有効な CapsuleCollider、Arrow は shape 0。Player と敵の shape の layer は 6。query は元ノードの layer と Collider の trigger を保持する。PlayerMovement の mask 311、敵の mask -65 はいずれも layer 6 を除外する。 |
| Rigidbody / CharacterController | 現行 10 キーの元 prefab の YAML に Rigidbody（class ID 54）、CharacterController（143）の直接の宣言は 0。移動は PlayerMovement の CapsuleCast と座標更新、射出物は ProjectileMovement の SphereCast で処理する。host の query 用 PxRigidStatic は prefab を静止させるフラグではなく、move_prefab が姿勢を更新する。 |
| tag / static | 同じ 10 ファイルの直列化値は Untagged、m_StaticEditorFlags は 0。world_scene の query 登録はどちらも条件に使わない。将来の動的 rigidbody や controller 付き prefab の再現性までをこの照合の対象には含めていない。 |

ShippedPrefab の実 pack 試験は3つの環境変数で個別に入力ディレクトリを受ける。未指定なら該当ケースを GTEST_SKIP し、指定した pack の読込失敗は失敗として扱う。全キーを実列挙し、通常・scale (2,3,1) の双方で実際の PhysX 登録に対して鉛直 ray、SphereCast、OverlapBox と解除後の ray を確認する。Arrow は両登録とも shape がなく ray も非命中。InactiveInstanceAncestorAndDisabledColliderStayOutOfQueries は親、子、Collider の全 8 組を検査する。

### v6 の作成済みシーンにあるスクリプトと host の駆動

対象は v6-a、admin-debug-pp-v6-a、adventure-v6-a の7シーン。world.json の各ノードの scope を manifest.scenes[].guid と突き合わせ、その scripts を全数集計した。元の .unity に書かれた m_Script と、m_SourcePrefab を依存 GUID から再帰的に解決した .prefab の m_Script も比較した。モデルインポート資産のレンダリングやクライアント専用シーンは表の範囲外。

表の列は Core / East / South / West / DebugScene_PP / Grassland / Village。数字は pack のシーンに配置されている個数。実行中に追加されるものは別に記した。

| スクリプト | 配置数 | Unity の入口と C++ の担当 |
|---|---|---|
| Server | 1 / 1 / 1 / 1 / 1 / 1 / 1 | Server.cs:34,160,169。起動時の UDP listen、受信の Update は host の manager.start と poll。 |
| GatewayConnector | 1 / 1 / 1 / 1 / 1 / 1 / 1 | GatewayConnector.cs:728,797,816。main の起動、GatewaySession、固定ステップの admission・vitals・respawn・drain・interest。 |
| NetworkSendQueue | 1 / 1 / 1 / 1 / 1 / 1 / 1 | NetworkSendQueue.cs:15,78。LateUpdate の最後に send queue を flush。 |
| ZoneManagerRegistrar | 1 / 1 / 1 / 1 / 1 / 1 / 1 | ZoneManagerRegistrar.cs:53,145。登録と定期 status は Registration の起動・更新。 |
| ServerZoneCoordinateOrigin | 1 / 1 / 1 / 1 / 1 / 1 / 1 | ServerZoneCoordinateOrigin.cs:30。pack 読込時の原点と host 起動時の上書きを node の行列へ反映。毎フレーム処理は不要。 |
| ZoneDrainController | 1 / 1 / 1 / 1 / 1 / 1 / 1 | ZoneDrainController.cs:66,83,179。host の drain、ポーリング、退避、終了を駆動。 |
| ServerMovementSystem | 1 / 1 / 1 / 1 / 1 / 1 / 1 | ServerMovementSystem.cs:52,196,210,366。入力・移動の Update と配信の LateUpdate。 |
| PlayerSpawnRuntimeConfiguration | 1 / 1 / 1 / 1 / 1 / 1 / 1 | 元シーンの PlayerSpawnPoint を bake した値。両型とも Start / Update を持たず、host は開始時に marker と落下閾値を MovementSystem に渡す。 |
| EnemyFieldDirector | 1 / 1 / 1 / 1 / 0 / 1 / 1 | EnemyFieldDirector.cs:48–65,75–108。Debug は AfterSceneLoad の Bootstrap が追加。EnemyField.build は該当 zone の layout の子を生成し、その後 spawn callback が駆動。 |
| EnemySpawner | 0 / 0 / 0 / 0 / 3 / 0 / 0 | EnemySpawner.cs:107–136,182,260,317。起動時に active なシーンノードの enabled な各 component を復元し、各々のタイマーと枠を駆動。definition 未設定は生成しない。 |
| StarterTownZoneRouter | 1 / 1 / 1 / 1 / 0 / 0 / 0 | StarterTownZoneRouter.cs:46,61。StarterTown の topology で固定更新して退避先・prewarm を配送。 |
| StarterTownEnemyOwnershipGuard | 1 / 1 / 1 / 1 / 0 / 0 / 0 | StarterTownEnemyOwnershipGuard.cs:22,35。固定更新の enemy_ownership が範囲外の敵を帰還させる。 |
| ZoneBoundaryTrigger | 3 / 2 / 3 / 2 / 2 / 1 / 1 | ZoneBoundaryTrigger.cs:57,83。StarterTown の計10個は GameObject が active でも component.enabled=false。host の load_boundaries で除外し、StarterTownZoneRouter が担当する。Debug と Adventure の計4個は enabled で、固定更新の overlap と退出判定を行う。 |
| AdventureTrailNodeMarker | 0 / 0 / 0 / 0 / 0 / 2 / 2 | AdventureTrailNodeMarker.cs の layout / nodeId の参照と Editor 設定のみ。host の起動時に layout を解決し、Gateway の採集要求で読む。定期更新は不要。 |

元 scene と入れ子の参照を調べたところ、表以外の MonoBehaviour は URP の UniversalAdditionalLightData（West と Debug を除く5シーンの参照 prefab）だった。ライトのパイプライン設定で、サーバー物理・戦闘を更新するものではない。7 つの scene YAML に Animator と Rigidbody の直置きはなく、参照した prefab YAML にも新たなサーバー用タイマー・足場移動・環境ダメージのスクリプトはなかった。上の14型について実装先を確認した。これは他の配布 pack や将来追加されるスクリプトの確認結果には含めない。
