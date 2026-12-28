# セル・ストリーミングのビルド組み込み設計（Phase 1b、2026-09-29）

前提：[client-world-cell-streaming-design_20260929.md](client-world-cell-streaming-design_20260929.md) の Phase 1 は develop に入っている（6bd536483）。
Phase 1 では、プレイヤービルドに Base やセルが入らないため、実行時は元シーン全体を読み込む動作に戻っていた。

## 1. 現状

- クライアントのビルドは `BuildScript.BuildClient(settings, scenes)` に集まっている。
  呼び出し元は `BuildClient()`、`BuildDevelopmentClient()`、`BuildAll()`、`BuildVs00Harness()`、ビルドウィンドウ、`BuildCli.BuildClient`（制御パネル）。
- シーン一覧は `ProjectSettings/SeamlessBuildSettings.json` の `clientScenes` を使う（現在は `AdventureTrailWorld.unity` の1件）。`EditorBuildSettings` は使わない。
- 実行時は `FrontendSceneFlow.ResolveGameplaySceneName()` が、ビルド一覧の中で最初のフロントエンド以外のシーンを選ぶ。
- Admin 経路（`AdminWorldBuildCli` → `BuildScript.BuildAdminWorld`）は Phase 2 で扱う。今回は変更しない。

## 2. 方針

`BuildClient(settings, scenes)` の中で、ビルドの直前に分割を実行する。そのうえで、ビルド対象のシーン一覧の元シーンを
**「Base + 全セル」**に置き換える。
元シーン、`EditorBuildSettings`、`SeamlessBuildSettings.json` のシーン一覧は書き換えない。置き換えはビルドに渡す配列だけで行う。

### 2.1 どのシーンを分割するか（オプトイン）

- `SeamlessBuildSettings.json` の `BuildSettingsStore.Data` に `streamedClientScenes`（シーンパスの配列）を追加する。
  キーがない JSON を読んだときは空（分割しない）とする。暗黙の移行処理は入れない。
  有効化は JSON の編集、またはビルドウィンドウのトグルで行う。
  今回のコミットで、リポジトリの `SeamlessBuildSettings.json` に `AdventureTrailWorld.unity` を追加する。
- ビルドウィンドウのクライアントのシーン一覧に、行ごとに「セル分割」のトグルを付ける（`streamedClientScenes` と同期する）。
- コマンドライン引数 `-noWorldStreaming` があれば、分割せずに従来どおりビルドする（切り分け用）。

### 2.2 `WorldStreamingBuildScope : IDisposable`（`Assets/Editor/WorldStreaming/`）

```csharp
using var streaming = WorldStreamingBuildScope.Create(scenes, streamedScenes, enabled: !HasArg("-noWorldStreaming"));
return BuildSet("Client", streaming.BuildScenes, ...);
```

- 生成の前に、`__Streaming/` 配下のうち**今回分割しないワールドの生成物**を削除する。
  古いマニフェストが Resources に入ってプレイヤーへ同梱されるのを防ぐためである。
  今回分割するワールドの生成物は、`WorldCellSplitter.Split` の既存の処理で作り直す。
- 分割対象の各シーンについて `WorldCellSplitter.Split` を実行し、その結果（Base のパス、セルのパス一覧）で配列を置き換える。
  Base は元シーンがあった位置に置き、その直後にセルを座標順に並べる。
  こうすると、`ResolveGameplaySceneName` が選ぶ「最初のゲームプレイシーン」が Base になる。
- 分割対象なのにビルド一覧で無効になっているシーン、または一覧にないシーンは無視する（分割しない）。
- 分割が失敗したら例外を投げ、ビルドを中止する。シーン全体の読み込みに黙って戻して、成功扱いにしてはいけない。
- `Dispose` では何も消さない。生成物は gitignore の対象なので、Editor の Play でも引き続き使える。
  元シーンが更新されれば、既存の古さ判定でフォールバックする。
- 置き換えの計算（元の配列、分割対象、分割結果 → 新しい配列）は、純粋な関数 `ComposeBuildScenes` に切り出してテストする。

### 2.3 シーン数の検証

`ValidateScenes` は既存のままでよい。`BuildSet` に渡す前に、置き換え後の配列が存在するファイルだけで構成されていることを確認する。

### 2.4 実行時の整合

- `FrontendSceneFlow.ResolveGameplaySceneName()` は、ビルド一覧の最初が Base 名になる。
  `ResolveLoadScene(Base 名)` はマニフェストを引けないので、Base 名をそのまま返す。これで正しく動くことをテストで固定する。
- `AdminZoneSceneResolver.TryApplyPending` は `_bootstrapScene.path == specification.ClientScene` で「今のシーンが該当ワールドか」を判定している。
  Base シーンから起動すると、この比較が偽になり、存在しない `_AdminContent` を探して警告を出す。
  Base シーンのパスからマニフェストの `SourceScenePath` を引き、比較では同じシーンとして扱う（小さな変更）。
- 起動時に `ClientWorldStreamer` が付いたら、セル数とワールド名を1行ログに出す。
  プレイヤーの Player.log でストリーミングが有効かどうかを確認するためである。

## 3. テスト（受け入れ条件）

EditMode：
1. `ComposeBuildScenes`：Base が元シーンの位置に入る、セルが後ろに続く、分割対象外は変わらない、無効なシーンは分割しない、分割対象が一覧になければ無視する。
2. `WorldStreamingBuildScope`：一時的な小さなシーンで、分割、配列の置き換え、今回対象外の古い生成物の削除を確認する。後片付けも行う。
3. `BuildSettingsStore`：`streamedClientScenes` の読み書き。キーがない JSON を読むと空になる。
4. `ResolveGameplaySceneName` の相当部分（`SelectGameplaySceneName` と `ResolveLoadScene` の組み合わせ）が、Base 名を返す。
5. `AdminZoneSceneResolver` の Base シーンと元シーンの同一視（テストしやすい静的関数に切り出す）。

実ビルドの確認（ParrelSync クローン、batchmode）：
- `BuildCli.BuildClient` 相当でクライアントをビルドし、BuildReport のシーン一覧に Base と全セルが入っていること、`AdventureTrailWorld.unity` 本体が入っていないことを確認する。
- 可能なら、ビルドした `MmoClient.exe` を `-batchmode` なしで短時間起動し、Player.log に起動時のエラーがないことを確認する。
  サーバがないのでログインより先には進まない。ここは起動確認だけでよい。

## 4. 範囲外

- Admin 経路のビルドとストリーミングの組み合わせ（Phase 2）。
- サーバのビルド（分割しない）。
