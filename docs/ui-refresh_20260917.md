# UI 刷新運用仕様書 (2026-09-17)

## 1. 概要
SeamlessMMO クライアントの HUD・統合メニュー・タイトル画面の「読める・押せる・状態が分かる」刷新に関する運用規定および技術仕様。

---

## 2. フォント運用（Phase 1: TMP 移行）

### 2.1 フォント基盤構成
- **主フォント**: Noto Sans JP Regular (SIL Open Font License 1.1)
  - 配置先: `Assets/_Client/Fonts/NotoSansJP-Regular.otf`
  - SDF アセット: `Assets/_Client/Fonts/NotoSansJP-Regular SDF.asset`
- **ライセンス**: `Assets/_Client/Fonts/OFL.txt`
- **生成モード**: Dynamic 生成モード（AtlasPopulationMode.Dynamic, SDFAA, 2048x2048, MultiAtlas 有効）
- **事前ベイク文字セット**:
  - ASCII Printable (`0x20` - `0x7E`)
  - ひらがな (`0x3041` - `0x3096`)
  - カタカナ (`0x30A1` - `0x30FA`)
  - 一般句読点・記号・全角英数
  - JIS 第1水準漢字（2,965文字、`Assets/_Client/Fonts/jis_level1_kanji.txt` より抽出）
  - 合計 3,330 文字を初期アトラスへ事前収録。
  - JIS 第2水準や動的プレイヤー名・チャット等のグリフは実行時に Dynamic アトラスへ自動追加。

### 2.2 フォールバック方針
- `HudFontAsset.Resolve()` により一元管理。
- Noto Sans JP に未収録の特殊グリフ・多言語文字は、OS フォント（Yu Gothic UI / Meiryo / Noto Sans CJK JP 等）から動的にフォールバック SDF を生成して 1 段目の fallback に設定。

### 2.3 TextMesh Pro Essential Resources のセットアップ手順
初回リポジトリクローン時や CI/CD 環境構築時は、以下を実行して TMP Essential Resources および SDF アセットを生成・同期する:
- **Unity Editor メニュー**: `Tools > Seamless > Setup TextMeshPro & Fonts`
- **CLI (batchmode)**:
  ```powershell
  Unity.exe -batchmode -quit -projectPath unity -executeMethod TextMeshProSetupUtility.SetupAll -logFile tmp_setup.log
  ```
- Essential Resources 配置先: `Assets/TextMesh Pro/` (TMP Settings, Default Shaders, Materials)

---

## 3. アイコン運用（Phase 2: アイコン導入仕様）

### 3.1 素材出典とライセンス
- **採用元**: [game-icons.net](https://game-icons.net/) (CC BY 3.0)
- **ライセンス表示**: `third_party/GAME_ICONS_LICENSE.txt` に各アイコンの作者（Delapouite, Lorc, etc.）クレジットを記載。
- **仕様**:
  - SVG から 128x128 ピクセルの白抜き（単色ホワイト + アルファ）PNG をラスタライズ。
  - 単一スプライトシート/アトラス（2048×2048以下）にパックして `Assets/_Client/Icons/` に配置。
  - スプライトモード: Multiple（単一テクスチャに全アイコンを収録し、描画バッチ/DrawCall を 1 に抑える）。
  - 着色: スプライト自体は白（#FFFFFF）とし、uGUI `Image.color` で `HudStyle` 定義色を動的適用。

### 3.2 アイコン ID とマッピング候補 (`HudIconId`)

| カテゴリ | HudIconId | アイコン名 (game-icons.net) | 用途 |
|---|---|---|---|
| 統合メニュー | `MenuCharacter` | `barbute` / `character` | サイドバー: キャラクター |
| 統合メニュー | `MenuBag` | `knapsack` | サイドバー: バッグ/インベントリ |
| 統合メニュー | `MenuQuest` | `scroll-unfurled` | サイドバー: クエスト |
| 統合メニュー | `MenuGuild` | `laurels-trophy` | サイドバー: ギルド |
| 統合メニュー | `MenuShop` | `shop` / `coins` | サイドバー: ショップ |
| 統合メニュー | `MenuSettings` | `cog` | サイドバー: 設定 |
| スキル | `SkillPhysical` | `sword-slice` | スキルバー: 物理攻撃 |
| スキル | `SkillMagic` | `sparkles` | スキルバー: 魔法攻撃 |
| スキル | `SkillHeal` | `heart-plus` | スキルバー: 回復 |
| スキル | `SkillBuff` | `shield` | スキルバー: 防御/バフ |
| ステータス | `GaugeHp` | `hearts` | HP ゲージ左端インジケータ |
| ステータス | `GaugeMp` | `droplet` | MP ゲージ左端インジケータ |
| クエスト | `QuestInProgress` | `compass` | クエスト HUD 進行中 |
| クエスト | `QuestCompleted` | `check-mark` | クエスト HUD 完了 |
| パーティ | `PartyLeader` | `crown` | パーティ HUD リーダー |
| パーティ | `PartyDisconnected` | `cancel` / `cross-mark` | パーティ HUD 離脱中 |
| チャット | `ChatGeneral` | `chat-bubble` | チャット: 全体 |
| チャット | `ChatParty` | `party-flags` / `three-friends`| チャット: パーティ |
| チャット | `ChatGuild` | `shield-reflect` | チャット: ギルド |
| チャット | `ChatSystem` | `info` | チャット: システム |
| 通知 | `AlertWarning` | `hazard-sign` | 警告/エラー行先頭 |
| 通知 | `AlertInfo` | `help` | ヒント行先頭 |

---

## 4. デザイン規則（Phase 3 視覚ルール予告）

### 4.1 階層構造
1. **パネル (Panel)**: 背景濃黒 (`rgba(24, 28, 36, 0.92)`), 枠線 1px
2. **モーダル (Modal)**: パネルより高コントラスト, 外周シャドウ
3. **サイドバー (Sidebar)**: アイコン + 略称ラベル, 選択状態ハイライト
4. **行 (Row)**: 左端アイコンスロット（正方） + テキスト, Hover/Select 状態表現

### 4.2 操作フィードバック
- Normal / Hover / Pressed / Focused / Selected / Disabled を全部品で統一。
- キーボード・ゲームパッド操作時のフォーカス枠線表示。
