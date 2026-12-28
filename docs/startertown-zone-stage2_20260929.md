# StarterTown 第2段階：地域別サーバーシーン生成

2026-09-29。**非アクティブな生成成果物として完了・独立レビューapprove。** 本番稼働や実Gateway越境は第3段階以降。

## 生成物

`unity/Assets/_Server/Scenes/StarterTownZones/` に以下を生成した。元クライアントシーン・旧サーバーシーン・主TerrainDataは変更していない。

| シーン | 論理名 / ID | Collider数（境界Trigger含む） | 敵配置 |
|---|---|---:|---|
| StarterTownCore.unity | StarterTown / 21 | 562 | 明示的に0件 |
| StarterTownWest.unity | StarterTownWest / 22 | 111 | イノシシ |
| StarterTownEast.unity | StarterTownEast / 23 | 320 | スライム |
| StarterTownSouth.unity | StarterTownSouth / 24 | 43 | ウサギ |

全シーンに元と同じTerrainDataを参照するTerrainColliderを保持。地域外の環境Colliderを除き、境界周辺は暫定30mの重複範囲を保持する。Renderer・Missing Scriptは各シーン0。

実測によりX境界を第1案の-260/-5から **-255/-10** に変更した。中央帯のZ境界は **-100**。原点はすべて(0,0,0)。10方向の境界Triggerを生成し、NPC転送は無効。町のファイル名をStarterTownCoreとしたのは、旧StarterTown.unityとのEditor起動時の名前衝突を避けるため。

![実測に基づく区画図](../outputs/startertown-zone-stage2-20260929/partition-map.png)

## 再生成と設定

- 実装: `unity/Assets/Editor/StarterTownZones/StarterTownZonePartitionGenerator.cs`
- Editorメニュー: `SeamlessMMO > StarterTown Zones > Generate Stage 2 Server Scenes`
- API: `StarterTownZonePartitionGenerator.GenerateAll()`
- テスト: `unity/Assets/Editor/Tests/StarterTownZonePartitionTests.cs`

Play中・dirty sceneがある場合は拒否する。作業コピーを変換し、既存生成物はAssets外へバックアップする。元client/旧server/敵レイアウトのハッシュ保全も検査する。Unityに新規生成されたスクリプト・フォルダーのmetaも保持した。

`startertown-zone-stage2-draft.json` は非アクティブな起動・シーン対応・ビルド用カタログで、`launchEnabled=false`、`runtimeEnabled=false`。4ゾーンの名前、ID、領域、原点、復帰点、共通client、server scene、隣接を保持する。実際の相互作用Transformから採取15地点とサービス5地点を記録した。採取は町10、西2、東3、南0。正規素材ID、旧generic ID、新しい一意draft ID、階層パス、所有Zone、world座標、提案距離4mを記録する。

現行採取処理は15地点を5 generic IDへ集約しており、このカタログを出力しただけでは地点・区画・距離のサーバー権威検証は有効にならない。

現行control-panelの起動ID上書き・scene探索と通常clientの初期world選択を同時に整合させる必要があるため、既存WorldScenes.assetとビルド・起動設定は切り替えていない。これは生成物の欠落ではなく、第3段階の接続前に不整合な起動を可能にしないための工程分離。

## 検証結果

証拠: `outputs/startertown-zone-stage2-20260929/`。

| 項目 | 結果 | 証拠 |
|---|---|---|
| Unityコンパイル | エラー0 | 最終recompile結果 |
| EditMode対象テスト | 5/5成功 | unity-tests.json |
| 建物等の境界交差 | 66項目中0 | final-building-boundaries.json |
| 元シーンの境界歩行 | 1,106経路中1,104通過、落下0、既存障害物で2未通過 | dense-source-crossings.json |
| 生成先の物理比較 | 1,106経路すべて元と一致、不一致0 | generated-crossings.json |
| 住宅の出入り・階段・上階 | 6軒×45地点、元/生成先とも成功 | source-residence-traversal.json / generated-residence-traversal.json |
| 復帰地点 | 全4地点で240tick後も接地、高さ差0 | spawn-validation.json |
| 再生成 | 2回の全GO/Componentの意味的SHA、敵layout SHA、draft一致 | semantic-first.json / semantic-second.json / regeneration-validation.json |
| 元データ・設定保全 | 6ファイルすべてSHA不変 | source-preservation.json |
| 独立レビュー | GPT5.6 Sol、approve（非アクティブ第2段階） | independent-review.md |

歩行検証はproduction Capsule/PlayerMovementを用いた60Hzのオフライン物理シミュレーション。5m間隔などの離散サンプルであり、全連続経路の完全走破やネットワーク転送成功の証明ではない。三叉点テストもTrigger形状のカバレッジまでで、複数面から退出する際の転送先裁定は未検証。

再生成ではUnityの追加ComponentのfileIDが再採番され、生のsceneバイト列は変わる。意味内容の安定性は確認したが、byte-for-byte一致・無差分再生成は保証しない。

終了時に元StarterTown client sceneを復元し、Play停止・dirty=falseを確認。コミット・配備・サーバー起動は行っていない。

## 第3段階へ渡す事項

1. 通常clientの初期world、4論理Zone→同じclientの対応、control-panelのfull scene pathとZone ID割当を一体で有効化する。
2. 実Gateway/ZoneManagerと4ZoneServerで5隣接組の往復を検証する。三叉点・斜め移動・高速移動・逆戻り・切断で転送先と旧所有者の退役を確認する。
3. ID 21–24の実環境での競合確認、旧21に保存された町外位置の移行、敵の領域内帰還、地点別の権威採取を接続する。
4. 30m haloと境界厚4mは暫定値。実転送時間・速度・攻撃/感知距離で調整する。
5. 本番稼働先・想定同時接続数を確定し、後続のビルド・負荷・常駐・障害復旧・公開切替を実施する。
