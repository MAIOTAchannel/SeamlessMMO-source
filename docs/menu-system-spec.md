# メニュー（設定）システム仕様

最終確認: 2026-12-04（develop 6876b29f）

> Item・Inventory・Status・Menu・Equipment・Skill・Shop・Guild・Quest管理画面のうち、
> 第3弾として実装したメニューを、ローカル設定カタログで拡張した成果物。
>
> 現行画面: Frost UI Toolkit の統合メニュー／設定ページ。

---

## 1. 目的とスコープ

- **ゴール**: 設定ページから表示・描画・音声・操作・キー・カメラ・UI・通信・補助・システムの
  ローカル設定を編集する。設定は編集中にプレビューし、保存操作で PlayerPrefs へ確定する。`ClientSettingsService.BeginEdit` / `Commit` と取消によって編集を管理する。
- **他システムとの違い**: Quest/Party/Chat/Inventory/Status はすべて**アカウントに紐づく
  永続状態**のため Gateway が持つが、メニューの内容（音量・受信範囲）は**そのマシン・その
  インストールに紐づくローカル設定**であり、ゾーンを跨ぐ／アカウントを跨ぐ必要が無い。
  そのため本仕様には **Gateway 側の実装が無く、制御パケットも追加しない**（`_Client` のみで完結）。
- **スコープ外**: Gateway 側のアカウント管理（パスワード変更等）と、プロジェクトにまだ存在しない
  ネームプレート・ダメージ数値・音声素材そのものの制作。これらは対象UI/AudioSourceへマーカーを
  付けることで、生成された時点から保存済み設定が即時反映される。

---

## 2. 既存資産の再利用

- `Client.SetPlayerInterestSettings(visibilityDistance, maxOtherPlayers)`
  （`unity/Assets/_Client/Scripts/Client.cs`）は以前から実装済みで、`PlayerPrefs` にも保存するが、
  呼び出す UI が存在しなかった。本仕様がその UI になる。
- マスター音量は `AudioListener.volume`、BGM・SE・UI・ボイス音量は分類済み `AudioSource` の
  基準音量へ倍率として反映する。マーカーが無い音源はloopをBGM、それ以外をSEとして扱う。
- 描画設定は品質レベルに紐づくURPアセットとシーンのVolume Profileを実行時に複製して反映する。
  共有アセットを直接変更せず、終了時は元の参照へ戻す。

---

## 3. 設定値とロジック

`ClientMenuSettings`（`unity/Assets/_Client/Scripts/System/ClientMenuSettings.cs`）は
`MonoBehaviour` ではないプレーンな C# クラスとして、クランプ・加減算のロジックだけを持つ
（Unity のライフサイクルに依存せず単体テストできるようにするため）。

| 設定 | 範囲 | 初期値 | 増減幅 |
|------|------|--------|--------|
| 音量（MasterVolume） | 0.0〜1.0 | 1.0 | ±0.1 |
| 受信距離（VisibilityDistance） | 10〜300 | `Client` の既定値 | ±10 |
| 最大受信人数（MaxOtherPlayers） | 0〜128 | `Client` の既定値 | ±4 |

`ClientSettingsCatalog` が項目ID・入力種別・範囲・説明・PlayerPrefsキーを一元管理する。
`ClientMenuSettings` は既存の強い型のAPIを保ったまま、`GetValue` / `SetValue` / `Adjust` で
カタログ項目を扱う。`ClientSettingsService` が保存と反映を担当する。

---

## 4. フロント

- 現行UIは `unity/Assets/_Client/Scripts/FrostUI/Menu/FrostMenuShellPresenter.cs` と `FrostSettingsPage.cs`。UI Toolkit の設定カテゴリ・行・保存／戻す操作を構築する。
- `Esc` の使用は `FrostChatHudPresenter` が入力中にだけ「取消」として使っているため、
  メニュー側は `HudInputGate.IsComposingText` を確認し、チャット入力中は反応しない
  （既存の衝突回避規約と同じ）。

| キー | 動作 |
|------|------|
| 割当済みメニューキー（既定 `Esc`） | メニューの表示切替（チャット入力中は無効） |
| `↑` / `↓` | 現在カテゴリ内の項目を選択 |
| `←` / `→` / `Enter` | 選択項目の値を変更または操作を実行 |
| `PageUp` / `PageDown` | 設定カテゴリを切替 |

`FrostSettingsPage` は保存を F、変更を戻す操作を X に割り当てる。未保存状態での離脱と終了には確認ダイアログを使う。統合メニューのタブ切替は Q / E。

---

## 5. 検証項目

1. カタログの ID が一意で、全10カテゴリが空でなく、45項目以上ある。
2. Slider / Choice / Action の範囲・型が整合する。
3. 汎用値のクランプ・巡回と既存 `ClientMenuSettings` API の互換を確認する。
4. 解像度候補、重い描画反映判定、カテゴリ先頭行の動的生成を確認する。
5. mipmap・AA・影品質、音声分類、キーpath、自動前進、可視性マーカーのpure helperを確認する。

実装済みの自動テスト:

| 対象 | 置き場所 | 実行方法 |
|------|---------|---------|
| モデル互換 | `unity/Assets/Tests/EditMode/ClientMenuSettingsTests.cs` | Unity EditMode |
| カタログ・汎用モデル | `unity/Assets/Tests/EditMode/ClientSettingsCatalogTests.cs` | Unity EditMode |
| サービス・カテゴリUI | `unity/Assets/Tests/EditMode/ClientSettingsServiceTests.cs` | Unity EditMode |

Gateway 側の実装が無いため `backend/gateway/GatewayServer.Tests` に対応するテストは無い。

### 実機での確認手順（本セッションでは未実施）

1. クライアントを起動し、既定 `Esc` でメニューを開く。
2. 全カテゴリをクリックし、上下選択・左右変更・説明表示を確認する。
3. 影・AA・描画倍率・ポスト処理・音量・表示距離・カメラ距離・スキルバーキーを変更し、即時反映を確認する。
4. 再起動後に設定が維持されることを確認する。

---

## 6. ランタイム反映

- 描画設定はURPアセットとVolume Profileをランタイム複製し、影・AA・描画倍率・LOD・
  texture mipmap/streaming・ポスト処理へ反映する。共有アセットは変更しない。
- 音量はAudioSourceのマーカー（未指定はloopでBGM、それ以外はSE）へ、HUD設定は動的Canvas/Textへ反映する。
- HUD配置の固定を解除すると、ステータス・クエスト・パーティ・チャット・通信診断・スキルバーを画面内でドラッグできる。配置は端末へ保存し、設定画面から一括初期化できる。
- PlayerInputの移動・ジャンプ・ダッシュ・調べる操作へキーバインドを上書きし、自動前進と切替ダッシュを入力側で解決する。
- リモート移動補間、接続・Ping診断HUD、チャット文字、高コントラスト、大きい文字、画面揺れを各コンシューマーへ反映する。
- ネームプレート・ダメージ数値は `ClientSettingVisibilityTarget` を対象ルートへ付けることで表示設定へ登録する。

## 現行確認の範囲

`FrostSettingsPage` は `IFrostSaveableMenuPage` を実装し、未保存変更をメニューへ通知する。旧HUDの「変更すれば直ちに永続保存」「同じ終了項目を2回実行」は現行の操作契約ではない。`FrostSettingsAndLayoutTests.cs` が関連試験。

上記の旧カタログの個別範囲・描画反映一覧（未確認: 全項目の実行時反映を本更新では再実測していない）。文書の「実機での確認手順」は検証予定であり、今回の実行成功記録ではない。
