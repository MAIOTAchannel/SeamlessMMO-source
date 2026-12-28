# クライアント ワールド セル・ストリーミング設計（2026-09-29）

## 1. 背景と問題

- クライアントは表示用シーン（例 `AdventureTrailWorld.unity`、約 40MB）を**まるごと**読み込む。
  中身はプレハブ 14,075 個（草 `SM_WildGrass_S_03` だけで 8,918 個）、LODGroup 0、Terrain 1 枚。
- 読み込みの単位が「シーン1個」なので、次の2つの問題がある。
  1. 表示範囲外のものも含め、ワールド全体が常に RAM と描画に載っている。
  2. 別のシーンへ切り替える境界では、隣の地形が描画されず、ワールドの端が見える。

## 2. 既存の前提（調査結果）

| 事実 | 場所 |
|---|---|
| 表示シーンはワールド座標で作られており、読み込み時に `-origin` だけ平行移動される | `ClientZoneCoordinateFrame.OnSceneLoaded` |
| ゾーン移動時は読み込み済みの全ルートを平行移動する | `ClientZoneCoordinateFrame.TryApplyBinding` |
| 1つのクライアントシーンが複数のサーバゾーンを担当する（`AdventureTrailWorld` → Village/Grassland、`DebugScene` → 4象限） | `_Shared/Resources/Admin/WorldScenes.asset` |
| サーバゾーンの原点は各サーバシーンの `ServerZoneCoordinateOrigin` にある | `_Server/Scenes/*.unity` |
| 境界の向こうのエンティティ表示（ゴースト中継）はサーバ側にある | `GatewayGhostTopologyCoordinator` / `ZoneAdjacency` |
| Admin 経路は、ネットワーク系のルートを除いた `_AdminContent` シーンをビルド時に生成する | `AdminClientContentBuildScope` |

**結論**：表示の単位はもともとサーバゾーンと別になっている。そこで、表示の読み込み単位を
**ワールド座標のグリッドセル**にし、サーバゾーンの境界とは無関係に、カメラからの距離だけで読み込みと破棄を決める。
そうすれば「全部を RAM に載せる」問題と「境界で途切れる」問題を同じ仕組みで解決できる。
セルの位置はワールド座標なので、既存の `OnSceneLoaded` による平行移動をそのまま使える。

## 3. 全体構成

```
[作成時]  元シーン（例 AdventureTrailWorld.unity）… 作成時の正本。編集はここで行う
              │  WorldCellSplitter（Editor ツール／CLI）
              ▼
[生成物]  Assets/_Client/Scenes/__Streaming/<World>/   （gitignore、再生成できる）
              ├─ <World>_Base.unity        常駐：ネットワーク/カメラ/UI/光源/Sky/Volume/Terrain/スクリプト付きオブジェクト
              ├─ Cells/<World>_C_<x>_<z>.unity   静的な見た目だけ（セル単位）
              └─ Resources/WorldStreaming/<World>.asset   WorldStreamingManifest
[実行時]  ClientWorldStreamer（Client と同じ GameObject に付ける）
              カメラのワールド座標 → 必要なセル集合 → LoadSceneAsync(Additive) / UnloadSceneAsync
```

生成物がない場合（ツール未実行の Editor Play など）は**今と同じ動作**（シーン全体を読み込む）に戻る。
これは必須の要件とする。

## 4. コンポーネント仕様

### 4.1 `WorldCellGrid`（純 C#、`_Client/Scripts/WorldStreaming/`）

- `readonly struct WorldCellCoord(int X, int Z)`。`IEquatable`、`ToString()` は `"{X}_{Z}"`。
- `WorldCellCoord FromWorld(double x, double z, float cellSize)`：`floor(x / cellSize)`。負の座標も正しく扱う。
- `void CollectWithin(double x, double z, float radius, float cellSize, ICollection<WorldCellCoord> result)`：
  セルの矩形と円の**最短距離**が `radius` 以下のセルをすべて返す。
- セルの**中心**ではなく、**矩形までの最短距離**で判定する（大きなセルでも境界の手前で確実に読み込むため）。

### 4.2 `WorldStreamingPlanner`（純 C#、テストしやすいよう Unity API に依存させない）

- 入力：現在のワールド座標、`loadRadius`、`unloadRadius`（`> loadRadius`、ヒステリシス）、
  マニフェストに存在するセル集合、現在「読み込み済み／読み込み中」のセル集合。
- 出力：
  - `ToLoad`：`loadRadius` 以内で、存在していて未読み込みのセル。**カメラに近い順**に並べる。
  - `ToUnload`：`unloadRadius` の外にある、読み込み済みのセル。
- `loadRadius` と `unloadRadius` の間にあるセルは現状を維持する（行ったり来たりしても読み込み・破棄を繰り返さない）。

### 4.3 `WorldStreamingManifest`（ScriptableObject）

```csharp
public sealed class WorldStreamingManifest : ScriptableObject
{
    public const string ResourceFolder = "WorldStreaming";
    public string SourceScenePath;   // 例 Assets/_Client/Scenes/AdventureTrailWorld.unity
    public string BaseScenePath;
    public float CellSize = 128f;
    public float LoadRadius = 320f;
    public float UnloadRadius = 400f;
    public int MaxConcurrentLoads = 1;
    public CellEntry[] Cells;        // { int X; int Z; string ScenePath; Bounds WorldBounds; int ObjectCount; }
    public string SourceHash;        // 元シーンの内容ハッシュ。生成物が古いかどうかの判定に使う
}
```

- 読み込みは `Resources.Load<WorldStreamingManifest>("WorldStreaming/<元シーンのファイル名>")`。
- `SourceHash` が今の元シーンと一致しないとき：Editor では警告を出してフォールバック（シーン全体を読み込む）。
  ビルドではビルド前処理で必ず再生成するので、不一致は起きない。

### 4.4 `WorldCellSplitter`（Editor、`Assets/Editor/WorldStreaming/`）

- メニュー `Tools/World Streaming/Split Selected World Scene` と、batchmode 用の
  `-executeMethod WorldCellSplitterCli.Run -worldScene <path>` を用意する。
- 元シーンは**書き換えない**（`AdminClientContentBuildScope` と同じく、コピーしてから加工する）。
- 手順：
  1. 元シーンを Base と各セルの2系統にコピーする。
  2. 元シーンの全ルートを再帰的に走査し、「**セルへ移せるサブツリー**」を判定する（4.5）。
  3. 移せるサブツリーは、その**ワールド空間のレンダラー境界の中心**からセルを決め、該当セルのシーンに
     **ワールド座標と回転と拡大率を保ったまま**ルートとして移す。プレハブ接続は維持する
     （`PrefabUtility` を使って複製する。unpack しない）。
  4. Base からは、移したサブツリーを削除する。サブツリーを移した後に空になった親は Base に残す（副作用を避ける）。
  5. 空のセルは作らない。マニフェストを書き出す。
- 決定的な出力にすること：同じ入力からは同じセルの割り当てと同じファイル名が出る。
- 生成先：`Assets/_Client/Scenes/__Streaming/`。`.gitignore` に追加する。

### 4.5 セルへ移せるかどうかの判定（安全側に倒す）

サブツリー `T` をセルへ移してよいのは、次の**すべて**を満たすときだけ：

- `T` 以下の全コンポーネントが許可リストに入っている：
  `Transform, MeshFilter, MeshRenderer, LODGroup, MeshCollider, BoxCollider, SphereCollider, CapsuleCollider`、
  および `ReflectionProbe` 以外の静的な描画系（初期実装では上記だけで十分）。
- `MonoBehaviour` を1つも含まない（ゲームプレイ、ネットワーク、`INetworkPacketHandler`、スポーン地点などは Base に残る）。
- `Terrain`、`Light`、`Volume`、`Camera`、`Canvas`、`ParticleSystem`、`AudioSource` を含まない。
- `T` 自身がセルの境界をまたいで大きすぎない：ワールド空間の境界の XZ サイズが `CellSize` 以下。
  超えるものは Base に残す。

判定は、ルートから下へ降りながら「この子を丸ごと移せるなら移す。移せないなら子を個別に調べる」とする。
こうすると、スクリプト付きの親の下にある静的な子は Base に残る。親の Transform に依存するため、ここは安全側に倒す。

### 4.6 `ClientWorldStreamer`（実行時、`_Client/Scripts/WorldStreaming/`）

- `AdminZoneSceneResolver` と同じく、`RuntimeInitializeOnLoadMethod(AfterSceneLoad)` で `Client` の GameObject に付ける。
- 有効化：読み込まれているゲームプレイ用シーンが**Base シーン**で、そのマニフェストがあるとき。
- 毎フレームではなく **0.25 秒ごと**に評価する：
  1. カメラ（`ThirdPersonCamera.Instance`、なければ `Camera.main`）の local 座標に、現在の原点
     （`ClientZoneCoordinateFrame.TryGetCurrentFrame`）を足してワールド座標にする。まだ binding がなければ原点は 0 とする。
  2. `WorldStreamingPlanner` で差分を求める。
  3. 読み込み中の件数が `MaxConcurrentLoads` 未満なら、近い順に `LoadSceneAsync(path, Additive)` を発行する。
     `allowSceneActivation` は既定のままでよい。
  4. 破棄は `UnloadSceneAsync`。破棄が一定数（例 8 セル）たまって、かつ読み込み中がないときに
     `Resources.UnloadUnusedAssets()` を1回呼ぶ。
- 座標：セルのシーンは作成時のワールド座標のままなので、読み込み時に `ClientZoneCoordinateFrame.OnSceneLoaded`
  が現在の座標系へ移す。**ストリーマ側では平行移動しない**（二重移動の防止）。
- ゾーン移動で原点が変わっても、読み込み済みのセルは `TryTranslateAllRoots` で一緒に動く。
  ストリーマは次の評価で新しい原点を使えばよい。
- 読み込み中にゾーン移動が起きた場合：`OnSceneLoaded` は完了時点の原点で平行移動するので、そのままで正しい。
- 初回スポーン：プレイヤーが操作可能になる前に、**プレイヤー位置の `LoadRadius` 以内のセル**の読み込み完了を
  待てるよう、`bool IsInitialSetReady` と `event Action InitialSetReady` を公開する。
  フロントエンドの読み込み画面との接続は Phase 1 では**任意**（公開 API を用意するところまで必須）。
  足元のコライダーは Base の Terrain にあるので、落下は起きない。
- 切断や再接続：何もしない（セルは見た目だけで、接続状態に依存しない）。
- シーン全体を切り替える（別ワールドへ移動する）ときは、読み込み済みのセルをすべて破棄してから新しいマニフェストに切り替える。

### 4.7 起動経路の接続

- `FrontendSceneFlow.ResolveGameplaySceneName()` が返したシーンにマニフェストがあれば、
  **Base シーン名**に置き換えて読み込む（`TitleScreenPresenter` と `SeamlessFrontendPresenter` の両方）。
  置き換えは `WorldStreamingCatalog.ResolveLoadScene(string sceneName)` のような1か所に集める。
- ビルド：ビルド前処理（`IPreprocessBuildWithReport`）で Build Settings のワールドシーンを分割し、
  ビルド対象シーンの一覧で元シーンを「Base + 全セル」に置き換える。ビルド後に元へ戻す。
  Phase 1 で実装が重い場合は、CLI の分割コマンドとマニフェストがあれば Editor の Play で動く状態を
  最低ラインとし、ビルドへの組み込みは Phase 1b として分けてよい（報告すること）。
- Admin 経路（`AdminZoneSceneResolver` / `_AdminContent`）は **Phase 2**。Phase 1 では変更しない。

## 5. フェーズ

| Phase | 内容 | 担当 |
|---|---|---|
| **1** | 4.1〜4.7（グリッド、プランナー、マニフェスト、分割ツール、ストリーマ、通常起動経路）＋テスト | Sonnet 5.5 |
| 1b | ビルド前処理への組み込み（1 で終わらなかった場合） | 同上 |
| 2 | 草などの大量インスタンスを、分割時にセル内の `Graphics.RenderMeshInstanced` 用行列リストへ変換。Admin 経路への対応 | 未定 |
| 3 | 遠景の代用モデル（HLOD）、Terrain のタイル分割、`LODGroup` の付与 | 未定 |

## 6. テスト（Phase 1 の受け入れ条件）

EditMode（`Assets/Tests/EditMode/WorldStreaming/`）：

1. `WorldCellGrid`：負の座標、境界ちょうどの座標、半径 0、セルの矩形までの最短距離による判定。
2. `WorldStreamingPlanner`：近い順の並び、ヒステリシス（load と unload の間では何もしない）、存在しないセルを除外、
   読み込み中のセルを重複して要求しない。
3. `WorldCellSplitter`：一時シーンに「静的な Cube × 複数セル」「MonoBehaviour 付きの親と静的な子」「Light」
   「CellSize より大きい物体」を置いて分割し、次を確認する。
   - 静的なものは正しいセルへ、ワールド座標を保ったまま移っている。
   - スクリプト付き、Light、巨大な物体は Base に残っている。
   - 元シーンは変更されていない。
   - 2回実行して出力が同じになる。
   - 後片付けとして生成物を削除する。
4. フォールバック：マニフェストがないとき、`ResolveLoadScene` は元のシーン名を返す。

既存の EditMode テストは全件通過が必要（2026-09-23 時点で 1230 件、skip 4）。

手動確認（ユーザーまたは実機検証時）：`AdventureTrailWorld` を分割し、Play で草原から村まで歩いたときに
セルが読み込まれ破棄されること、Profiler のメモリが分割前より下がること、境界で端が見えないこと。

## 7. 範囲外と今後

- サーバ側の変更はしない（ゴースト中継はすでにある）。
- `AdventureTrailWorld.unity` などの元シーンそのものは変更しない。
- 草のインスタンス化、HLOD、Terrain の分割は Phase 2 以降で行う。
