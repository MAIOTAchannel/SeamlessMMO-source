# 制御パネル: 起動引数の追加と実行場所まわりの残修正 (2026-09-24)

前提: [control-panel-placement_20260924.md](control-panel-placement_20260924.md)（develop 028828c1）。

## A. 起動引数の追加（新機能）

### 操作（ユーザー要望）

ZoneServer の各シーン行と Client 行で、次の順に操作する。

1. 選択肢から引数を選ぶ。
2. 「追加」を押すと、その引数の項目が行に追加される。
3. 追加した項目の値（数値など）を変更する。

- 項目ごとに削除ボタン（×）を付ける。
- 同じ引数は1行に1つまで。追加済みの引数は選択肢から外すか、無効にする。

### 引数カタログ（サーバー側で定義、この表以外は受け付けない）

| 引数 | 対象 | 型 | 既定値 | 範囲 | 由来 |
|---|---|---|---|---|---|
| `-metricsPort` | ZoneServer | 整数 | 11000 | 1〜65535 | `Server.cs` |
| `-metricsDisabled` | ZoneServer | フラグ（値なし） | – | – | `Server.cs` |
| `-framePhaseDetail` | ZoneServer | フラグ | – | – | `ZoneServerMetrics.cs` |
| `-zoneOriginX` / `-zoneOriginY` / `-zoneOriginZ` | ZoneServer | 数値（小数可、有限値） | 0 | ±1e9 | `ServerZoneCoordinateOrigin.cs` |
| `-screen-width` | Client（Player のみ） | 整数 | 1280 | 320〜7680 | Unity 標準 |
| `-screen-height` | Client（Player のみ） | 整数 | 720 | 240〜4320 | Unity 標準 |
| `-screen-fullscreen` | Client（Player のみ） | 整数 0/1 | 0 | 0〜1 | Unity 標準 |
| `-monitor` | Client（Player のみ） | 整数 | 1 | 1〜8 | Unity 標準 |
| `-ui` | Client | 選択（`legacy` / `seamless`） | seamless | – | `ClientUiMode.cs` |

- UI には日本語の説明を併記する（例: 「メトリクス HTTP ポート」「ウィンドウ幅」）。
- パネルが自動で渡す引数（`-zonePort` `-zoneIntId` `-zoneScene` `-initialZoneName` `-gateway` `-logFile` `-batchmode` `-nographics` `-projectPath` `-executeMethod`）は候補に出さない。
- 秘密値（`-connectionKey` `-serverSecret` `-password` `-username` `-authServer` など）も候補に出さない。
- 「Player のみ」の引数は、Editor で起動するときには渡さない（UI では「Editor では無視」と表示）。

### 適用

- 起動時に、行（`zone:<scene>` または `client`）に保存した引数を、パネルの既定の引数の後ろへ追加する。
- パネルの既定の引数と同じ名前の引数は、既定値を置き換える。例: Client の既定 `-screen-width 640` は、ユーザーが指定した値に置き換わる。重複しては渡さない。
- 各値はサーバー側で型・範囲を再検証し、`spawn` の引数配列に1要素ずつ渡す（シェルを経由しない）。
- `-metricsPort` を指定した ZoneServer 行で複数台を起動すると、2台目以降でポートが衝突する。UI に注意を表示する。自動の連番化はしない。
- 対象は「このPC」で起動する経路だけ。Docker Compose の ZoneServer には適用しない（行に「Docker では無効」と表示）。

### 保存

- `tools/control-panel/launch-args.json` に `{ "<catalog key>": [{ "name": "-metricsPort", "value": "11000" }, ...] }` の形で保存し、`.gitignore` に追加する。
- パネル起動時に読み込み、カタログにない引数や不正な値は捨てて警告ログを出す。ファイルが無い・壊れている場合は空として扱う（起動は失敗させない）。
- 書き込みは一時ファイルに書いてから rename する。

### API

- `GET /api/launch-args/catalog`: 引数カタログを返す。
- カタログ項目には `launchArgs`（その行に保存された引数の配列）を含める。
- `POST /api/launch-args { key, args: [{name, value}], target }`: 行の引数を丸ごと置き換える。
  - 検証: key は ZoneServer シーン行か `client`。引数はカタログにあり対象が一致し、値は型・範囲どおり。重複なし。
  - 稼働中の行も変更してよい（次回の起動から有効）。起動処理中は placement と同じく 409 にする。
  - stale target の拒否（`rejectStaleTarget`）も行う。
- UI の値入力は、変更のたびに POST しない。blur または Enter で確定し、失敗時は元の値へ戻す。
- SSE のカタログ更新で入力中の値が消えないようにする。既存のフォーカス保護と同じ考え方。

## B. 実行場所まわりの残修正（Ops レビューの非ブロッキング指摘）

1. **全ゾーン起動で稼働中のシーンを飛ばす**: 「配置済みの全ゾーンを起動」（`launchConfiguredZones`）は、稼働中のシーンを「稼働中のためスキップ」として飛ばす。
2. **zoneserver の Compose 操作に profile を付ける**: `zoneserver` サービスへの Compose 操作（`up -d zoneserver`、`stop zoneserver`、`restart zoneserver`）には `--profile zoneserver` を付ける。状態取得の `compose ps -a` にも付け、profile 付きのサービスを検出できるようにする。スタック全体の `up -d`（Docker 全起動）には付けない（zoneserver まで起動しないため）。
3. **明示モードの zone:\*all は「起動しない」「Docker」を飛ばす（L4）**: 旧 API の明示 `launchMode` による `zone:*all` は、配置が「起動しない」または「Docker Compose」のシーンを飛ばす。このPC の配置のシーンは、指定されたモード（player / editor）で起動する。既存テストの期待値も更新する。
4. **docker / k3s でもデバッグ一括起動を押せるようにする（L5）**: docker / k3s のときも「デバッグ一括起動（差分）」ボタンを表示する。「全起動」は local のときだけ表示する（現行どおり）。
5. **カタログ取得の重複を減らす（L6）**: `getCatalogItem(key, catalog)` で既存のカタログを渡せるようにする。1回の一括停止や `stopKind` の中では、カタログを1回だけ作って使い回す。`launchConfiguredZones` の各シーンの読み直しは、正確さのため現状のまま残す。
6. **シーン未ビルドの仮行の表示**: `zone:*` 仮行の操作欄は、無効な「起動しない」ボタンではなく「シーン未ビルド（先にビルドしてください）」と表示する。

## 検証

- `node --check` と全テスト（`node --test tools/control-panel/*.test.js tools/control-panel/tests/*.test.js`）が通ること。
- 追加するテスト。既存の `tests/placement.test.js` と同じく、server.js の実関数を vm で抜き出して検証する。
  - 引数カタログの検証（未知の引数、対象違い、範囲外、重複、Player 限定の引数を Editor で除外）。
  - 既定の引数との置き換え（`-screen-width` が重複しない）。
  - 保存ファイルの読み込み（不正な値を捨てる、壊れたファイルは空扱い）と、原子的な書き込み。
  - B-1・B-3 の挙動と、B-2 の引数構築。
- ブラウザーでの表示確認: 選択 → 追加 → 値の変更 → 保存 → パネル再起動後も残る、の一連の流れを確かめる。
