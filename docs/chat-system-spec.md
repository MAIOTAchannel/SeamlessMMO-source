# チャットシステム設計

最終確認: 2026-12-04（develop 6876b29f）

> ガントチャート 57 番「チャットシステムの設計」の成果物。58 番（実装）と 60 番（検証修正）は本書を正とする。
>
> 現行実装: C++ Gateway / Frost UI（末尾に照合根拠と未確認事項）。

---

## 1. 目的とスコープ

- **ゴール**: プレイヤー同士が文字で会話できるようにする。あわせて、
  **ゾーンが分かれていても届く経路**（全体・パーティ）と、**ゾーン内に閉じる経路**（周囲）を作り分け、
  シームレスサーバーの構造を会話の届き方として体感できるようにする。
- **前提**: Gateway が全セッションの `UserId` / `CurrentZoneId` / パーティ編成を把握している
  （docs/quest-system-spec.md 第 2 章、docs/party-system-spec.md 第 2 章と同じ根拠）。
- **スコープ外**: 個人宛（ウィスパー）、ギルド、チャットログの永続化、スタンプ、翻訳、
  本格的な不適切語フィルタ。

### 対象ガント番号

| 番号 | タスク | 本書の対応章 |
|------|--------|--------------|
| 57 | チャットシステムの設計 | 本書全体 |
| 58 | チャットシステムの実装 | 3〜6 章 |
| 60 | チャットシステムの検証修正 | 7 章（検証で洗い出す） |

---

## 2. 配置の判断

**Gateway に置く**。クエスト・パーティと同じ理由に加え、チャット固有の理由がある。

- 「周囲」チャットの宛先はゾーン単位だが、**ゾーンサーバーを経由させる必要がない**。
  Gateway は各セッションの現在ゾーンを持っているので、そこで宛先を決めれば 1 往復で済む。
- ゾーンをまたぐ経路（全体・パーティ）は、そもそもゾーンサーバーには実装できない。
- 結果として、**ゾーンサーバー側の変更はゼロ**。

```
[Client A] ──ChatSendRequestPacket(channel, text)──> [Gateway]
                                                        │ C++ social_chat（検証・整形・宛先決定）
                                                        ▼
                                            ChatMessagePacket を宛先セッションへ
                                            （Say=同一ゾーン / Party=編成 / Global=全員）
```

---

## 3. チャンネル

| チャンネル | 値 | 宛先 | 用途 |
|-----------|----|------|------|
| `Say` | 0 | **同じzone managerに所属する全員**（自分を含む） | 近くの相手との会話。ゾーンをまたぐと届かない |
| `Party` | 1 | 自分の所属パーティ全員 | 別ゾーンにいても届く |
| `Global` | 2 | 接続中の全員 | 検証・告知用 |

- `Say` は空でない `current_zone_manager_id` の一致で判定する。距離では絞らない。
  ゾーンのルーティング上の所属を会話の届く単位に使い、表示名の一致だけでは決めない。
- `Party` をパーティ未所属で送った場合は、本人にだけシステムメッセージを返す。

---

## 4. 検証と制限

送信を受け付ける前に Gateway が検査する。**クライアント側の制限は表示上の補助でしかなく、
判定は必ずサーバーで行う**。

| 項目 | 値 | 逸脱時の扱い |
|------|----|-------------|
| 最大文字数 | UTF-16 200単位 | 超過分を切り捨てて送信（拒否はしない） |
| 空文字・空白のみ | — | 破棄。宛先には届けない |
| 制御文字 | — | 除去（CR / LF / Tabはスペースへ置換） |
| 連投制限 | 1 秒あたり 3 通まで | 超過分は破棄し、本人にだけシステムメッセージを返す |

- 制御文字の除去は、受信側の表示崩れと将来のログ汚染を避けるため。
- 連投制限はユーザー単位（`UserId`）で数える。切断・再接続で回避されないようにする。

---

## 5. パケット一覧

すべて**制御チャンネル**・グローバル名前空間。クエスト・パーティと同じ規約に従う。

| パケット | 方向 | 用途 |
|---------|------|------|
| `ChatSendRequestPacket` | C→GW | 送信要求（Channel, Text） |
| `ChatMessagePacket` | GW→C | 配信（Channel, SenderUserId, SenderDisplayName, Text, ZoneName, IsSystem） |

- `ZoneName` は送信者がいたゾーン。`Say` がどの範囲に届いたのかを画面上で確認できるようにする。
- `IsSystem = true` はサーバー発の通知（連投制限や送信失敗の理由）。`SenderUserId` は空。
- 送信者本人にも同じ `ChatMessagePacket` を返す。**クライアントは自分の発言をローカルに追加しない**
  （順序と内容をサーバー配信に一本化するため）。

---

## 6. フロント

- 現行表示はUI Toolkitの `unity/Assets/_Client/Scripts/FrostUI/Hud/FrostChatHudPresenter.cs` と `FrostChatViewModel.cs`。
- 入力は uGUI の `InputField` ではなく `Keyboard.onTextInput` から直接組み立てる。
  `InputField` は EventSystem と入力モジュールをシーンへ持ち込む必要があり、
  「シーンを手編集しない」既存規約と噛み合わないため。

| キー | 動作 |
|------|------|
| `Enter` | 入力欄を開く / 送信して閉じる |
| `Esc` | 入力欄を閉じる（送信しない） |
| `Tab` | 入力欄が開いている間、チャンネルを Say → Party → Global の順に切替 |
| `C` | チャットログの表示 / 非表示 |

- 表示は直近 **30 件**。チャンネルごとに色を変えて、届く範囲の違いを一目で分かるようにする。
- 入力欄が開いている間は、統合メニューなど他HUDのキー操作を無効化する。
  そうしないと文字入力がそのままショートカットとして誤爆する。

---

## 7. 検証項目（60 番の起点）

自動テストで固定するもの:

1. 空文字・空白のみのメッセージは配信されない。
2. 200 文字を超えるメッセージは切り詰められて配信される。
3. 制御文字が除去される（改行はスペースになる）。
4. `Say` は同じゾーンのセッションにだけ届き、別ゾーンには届かない。
5. `Party` は別ゾーンにいるメンバーにも届く。
6. `Party` をパーティ未所属で送ると、本人にだけシステムメッセージが返る。
7. `Global` は全セッションへ届く。
8. 1 秒あたり 3 通を超える連投は破棄され、本人にだけシステムメッセージが返る。
9. 送信者本人にも自分の発言が届く。
10. パケットが往復変換で欠落しない。

実機で確認するもの:

- 2 人が別ゾーンにいる状態で、`Say` が届かず `Party` と `Global` が届くこと。
- 入力欄を開いている間に `J` や `P` が誤爆しないこと。
- ゾーンを跨いだ直後の `Say` が、移動先のゾーンの相手へ届くこと。

---

## 8. 未決事項

- **永続化**: ログは保持しない。再接続すると過去の発言は見えない。
- **複数 Gateway**: Say/Globalは `RealtimeChatRouter`、Partyはparty realtime busで別Gatewayへ配信する。
- **表示名**: `SenderDisplayName` を配信し、識別用 `SenderUserId` と区別する。
- 不適切語フィルタ、通報、ミュート。
- ウィスパー（個人宛）。宛先解決はパーティの招待候補と同じ仕組みで実現できる見込み。


## 追加照合: 現行実装と確認範囲

### 経路と制限

C++ Gateway の `server-cpp/gateway/src/social_chat.cpp` と `include/seamless/gateway/social_chat.hpp` が要求検査・配信を行う。`ChatSendRequestPacket` を受け、`ChatMessagePacket` を送り返す。表示用の sender display name も配信する。

| Channel | 値 | 宛先 |
| --- | --- | --- |
| Say | 0 | 同じ zone manager に所属する接続者 |
| Party | 1 | 現在の所属パーティの接続者 |
| Global | 2 | 全接続者 |

Say は距離判定ではない。ローカル配信は空でない `current_zone_manager_id` の一致を使い、単なる表示用 ZoneName の一致で決めない。

Party は membership を再照会して配信し、party realtime bus に publish する。Say/Global は `RealtimeChatRouter` を通じた別 Gateway への配信経路を持つ。「複数 Gateway 未対応」という旧記述は適用しない。`stores_chat.cpp` と `social_chat.cpp` の drain/dispatcher が受信側を処理する。

Guild の内部 enum や未所属エラーがあっても、現在の入口は channel 0〜2 のみを受理し、Guild を拒否する。

- CR / LF / Tab は空白に置換し、その他の制御文字を除去する。
- 前後空白を除去し、UTF-16 200単位まで切り詰める。空文字は配信しない。
- UserId 単位で1秒に3通まで。超過・パーティ未所属は本人へのシステム通知。
- 送信者本人にもサーバー配信する。自分の発言の確定をローカル追加で代用しない。

### Frost HUD

`unity/Assets/_Client/Scripts/FrostUI/Hud/FrostChatHudPresenter.cs` と `FrostChatViewModel.cs` が現行表示。入力中のIME競合は `ChatImeKeyGuard.cs` が扱う。旧 `ChatHudPresenter` を現行UIとして参照しない。

| キー | 動作 |
| --- | --- |
| Enter | 入力開始／送信 |
| Esc | 入力取消 |
| Tab | 入力中のチャンネル切替 |
| C | ログ表示切替 |

`ClientChatSystem.MaxLines` は30。ログはクライアントの受信状態であり、履歴検索APIではない。

### 検証・未決事項

`server-cpp/gateway/tests/social_chat.cpp`、`social_chat_order.cpp`、`social_chat_route.cpp`、Unity の `ClientChatSystemTests.cs`、`ChatImeKeyGuardTests.cs`、`FrostChatHudTests.cs` が関連試験。本更新は静的照合のみ。別Gateway、ゾーン転送直後、IME変換中のEnterを含む実機試験は未実施。

個人宛、翻訳、スタンプ、不適切語フィルタ、通報・ミュートは本書の実装保証に含めない（未確認: 対応する全サービスの網羅調査はしていない）。履歴永続化についてもプレイヤー向け再取得機能と監査ログを区別する（未確認: 稼働環境のログ保存設定）。
