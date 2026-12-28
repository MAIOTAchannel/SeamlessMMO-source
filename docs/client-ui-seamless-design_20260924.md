# クライアント UI「Seamless」設計書

作成: 2026-09-24　ブランチ: `feature/client-ui-seamless`
コンセプト動画: `outputs/ui-redesign-concept/SeamlessUI.mp4`（Tesseract。git 管理外）

## 0. 前提と隔離ルール（必読）

この UI は**既存 UI を見ずに**一から作り直す。実装者・レビュアーは次を守る。

- 読まない: `unity/Assets/_Client/Scripts/UI/**`（下記の例外を除く）、`docs/menu-system-spec.md`、
  `docs/title-login-screen-spec.md`、`docs/ui-refresh_20260917.md`、`docs/build-login-design-review_20260919.md`、
  `docs/stage5f-canonical-gather-ui-evidence_20260912.md`、既存シーン内の UI オブジェクト構成。
- 例外: `HudInputGate`（入力ゲートの共有基盤。画面ではない）は全文を読み、**後方互換の追加 API に限って**変更してよい
  （キー単位の所有権付き要求。既存の bool プロパティの意味は変えない）。
  `TitleScreenPresenter.IsBlocking` / `DismissForOfflineDebug()` / `DismissForAuthenticatedTradeProof()`
  はデバッグ系から呼ばれているため、同じ意味の API を新 UI 側にも用意する（中身は読まない）。
- 読んでよい: UI 以外のすべて（`_Client/Scripts` 直下と `System/`・`Auth/` 等、`_Shared`、`backend`、
  `docs/*-system-spec.md` の**振る舞い**部分）。システム仕様書の画面・表示の節は読み飛ばす。
- 旧 UI のファイルは**削除も改変もしない**。切り替えは本書 §4 の口だけで行う。

## 1. コンセプト

「世界を隠さず、境界を一本の線で語る」。

1. **世界を隠さない** — 半透明のガラス面と細い線だけで情報を重ねる。常時表示の HUD は画面の四隅と下中央に寄せ、中央を空ける。
2. **継ぎ目 (Seam)** — 琥珀色の細線 1 本が、フォーカス・選択・タブ・ゾーン境界の通過をすべて表す。選択状態を別の手段（背景の塗りつぶし・太枠）で重ねない。
3. **色は意味だけに使う** — HP 赤 / MP 青 / 操作・選択 琥珀 / チャット種別。装飾目的の色は使わない。

## 2. デザイントークン

USS 変数として `SeamlessTokens.uss` の `:root` に定義し、他の USS からは変数だけを参照する。

| トークン | 値 | 用途 |
|---|---|---|
| `--ink` | `#0B1118` | 最暗部、ボタン上の文字 |
| `--glass` | `rgba(14,22,32,0.72)` | パネル |
| `--glass-soft` | `rgba(14,22,32,0.55)` | HUD の常設パネル（チャット・クエスト） |
| `--glass-deep` | `rgba(14,22,32,0.82)` | メニューの本体 |
| `--well` | `rgba(11,17,24,0.60)` | 入力欄・スロット・セル |
| `--line` | `rgba(244,238,223,0.14)` | 1px の区切り線・枠 |
| `--paper` | `#F4EEDF` | 本文 |
| `--paper-2` | `#A9B4C0` | 補足 |
| `--muted` | `#6B7785` | ヒント・無効 |
| `--seam` | `#F2B54A` | フォーカス・選択・主ボタン・EXP |
| `--hp` | `#E5484D`（通常時の塗り `#E86A5A`、35% 未満で `--hp`） | HP |
| `--mp` | `#3FB8E8` | MP |
| `--ok` | `#5BD19A` | 成功・回復・戦闘ログ |
| `--party` | `#7FD1B9` | パーティチャット・味方 |
| `--global` | `#C9A7FF` | 全体チャット・希少度 |
| `--scrim` | `rgba(11,17,24,0.78)` | メニュー表示時の背景減光 |

寸法: 角丸 パネル 12〜20px / スロット 10〜12px / ピル 999px。基準解像度 1920×1080。
余白: 画面端 32px、パネル内 16〜48px、行間 28px（チャット）。

動き: 登場 300〜520ms・ease-out（`cubic-bezier(.16,1,.3,1)`）、退場 250〜300ms・ease-in-out。
継ぎ目の線は「中心から左右へ伸びる」描画を標準にする。`ReduceMotion` 設定がオンなら移動量 0・フェードのみ。

## 3. 文字

- 本文 `Noto Sans JP Regular`（`Assets/_Client/Fonts/NotoSansJP-Regular.otf`、既存）。
- 見出し・強調 `Noto Sans JP Bold`（`NotoSansJP-Bold.otf` を同フォルダへ追加。OFL。`OFL.txt` 既存）。
- UI Toolkit では `-unity-font-definition` に FontAsset（動的）を使う。FontAsset はランタイム生成でも資産でもよいが、日本語グリフが動的に追加されること。
- 文字サイズ（px @1080p）: 見出し 36–40 / ページ見出し 36 / 小見出し 19–22 / 本文 16–17 / ヒント 14–15 / キー表示 13。
- 字間: ロゴ `SEAMLESS` は広く（letter-spacing 0.5em 前後）、ラベル類は 0〜0.1em。

## 4. アーキテクチャ

### 4.1 配置

```
unity/Assets/_Client/Scripts/SeamlessUI/          (Seamless.Client アセンブリ内の新フォルダ)
  Core/        ClientUiMode, SeamlessUiRoot, SeamlessPanelFactory, SeamlessInputRouter, SeamlessMotion
  Frontend/    SeamlessFrontendPresenter, SeamlessLoginController(純ロジック)
  Hud/         各 HUD ビュー
  World/       ネームプレート・ダメージ数字
  Menu/        メニュー枠と各ページ
unity/Assets/_Client/Resources/SeamlessUI/
  SeamlessTheme.tss, SeamlessTokens.uss, *.uss, *.uxml
```

- ビューは UI Toolkit（ランタイム `UIDocument`）。PanelSettings はランタイム生成可
  （ScaleWithScreenSize, 1920×1080, match 0.5, theme = `SeamlessTheme.tss`）。
- 静的な骨組みは UXML、繰り返し要素（スロット・行・セル）は C# で生成する。見た目は USS に寄せ、C# で色やサイズを直書きしない（数値の状態＝バーの割合などは例外）。
- **ロジックとビューを分ける**。表示用の値の整形・状態遷移（例: クールダウン残り秒、チャットのフィルタ、ログイン状態）は UnityEngine 非依存の純 C# クラスにし、EditMode テストで検証する。

### 4.2 旧 UI との切り替え

`ClientUiMode`（静的）: 解決順は 起動引数 `-ui seamless|legacy` → 環境変数 `SEAMLESS_CLIENT_UI` → 既定値。
既定値は T1〜T8 の間 `Legacy`、T9 で `Seamless` に切り替える。

- ゲーム中: `ClientRuntimeFeatureInstaller.Install` で、Seamless 時は旧 HUD・旧メニュー（`CharacterMenuPage` 〜 `CommandMenuPresenter` の 13 行）の代わりに `SeamlessUiRoot` を 1 つ取り付ける。System 系・`ClientSettingsService`・`WorldInteractionPresenter` は両モード共通で残す。TradeProof 分岐は変更しない。
- フロントエンド: `FrontendSceneGenerator` が StartScene / LoginScene に
  「`LegacyFrontend`（非アクティブ、従来の `TitleScreenPresenter` を従来どおり設定）」と
  「`SeamlessFrontend`（`SeamlessFrontendPresenter`）」の 2 つを置く。`SeamlessFrontendPresenter.Awake` は Legacy 時に `LegacyFrontend` を有効化して自分を無効化する。
- ワールド UI: `ClientCombatSystem` / `ClientEntitySystem` のネームプレート・ダメージ数字の呼び出しを、Seamless 時は新実装へ振り分ける（1 か所の分岐関数に集約）。
- デバッグ系（`OfflineDebugPlayerBootstrap`・`TradeProofDemoRunner`）が参照する `TitleScreenPresenter.IsBlocking` 等は、モードに応じて新旧どちらかを見る小さな静的ファサード `FrontendBlocking` 経由に置き換える。

### 4.3 入力

- 旧 UI と同じ共有ゲート `HudInputGate` を使う: メニュー・ログイン等のモーダル表示中は `IsModalOpen = true`、チャット入力中は `IsComposingText = true`、ポインタが必要な間は `SetPointerRequired("seamless.<画面>", true)`。閉じたら必ず戻す（OnDisable/OnDestroy でも戻す）。
- キー: メニューは `ClientSettingId.MenuKey`（既定 Esc）で開閉。メニュー内は Q/E か左レールのクリックでページ切替、矢印キーで項目移動、Enter で決定、Esc で閉じる／戻る。チャットは Enter で入力開始・送信、Esc で取り消し。スキルは `SkillSlot1Key`〜`SkillSlot6Key`（旧 UI がスキル使用キーを処理していたなら新 UI でも `ClientSkillSystem.RequestUse` を呼ぶ。現在どこで処理されているかは UI 以外のコードを調べて判断し、二重発火させない）。
- IME: チャット入力は UI Toolkit の TextField を使い、変換中の Enter で送信しない。

### 4.4 設定の反映

`ClientSettingsService.SettingsChanged` を購読し、Interface / Accessibility の値を新 UI に反映する:
`HudScale`（HUD ルートの scale）、`HudOpacity`、`ShowPlayerNames`、`ShowDamageNumbers`、`ChatFontSize`、`ChatLogFilter`、`HighContrast`（文字に暗い縁取り）、`LargeText`（文字 1.2 倍）、`ReduceMotion`。
`LockHudLayout` / `ResetHudLayout`（配置編集）は新 UI v1 では未対応。設定ページでは無効表示＋「新 UI では未対応」の説明を出す。

## 5. 画面仕様（座標は 1920×1080 基準）

### 5.1 タイトル（StartScene）

- 背景はシーンのカメラ映像をそのまま使う（暗幕 `--ink` 42%）。
- 中央 y≈520 にロゴ `SEAMLESS`（Regular 132px、字間広め）、その下 y≈560 に継ぎ目の線（幅 880px、中央に 12px の菱形）、y≈618 に `境界のない世界へ`（30px `--paper-2`）。
- 下部 y≈900 に `Enter キーで始める`（明滅）。右下にビルド情報（`Application.version`・接続先）。
- 登場: 線が中央から伸び (0.3–1.2s) → ロゴが線から浮上 (0.9–1.7s) → 副題 → 案内。任意キー／クリックで LoginScene へ。
- `-autologin` 時はタイトルを出さずにゲームシーンへ進む（`FrontendSceneFlow.HasAutoLoginArgument`）。

### 5.2 ログイン（LoginScene）

- LoginScene はゲームシーンを加算ロードし（`FrontendSceneFlow.DedicatedLoginActive = true` の間は Client が自動ログインしない）、その映像の上にカードを出す。
- カード 560×540、中央、`--glass`、角丸 20、上辺に継ぎ目の線。見出し `ログイン`（Bold 40）、副題、右上に接続先チップ（緑点＋サーバー名）。
- 欄: ユーザー名 / パスワード（`••••`）。フォーカス中の欄の下辺に琥珀 3px の線。Tab で次の欄へ（線が移動する）。
- 主ボタン `出発する`（`--seam` 塗り、文字 `--ink`）、副操作 `新規登録`（テキストボタン）。`Client.StartSessionAsync(name, pass, SignIn|Register)` を呼ぶ。入力検証は `ClientLoginFlow.ValidateCredentials` を使う。
- 状態行（カード下）: スピナー＋`認証サーバーに接続中…` → 成功で `--ok` `接続しました`。失敗は `--hp` で理由を表示し、欄にフォーカスを戻す。
- 成功時: カードが横線へ畳まれ、その線が画面幅に広がって消える（約 0.9s）→ ログイン UI を閉じ、ゲームシーンを Active にして LoginScene をアンロード。

### 5.3 HUD

| 要素 | 位置 | 内容・データ源 |
|---|---|---|
| パーティ | 左上 (32,36) 幅 272 | 見出し `パーティ n/4`。各行 54px: リーダー菱形・名前(Bold 18)・職(14 `--muted`)・HP 6px・MP 4px。離席は 50% 透過。`ClientPartySystem.PartyChanged` |
| ゾーン情報 | 右上、ミニマップの左 (右揃え x=1672) | ゾーン名(Bold 26)、`ゾーン n　x, z`(15)、時刻・Ping(15 `--muted`)。`Client.CurrentZoneId`・`ZoneBindingApplied`・`PingMilliseconds` |
| ミニマップ | 右上 中心 (1790,136) 直径 196 | 円・方位目盛り・`N`、中心に自分の矢印（カメラ向き）、味方点 `--party`・敵点 `--hp`・クエスト目標の菱形 `--seam`。`NetworkEntityManager` の位置から相対表示（縮尺固定、半径 ~60m） |
| クエスト追跡 | 右 (1576,300) 幅 312 | `--glass-soft`。見出し `クエスト`＋区切り線。追跡中クエストは左に琥珀 3px の縦線。名前(Bold 19)・目標(16 `--paper-2`)、達成で `--ok`＋`完了`。`ClientQuestSystem` |
| チャット | 左下 (32,770) 500×262 | タブ `すべて/周囲/パーティ/全体/ログ`（選択タブ下に琥珀線）。行は種別色: 周囲 `--paper`・パーティ `--party`・全体 `--global`・システム `--paper-2`・戦闘/活動 `--ok`。最下段に入力行。新着で上へ押し出し。`ClientChatSystem.ChatReceived`・`SendChat` |
| 自キャラ | 下中央 x=714..1206 | 名前(Bold 22)＋`職　Lv n`、右端に `HP 現在 / 最大`。HP バー 10px（被弾時は白い残像が 0.4s 遅れて縮む）、MP バー 6px。`ClientStatusSystem.StatusChanged` |
| スキルバー | 下中央 y=930 | 72×72 のスロット 6 個（間隔 12）。左上にキー名、中央にスキルのアイコン文字。使用時は琥珀の枠が一瞬光り、93%→100% の押下アニメ。クールダウン中はグリフを 22% に沈め、下から減る暗幕＋中央に残り秒数(Bold 26)。`ClientSkillSystem.GetSlotSkill`・`GetDisplayRemainingCooldown` |
| EXP | 画面最下端 y=1074 高さ 6 | 画面幅いっぱいの琥珀線、右下に `EXP 68.4%`(14 `--muted`)。`Experience / ExperienceToNextLevel` |
| ゾーン通過バナー | 上中央 y=214 | ゾーンが変わったとき: 幅 1000 の継ぎ目の線が中央から伸び、ゾーン名(Bold 46)が線の上へ浮上、線の下に `ゾーン n　—　境界を越えました`。2.0s 保持して 0.6s で消える。読み込み画面は出さない |

スキルアイコンは画像がないため、当面はスキル名の先頭 1 文字（漢字）を表示する（`SkillIconGlyph` で上書き可能にする）。

### 5.4 ワールド UI

- ネームプレート: 敵の頭上。名前(Bold 19)＋`Lv n　·　種別`(14、敵は `#F29B9D`)、HP バー 180×6。`ShowPlayerNames` に従う。
- ダメージ数字: 通常 `--seam`(Bold 40)、会心 `#FFD37A`(Bold 48–52、上に `会心`)、被ダメージ `--hp`(30)、回復 `--ok`(22)。150%→100% で弾み、1.2s で 70px 上昇しつつ消える。`ShowDamageNumbers` に従う。
- 攻撃予告（Guardian telegraph）は既存の非 UI 表現のまま。

### 5.5 メニュー

- `MenuKey` で開閉。背景に `--scrim`、HUD は 20% まで減光。
- 左レール x=64 幅 300: `メニュー`（`--muted`）＋区切り線、項目 22px を 56px 間隔: キャラクター / バッグ / ショップ（近くに商人がいるときだけ）/ スキル / クエスト / パーティ / フレンド / ギルド / ハウジング / 設定。選択中は左に琥珀 3px の線＋琥珀 10% の面。
- 本体 (420,96) 1436×888、`--glass-deep`、角丸 18。ページ見出し(Bold 36) 左上、右上にページごとの要約（所持金・未使用 SP など）、右下に操作ヒント(15 `--muted`)。
- ページ切替: 旧ページ 300ms で左へ 40px 退場、新ページ右から 40px 登場。

| ページ | 内容 | データ源 |
|---|---|---|
| キャラクター | 左: 名前・職・Lv・EXP・攻撃力等の数値、職変更（`RequestClassChange`）。右: 装備 6 枠 | `ClientStatusSystem`, `ClientInventorySystem.GetEquipped` |
| バッグ | カテゴリタブ（すべて/装備/消耗品/素材）、8 列のセル 88×88（希少度の色線・個数）、右に詳細（名前・分類・数値・売値・説明・`装備する`/`使う`/`売却する`）、下に装備 6 枠。所持金を右上に琥珀で | `ClientInventorySystem`（`GetSlots`, `Gold`, 装備/使用/売却の要求 API） |
| ショップ | バッグと同じ構成で売買 | `ClientInventorySystem` の売買 API |
| スキル | ツリー（`TreeRow`/`TreeColumn`）。習得済み＝琥珀の塗り、習得可能＝琥珀の線（脈動）、未解放＝`--line` の線＋`Lv n`。右に詳細（名前・必要Lv・SP・再使用・説明・`習得する`）、下にショートカット 1–6（ドラッグまたは数字キーでセット）。右上に `未使用 SP n` | `ClientSkillSystem`（`GetOrderedSkills`, `RequestUnlock`, `RequestAssignSlot`, `GetLoadout`）、`UnspentSkillPoints` |
| クエスト | フィルタ（すべて/受注可/進行中/完了）、一覧＋詳細、受注・報告・追跡 | `ClientQuestSystem`, `ClientQuestJournal` |
| パーティ | メンバー一覧（HP/MP・職）、招待候補（`RequestCandidates`）、招待への応答、離脱・除名 | `ClientPartySystem` |
| フレンド | 一覧（オンライン状態）、申請・承認・削除 | `ClientFriendSystem` |
| ギルド | 所属・メンバー・操作 | `ClientGuildSystem` |
| ハウジング | 部屋の状態と操作 | `HousingClientSystem` |
| 設定 | 上部にカテゴリのタブ（`ClientSettingCategory` 順）、行は種類別の部品（トグル・選択・スライダー・解像度・キー割当・アクション）＋右に説明。`ClientSettingsCatalog` からデータ駆動で生成し、`BeginEdit`/`Preview`/`Commit`/`Rollback` に従う。`RequiresRestart` は注記 | `ClientSettingsService`, `ClientSettingsCatalog` |

各ページで要求 API が存在しない操作は作らない（ボタンを出さない）。

## 6. 範囲外（v1）

- `WorldInteractionPresenter`・管理者コンソール・`TradeProofOverlay`・`NetworkDiagnosticsHud`・デバッグランナーの画面は旧実装のまま（両モードで動くこと）。
- HUD 配置編集（ドラッグ）。
- スキル・アイテムのアイコン画像（文字で代替）。

## 7. 作業分解（1 タスク = 1 コミット）

| # | 内容 | 受け入れ条件 |
|---|---|---|
| T1 | 基盤: `ClientUiMode`、`SeamlessUiRoot`、PanelSettings・テーマ・トークン USS・フォント（Bold 追加）、入力ゲート連携、インストーラの分岐 | Legacy 既定で既存 EditMode テストが全件成功。`-ui seamless` で空の HUD ルートが表示され、旧 HUD が付かない。`ClientUiMode` の解決順テスト |
| T2 | フロントエンド: タイトル・ログイン、ジェネレータ変更、`FrontendBlocking` | 両モードで StartScene→LoginScene→ゲームへ進める。ログイン状態遷移の純ロジックテスト。`FrontendSceneTests` を新構成に合わせて更新 |
| T3 | HUD 1: 自キャラ・スキルバー・EXP・ゾーン情報・ミニマップ・ゾーン通過バナー | 表示値の整形ロジックのテスト（HP 割合・クールダウン秒・EXP%・ゾーン変化検出） |
| T4 | HUD 2: パーティ・クエスト追跡・チャット（入力・タブ・IME） | チャットのフィルタ／行上限のテスト。入力中に移動しない |
| T5 | ワールド UI: ネームプレート・ダメージ数字（呼び出しの分岐） | Legacy 時は旧実装が呼ばれることのテスト |
| T6 | メニュー枠＋キャラクター・バッグ・ショップ・スキル | ページ切替・選択移動のロジックテスト |
| T7 | クエスト・パーティ・フレンド・ギルド・ハウジング | 各ビューモデルのテスト |
| T8 | 設定ページ＋ Interface/Accessibility 設定の反映 | カタログ全項目が行として生成されるテスト |
| T9 | 既定を Seamless に切替、ドキュメント更新、全テスト | EditMode 全件成功、クライアントビルド成功 |

各タスクの検証: `dotnet build unity/Seamless.Client.csproj`（数秒）→ 関連 EditMode テスト。Unity Editor が開いている場合は ParrelSync クローンで batchmode 実行。
