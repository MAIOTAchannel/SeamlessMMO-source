# クライアント UI「Frost」設計書

作成: 2026-11-19　状態: 実装済み（方針はユーザー了承済み 2026-11-19）　ブランチ: `MAIOTAchannel/jellyfish`

置き換える対象: 旧 UI（`_Client/Scripts/UI/**`、uGUI＋TMP、既定）と Seamless UI（`_Client/Scripts/SeamlessUI/**`、UI Toolkit、タイトルとログインのみ）。
両方を Frost に置き換え、最後に削除する。

土台: `docs/concepts/avatar-menu/`（2026-09-24 にユーザー確認済みのメニュー案）。完成見本のモックは
`docs/concepts/frost-ui/frost-extend.html`（タイトル・HUD・キャラクター・バッグ）。

## 0. 守ること

- **今のゲームにある項目だけ**を表示する。新しい機能・画面・数値を足さない（第2通貨、ハウジング、ミニマップ、ターゲット枠、自分の名前の常時表示は無い）。
- 振る舞い（何を表示し何を呼ぶか）は旧 UI の該当ファイルとシステムから読み取る。見た目と配置は本書に従う。
- AI 生成っぽい意匠を使わない: 絵文字アイコン、見出しごとの英字の大文字ラベル、◇などの飾り記号の多用、
  同じ角丸パネルの繰り返し、パネル上辺のグラデーション線、「・」でつないだ説明文、数字だけ別の機械的な書体。
- 操作はボタンを並べるより **キー表示**（`[F] 装備`）を基本にする。マウスでも押せるようにはする。

## 1. 見た目の言語

| 場面 | 見た目 |
|---|---|
| メニュー | ワールドを隠し、霧の朝の空間にアバターが立つ。上に `Q ◀ タブ ▶ E`、右に画面端から溶け込む白い面（角丸カードにしない）。装備枠はアバターの左 |
| HUD | 枠を描かない。白い文字に影を付けてワールドへ直接置く。白い面を使うのは操作を求めるもの（採取の表示、招待、チャットの入力）だけ |
| タイトル・ログイン | 霧の朝の空。「はじめる」で右から白い面が溶けて入り、そこでログイン |

## 2. トークン（`FrostTokens.uss` の `:root`）

| トークン | 値 | 用途 |
|---|---|---|
| `--frost-glass` | `rgba(246,249,252,0.88)` | 白い面 |
| `--frost-paper` | `#FFFFFF` | 入力欄、詳細カード |
| `--frost-ink` | `#1B2A3D` | 本文 |
| `--frost-ink-2` | `#4B5C71` | 補足 |
| `--frost-ink-3` | `#7F8EA0` | ヒント・無効（情報を載せない） |
| `--frost-line` | `rgba(27,42,61,0.12)` | 区切り、行の縞 `rgba(27,42,61,0.05)` |
| `--frost-accent` | `#1C95D4` | 選択・フォーカス・タブの下線・EXP（メニュー） |
| `--frost-hp` / `--frost-hp-low` | `#3FA45B` / `#D9473F` | HP（35% 未満で low） |
| `--frost-mp` | `#2F7FD0` | MP |
| `--frost-exp-hud` | `#FFE08A` | HUD の EXP、ダメージ数字 |
| `--frost-ok` / `--frost-warn` | `#2E7D46` / `#9A6A12` | 使用可・上がる値 / 取得可 |
| `--frost-tile` | `#2B3D55 → #1A2638` | 装備・アイテムの暗いタイル（分類で色味を変える: 消耗品 `#4A2A33`、素材 `#2C4436`） |
| 空 | `#8FA3B9 → #B7C5D4 → #D9E1EA` | メニューとタイトルの背景（上から下） |

HUD の文字の影: `text-shadow: 0 0 2px rgba(0,0,0,.9)`。明るい空の上でも読めること（W2 のスクリーンショットで確認）。
文字は Noto Sans JP（既存の UITK 用 FontAsset）だけ。見出し 46px/900、本文 18px、補足 14px（1080p 基準）。数字は等幅数字。

## 3. 配置（1920×1080 基準、フレックスで四隅・端に寄せる）

### 3.1 HUD（今と同じ配置）
- 左上: 追跡中のクエスト（題名＋状態、目的ごとの進捗。達成済みは打消し線、目的地）。`J` で表示切替。
- 右上: パーティ（名前、職、HP の細いバー、HP/MP の数値、リーダー表示）。招待が来たら下に白い面で「{id} からパーティ招待　[Y] 承諾　[N] 辞退」。`P` で切替。
- 左下: チャット（タブ 周囲／パーティ／全体、ゾーン名と「表示: すべて」、行、入力は白い面）。`C` で切替。送信者名の色: パーティ `#9FD8FF`、全体 `#FFC58A`、システム `#FFE7A8`、ログは薄く。
- 下中央: Lv と EXP の細線、HP（太）、MP（細）。その下にスキル6枠（白い円、漢字1文字、キー、名前。クールダウンは扇形で暗くし「3.2秒」）。空き枠は半透明で「未設定」。
- 右下: 通信診断（設定で表示時のみ、文字だけ）。
- ワールド: 敵の名札（名前、Lv、細い HP バー）、ダメージ数字、依頼人の看板、採取の表示 `[E] 薬草を採取`（白い面）。

### 3.2 メニュー（Esc で開閉、Q/E でタブ、↑↓ で項目、Enter 決定、Esc 戻る）
タブは今の11項目: キャラクター・バッグ・クエスト・パーティ・フレンド・ギルド・スキルツリー・スキル入替・図鑑・UI配置編集・設定。右上に所持金。右下にキー表示。

- **キャラクター**: 左にアバター（ドラッグで回転）と装備枠 武器・頭・胴。右の面に 職名（大）、Lv、EXP バーと数値、ステータス（最大HP・最大MP・攻撃力・防御）、職の切替、スキル枠6つ（白い円）、スキル一覧（状態: 使用可／Npt で取得／LvN で解放、再使用秒数）。
- **バッグ**: アバターはそのまま（寄りのカメラ）。右の面に 分類アイコン（すべて・装備・消耗品・素材）と所持種類数、並び順（名前・個数・カテゴリ、昇降）、6列のアイコン格子（個数、装備中は E）、選んだ品の詳細（名前、分類と部位、防御の増減、所持数と1スタックの上限、現在の装備、`[F] 装備`／`[F] 使う`、`Shift+クリック 捨てる`）。装備候補を選ぶとアバター横に「防御 12 → 20」。
- **その他のページ**（クエスト・パーティ・フレンド・ギルド・スキルツリー・スキル入替・図鑑・UI配置編集・設定）: 同じ枠で、右の面の中身を旧ページの項目どおりに並べる。アバターは引きのカメラか非表示（ページで決める）。
- **ショップ**（NPC から開く別画面）と **確認ダイアログ**: 画面中央の白い面。フォーカスを閉じ込める。

### 3.3 タイトル・ログイン
左に「Seamless MMO」（紺、110px/900）と副題、その下に はじめる／終了。右から白い面: 見出し「ログイン」、ユーザー名、パスワード、状態行（くるくる＋文言）、`[Enter] ログイン　[N] 新規登録　[Esc] 戻る`。左下に版と接続先。

## 4. アーキテクチャ

```
Assets/_Client/Resources/FrostUI/
  FrostTokens.uss  FrostBase.uss  FrostTheme.tss
  Frontend/  Hud/  Menu/（MenuShell + Pages/<Page>）  Overlay/  World/   … UXML と USS
  Icons/     アイテムアイコン PNG（docs/concepts/avatar-menu/icons から複製）
Assets/_Client/Scripts/FrostUI/
  Core/      FrostUiRoot, FrostPanelFactory, ScreenStack, SafeAreaInsetter, FrostInputGate, FrostText
  Elements/  FrostBar, FrostSkillOrb, FrostItemTile, FrostTabs, FrostSkyBackground（Painter2D）, FrostAvatarView
  Frontend/ Hud/ World/ Menu/ Overlay/   Presenter と UnityEngine 非依存の ViewModel
```

- `UIDocument` は1つ。PanelSettings は実行時に作る（Scale With Screen Size、1920×1080、Match 0.5）。テーマは `FrostTheme.tss`（Unity 既定テーマは参照しない）。
- 層: `world` → `hud` → `menu` → `overlay` → `debug`。セーフエリアは `hud`・`menu`・`overlay` に padding で反映（解像度変更時のみ再計算）。
- 画面はスタックで管理（push/pop、最上位だけ入力、pop で直前のフォーカスへ戻る）。状態を bool の組合せで持たない。
- 開いた画面は必ず1要素に `Focus()`。ゲームパッドでも全画面を操作できること（UITK の UI アクションを使う）。
- `HudInputGate` は残し、`FrostInputGate` から更新する（モーダル中・チャット入力中・ポインタ要求）。閉じたら必ず戻す。
- HUD はシステムのイベントを購読し、接続時に一度だけ現在値を反映する。イベントがない値は差分のときだけ DOM を触る。
- **アバター**: `CharacterPreviewRenderer` は uGUI（RawImage/TMP）依存。RenderTexture を作って回転・ズームする部分を UI 非依存に分け、
  `FrostAvatarView`（UITK の VisualElement に RenderTexture を表示し、ドラッグで回転）から使う。ページごとにカメラ距離を変える。
- **アイコン**: アイテム ID → アイコン名の対応表（`FrostItemIcons`）。対応がない品は暗いタイルに漢字1文字（品名の先頭）で代替。
- インラインスタイル（`element.style.*`、UXML の `style=`）は使わず USS クラスで切り替える（値で幅が変わるバーの塗りだけ例外）。
- 文字列は `FrostText` に集める。

### 4.1 切り替えと削除
- `ClientUiKind` に `Frost` を追加（`-ui frost`）。F1〜F10 の間は既定 `Legacy` のまま。
- F11 で既定を `Frost` にし、旧 UI・Seamless・モード切替を削除。他から呼ばれる API（`TitleScreenPresenter.IsBlocking`・`DismissForOfflineDebug()`・
  `DismissForAuthenticatedTradeProof()`、`FrontendBlocking.IsBlocking`、設定反映の口）は同じ意味の API を Frost 側に用意して呼び出し元を付け替えてから消す。

## 5. 作業分解（1 タスク = 1 コミット、各タスクで EditMode テストを通す）

| タスク | 内容 | テスト |
|---|---|---|
| F0 | トークン・Base USS・TSS・Core・Elements・`ClientUiKind.Frost`・アイコン取り込み | スタックとフォーカス復帰、セーフエリア計算、バーの値→表示、モード解決 |
| F1 | タイトル・ログイン | 既存 `SeamlessLoginControllerTests` 相当 |
| F2 | HUD: ステータス・スキル6枠・パーティ・招待 | HP 危険域、クールダウン表示の ViewModel |
| F3 | HUD: チャット（IME の Enter は `ChatImeKeyGuard` を流用） | フィルタ・入力 |
| F4 | HUD: クエスト追跡・採取の表示・通信診断 | `AdventureTrailUiPresentationTests`・`ClientCanonicalGatherUiTests` 相当 |
| F5 | ワールド: 名札・ダメージ数字・依頼人の看板 | 表示数の上限と使い回し |
| F6 | メニュー枠・アバター・キャラクター | `CharacterMenuPageTests` 相当 |
| F7 | バッグ・ショップ | `EquipmentListViewModelTests` ほか |
| F8 | クエスト・パーティ・フレンド・ギルド・スキルツリー・スキル入替・図鑑 | `PartyMenuPageTests`・`GuildMenuPageTests` 相当 |
| F9 | 設定・UI配置編集・確認ダイアログ | `ClientMenuSettingsTests`・`HudLayoutLockTests` 相当 |
| F10 | モバイル操作・デバッグ表示（`TradeProofOverlay` は対象外） | セーフエリア |
| F11 | 既定切替、旧 UI と Seamless の削除、テスト整理、本書を「実装済み」に | EditMode 全件 |

完了条件（各タスク）: EditMode 全件成功、Console に USS/UXML の警告なし。F11 で 1280×720・2560×1080・1080×2340 のスクリーンショットとゲームパッド操作をユーザーが確認。
