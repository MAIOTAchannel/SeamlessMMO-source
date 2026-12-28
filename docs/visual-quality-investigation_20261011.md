# StarterTown 見た目品質の調査資料（2026-10-11）

AAAタイトルに見劣りする原因について、複数AIのレビュー（①〜④）と、プロジェクトの設定ファイルを突き合わせた結果をまとめる。
**確認方法はファイル読取のみ。Editor・実機での計測は未実施**（Unity MCP が接続失敗のため）。

## 1. 結論

| 優先 | 原因 | 根拠 | 状態 |
|---|---|---|---|
| 1 | **アンチエイリアスが実効でなし** | 下記 2.2 | 確認済み |
| 2 | **GI/間接光が無い**（ベイク・プローブなし） | `StarterTown.unity` の `m_LightingDataAsset` が空 | 確認済み |
| 3 | **接触影が弱い**（SSAO 最弱、補助光に影なし） | 2.4 | 確認済み |
| 4 | 遠景の空気感が弱い（フォグ密度 0.00105） | 同シーン `m_FogDensity` | 確認済み |
| 5 | アセット（建物・扉・地面・草）の作り込み不足 | 画像レビューのみ | 未検証 |
| 6 | ポスト処理が効いていない可能性 | Volume の接続先が不明 | 要確認 |

## 2. 食い違っていた論点の判定

### 2.1 影距離（①120m vs ③40m）
**①が正しい。** `ClientSettingsRuntimeApplicators.ApplyGraphics` が起動時にURPアセットの複製へ影距離・カスケード数を書き込む。
既定値は影距離120m・4カスケード・影品質3（`ClientSettingDefinition.cs:76`）。`QualitySettings` 側の40m/2カスケードは、URPでは影距離に使われない。

### 2.2 アンチエイリアス（①SMAA vs ②③なし）
**②③が正しい。** シーンのカメラは `m_Antialiasing: 2`（SMAA）だが、`ApplyCameras` が毎回 `data.antialiasing` を設定値で上書きする。
設定の既定は index 0 の「なし」。AAを直すなら、シーンではなく既定値（`ClientSettingDefinition.cs:76`）を変える（SMAA は index 2）。

### 2.3 品質レベル（①PC vs ②Mobile）
既定は 1（PC）で、`QualitySettings.asset` の `m_CurrentQuality` も 1。②のMobile(0)は、撮影環境でユーザーが保存した値だった場合のみ成り立つ。
保存値が起動時に適用される経路は未確認。Mobile は Renderer に SSAO が無いという指摘も未検証。

### 2.4 SSAO
`PC_Renderer` で有効だが Intensity 0.4 / Radius 0.3 と弱い（Samples 1 は URP の `AOSampleOption` で Medium。High=0 / Medium=1 / Low=2）。補助光（オレンジ、強度0.75）は影が無効で、接地感が出ない一因。

### 2.5 ポスト処理（③「ほぼ恒等」 vs ①「最小限」）
`TownDaylight.asset` は Bloom（閾値1.05・強度0.32）、ColorAdjustments（コントラスト+8・彩度+8）、Tonemapping（mode 1）を有効にしている。
`DefaultVolumeProfile` が恒等という③の指摘は、StarterTown には当てはまらない。
ただし `StarterTown.unity` に `m_Profile` 参照が見つからず、**これらがランタイムで接続されているか未確認**。

### 2.6 画風（③のみ：トゥーン構成）
未検証。比較対象をフォトリアルにするか、トゥーン調の質向上にするか、方針を先に決める必要がある。
参考として、シーン関連アセットに `Pastoral_Anime_Daylight.asset` がある。

## 3. その他の指摘

- 反射: `TownReflection.exr` はあるが、リアルタイム反射プローブは既定オフ。
- `terrainMaxTrees 50` は設定上は正しい（③）。ただし `TownTerrain.asset` はバイナリで、Terrain由来の木があるか未確認。GameObject配置の木なら影響しない。
- 日本語TMPフォントの文字化けは、コミット `f5954a6f7` で修正済みの可能性（②①）。
- キャラの配色が背景と馴染まない点（②）と、ソフトシャドウ・葉の透過・被写界深度（④）は、画像由来の推測のみ。

## 4. 未確認事項と確認手順

1. 撮影ビルドの品質レベル（Mobile/PC）と、保存値の適用経路。
2. StarterTown の Volume がランタイムで接続されているか（Editor で確認）。
3. 木が Terrain 由来か、配置オブジェクトか。
4. 切り分け: 同じ場所・同じカメラで、PC品質＋SMAA を有効にして比較し、設定による損失かアセット由来かを分ける。

## 5. 改善案（優先順）

1. AA の既定を SMAA にする（変更は小さい）。
2. 方向性（フォトリアル / トゥーン）を決める。
3. ライティング: ライトのベイク、APV または反射プローブ、フォグと太陽の色温度調整。
4. SSAO 強化、補助光への影追加。
5. シーン Volume でトーンマップ・色調補正・軽い Bloom/Vignette を統一し、接続を保証する。
6. アセット: 建物・扉のジオメトリ/法線/汚れ、地面と植生の密度。
7. キャラ配色を背景に合わせる。

## 6. 参照ファイル

- `unity/Assets/_Client/Scripts/System/ClientSettingsRuntimeApplicators.cs`
- `unity/Assets/_Client/Scripts/System/ClientSettingDefinition.cs`
- `unity/Assets/_Client/Scenes/StarterTown/StarterTown.unity`
- `unity/Assets/_Client/Scenes/StarterTown/Generated/TownDaylight.asset`
- `unity/Assets/_zProject/Settings/PC_RPAsset.asset` / `PC_Renderer.asset`
- `unity/ProjectSettings/QualitySettings.asset`

## 7. 対応結果（2026-10-11）

### 訂正
- **2.5 / 優先6 は誤り。** シーンの Global Volume（priority 30）は `Generated/QualityPass/TownQualityGrade.asset` に接続済みで、Bloom・Tonemapping・ColorAdjustments・WhiteBalance・SplitToning・ShadowsMidtonesHighlights・Vignette が有効。`TownDaylight.asset` はどこからも参照されていない旧アセット。
- **反射が実質無かった。** 反射プローブは Baked モードだが LightingData が無いため空で、スカイボックス反射に落ちていた。`TownReflection.exr`（キューブマップ）は未参照だった。
- フォグは ExponentialSquared のため、密度 0.00105 では 200m で約4%しか掛からなかった。`DayNightController` はシーン値を基準に倍率を掛けるだけなので、シーン値の変更がそのまま効く。

### 実施した修正
| 項目 | 変更 | ファイル |
|---|---|---|
| AA | 既定を「なし」→ SMAA（index 2）。既定値テストを追加 | `ClientSettingDefinition.cs` / `ClientSettingsCatalogTests.cs` |
| SSAO | Intensity 0.4→1.2、Radius 0.3→0.5、Samples Medium→High | `PC_Renderer.asset` |
| 反射 | プローブを Custom モードにし `TownReflection.exr` を割当 | `StarterTown.unity` |
| 反射の昼夜 | 固定キューブマップは昼の空なので、`DayNightController` が反射プローブ強度と `RenderSettings.reflectionIntensity` を日照に合わせて 20%〜100% に下げる（色味は昼のまま） | `DayNightController.cs` |
| フォグ | 密度 0.00105→0.0018（200m で約12%、400m で約41%） | `StarterTown.unity` |

### 注意
- 設定は全項目を保存する方式のため、一度でも設定を保存した環境は AA=なし が残る（メニューで SMAA に変更が必要）。意図的な選択と区別できないので移行処理は入れていない。

### 見送り（理由）
- ランタンの点光源（オレンジ、約28灯）への影付与: 点光源の影はキューブ6面で負荷が大きい。必要なら主要な数灯だけ Editor で確認しながら有効化する。
- GI ベイク / APV: Editor 作業が必要（UnityMCP 未接続）。
- 画風（フォトリアル / トゥーン）、アセットの作り込み、キャラ配色: 方針判断が先。

### 未実施の検証
- Editor・実機での見た目確認（SSAO の強さ、フォグ量、反射の明るさは画面で微調整が必要）。
