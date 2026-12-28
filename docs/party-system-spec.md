# パーティシステム仕様

最終確認: 2026-12-04（develop 6876b29f）

> ガントチャート 50 番「パーティシステムの定義」の成果物。
> 51〜52 番（実装 / バグ修正）は本書を正とする。
>
> 現行実装: C++ Gateway / Frost UI（末尾に照合根拠と未確認事項）。

---

## 1. 目的とスコープ

- **ゴール**: プレイヤー同士が固定のグループを組み、**別々のゾーンにいても関係が切れない**ことを示す。
  これはシームレスサーバーという題材の価値を直接示す機能なので、
  「メンバーが今どのゾーンにいるか」をパーティ一覧に出すことを必須要件とする。
- **前提**: Gateway が全セッションの `UserId` と `CurrentZoneName` を把握している（クエストと同じ根拠）。
- **スコープ外**: 経験値・戦利品の分配、パーティ専用ダンジョン、フレンドリスト、
  メンバーのワールドマップ表示。

### 対象ガント番号

| 番号 | タスク | 本書の対応章 |
|------|--------|--------------|
| 50 | パーティシステムの定義 | 本書全体 |
| 51 | パーティシステムの実装 | 4〜6 章 |
| 52 | パーティシステムによるバグの修正など | 7 章（検証で洗い出す） |

---

## 2. 配置の判断

クエスト（docs/quest-system-spec.md 第 2 章）と同じ理由で **Gateway に置く**。

- パーティは**ゾーンをまたぐ関係**なので、ゾーンサーバーには置けない。
- Gateway はセッションの `UserId` と現在ゾーンを常に持っており、別Gatewayのメンバーはpresenceからも解決する。
- ゾーンサーバーはパーティを一切知らない。**ゾーン側の実装変更はゼロ**。

```
[Client A] ──PartyInviteRequest(TargetUserId=B)──> [Gateway]
                                                      │ PartyService（招待と編成を判定）
                              PartyInvitePacket ◀─────┤
[Client B] ──PartyInviteResponse(accept)────────────> │
                                                      │
              PartyStatePacket + PartyMemberStatePacket × N
              （A と B が別ゾーンにいても両方へ届く）
```

---

## 3. モデルと制約

| 項目 | 値 | 理由 |
|------|----|------|
| 最大人数 | 4 | 検証に十分で、UI が縦に伸びすぎない |
| 所属できるパーティ数 | 1 | 掛け持ちは状態遷移が複雑になるだけで検証価値が薄い |
| リーダー | 1 名 | 招待・追放ができるのはリーダーのみ |
| 招待の有効期限 | 60 秒 | 応答しないまま残る招待を自動で掃除する |
| 同一人物への重複招待 | 上書き | 最後の招待だけが有効 |

### 操作と権限

| 操作 | 実行できる人 | 結果 |
|------|-------------|------|
| 招待 | リーダー、またはパーティ未所属の人 | 未所属の人が招待すると、その人をリーダーとする新パーティが暗黙に作られる |
| 承諾 | 招待された人 | パーティへ参加。定員超過なら失敗 |
| 辞退 | 招待された人 | 招待を破棄 |
| 脱退 | メンバー全員 | 抜ける。リーダーが抜けたら**残りのオンライン最古参**へ委譲 |
| 追放 | リーダーのみ | 対象を外す。自分自身は追放できない |
| 解散 | — | 最後の 1 人になった時点で自動解散 |

### 切断時の扱い

- **切断してもパーティからは外さない**。`IsOnline = false` として一覧に残す。
  ゾーン移動のたびに Gateway とのセッションが切れるわけではないが、
  クライアント側の一時的な切断でパーティが壊れるのは検証の妨げになるため。
- 切断中のメンバーはリーダーになれない。リーダーが切断した場合もオンラインの最古参へ委譲する。

---

## 4. 招待相手の選び方

プロトタイプにテキスト入力欄を作らずに済ませるため、**Gateway が候補一覧を配信する**。

- 候補 = 「接続中」かつ「自分以外」かつ「どのパーティにも属していない」ユーザー。
- クライアントはFrostの候補一覧から選ぶ。候補は最大8人。ユーザー名の入力も補完も不要。
- 候補は、パーティ状態が変化したときとクライアントの明示要求時に配信する。

---

## 5. パケット一覧

すべて**制御チャンネル**・グローバル名前空間。配列型は使わず、
一覧は「件数を伝えるパケット」＋「1 件ずつのパケット」で表す（クエストと同じ方針）。

| パケット | 方向 | 用途 |
|---------|------|------|
| `PartyInviteRequestPacket` | C→GW | 招待（TargetUserId） |
| `PartyInviteResponsePacket` | C→GW | 承諾 / 辞退（PartyId, Accept） |
| `PartyLeaveRequestPacket` | C→GW | 脱退 |
| `PartyKickRequestPacket` | C→GW | 追放（TargetUserId） |
| `PartyCandidateRequestPacket` | C→GW | 招待候補の再取得 |
| `PartyInvitePacket` | GW→C | 招待の通知（PartyId, FromUserId, ExpiresInSec） |
| `PartyStatePacket` | GW→C | 編成の要約（PartyId, LeaderUserId, MemberCount）。0 人＝解散 |
| `PartyMemberStatePacket` | GW→C | メンバー 1 名（PartyId, MemberIndex, UserId, ZoneName, IsLeader, IsOnline, CurrentHealth, MaxHealth, CurrentMana, MaxMana, Class） |
| `PartyCandidatePacket` | GW→C | 招待候補 1 名（CandidateIndex, CandidateCount, UserId, ZoneName） |

`PartyStatePacket` を先に送り、続けて `MemberCount` 件の `PartyMemberStatePacket` を送る。
クライアントは `MemberCount` で受信側のリストを切り詰めてから埋める。

---

## 6. フロント

- 現行画面は `unity/Assets/_Client/Scripts/FrostUI/Menu/FrostPartyPage.cs`。UI Toolkitの統合メニューにメンバー一覧と候補一覧を表示する。
- メニューのパーティタブを開くと `ClientPartySystem.RequestCandidates` を呼ぶ。

| キー | 動作 |
|------|------|
| S | メンバー／招待候補を切替 |
| ↑ / ↓ | 選択を移動 |
| F / Enter | 候補を招待／届いている招待を承諾 |
| X | 招待を辞退／パーティを脱退 |
| R | 選択中のメンバーを追放（リーダーのみ） |

- クライアントは要求を送るだけで、成否は必ずサーバーの状態配信で確定させる（楽観更新はしない）。

---

## 7. 検証項目（52 番の起点）

自動テストで固定するもの:

1. 未所属者の招待で、その人をリーダーとする新パーティが作られる。
2. 定員（4 人）を超える承諾は拒否される。
3. 期限切れの招待は承諾できない。
4. リーダーが脱退すると、オンラインの最古参へリーダーが移る。
5. 脱退・追放後に残り1人になるとパーティが解散する。
6. リーダー以外の追放要求は拒否される。自分自身も追放できない。
7. 招待候補に、自分自身とパーティ所属者が含まれない。
8. 切断でメンバーから外れず、`IsOnline` だけが false になる。
9. パケットが往復変換で欠落しない。

実機で確認するもの:

- 2 人が別ゾーンにいる状態でパーティを組み、双方の一覧に相手のゾーン名が出ること。
- ゾーンを跨いだ直後にゾーン名の表示が更新されること。

---

## 8. 未決事項

- **状態保持**: `IPartyStore` を通じて編成・招待を保持しrevisionを照合する。Gatewayメモリのみとは限らない（未確認: 稼働環境のstore設定と再起動耐性）。
- **複数 Gateway**: presenceとparty realtime busに対応する。別Gatewayでの実参加・再接続試験は本更新では未実施。
- **表示名**: `UserId` をそのまま表示している。表示名の概念が入ったら差し替える。
- 経験値・戦利品の分配（クエスト報酬の設計と合わせて決める）。


## 追加照合: 現行実装と確認範囲

### 構成と規則

C++ Gateway の `server-cpp/gateway/include/seamless/gateway/social_party.hpp` の `PartyService` が編成操作を行う。`src/social_party.cpp` がセッション、presence、store、realtime bus と接続する。ゾーン内だけの状態ではない。

- 1人1パーティ、最大4人。招待時に未所属の招待者のパーティを作成する。
- 招待対象は自分以外かつ未所属。既存パーティからの招待・除名はリーダーだけが行う。
- 招待は60秒。招待の revision を照合して consume し、承諾時にも定員・所属を検査する。
- 脱退・除名は残り1人を解散閾値にする。招待の辞退・期限切れは放置された単独編成の掃除を行う。
- 切断時は招待を消し、切断者がリーダーなら残るオンラインメンバーから後任を選ぶ。切断自体をメンバー削除と同一視しない。
- store の stale 書込みは規定の回数内で再試行する。

### 配信と表示

`PartyStatePacket` と `PartyMemberStatePacket` を配信する。明細は UserId、リーダー、online、zone に加えて CurrentHealth / MaxHealth / CurrentMana / MaxMana / Class を含む。別 Gateway のメンバーも presence から状態を解決する。

`social_party.cpp` は party realtime bus に変更・チャットを配信し、revision と fingerprint を使って状態を扱う。「同一 Gateway 内だけ」という旧来の制限を前提にしない。

Unity の状態保持は `unity/Assets/_Client/Scripts/System/ClientPartySystem.cs`、画面は `FrostUI/Menu/FrostPartyPage.cs`。候補はページを開いた際に要求し、メンバー／候補を切り替える。

| キー | 動作 |
| --- | --- |
| S | メンバー／招待候補の切替 |
| ↑ / ↓ | 選択 |
| F / Enter | 招待・承諾 |
| X | 辞退・脱退 |
| R | 除名 |

候補選択ロジックの上限は8人。候補一覧の人数をパーティ定員と混同しない。

### 検証と未確認

`server-cpp/gateway/tests/social_party.cpp`、Unity の `ClientPartySystemTests.cs` と `FrostSocialAndProgressMenuTests.cs` が関連試験。本更新では静的照合のみ行い、テスト・2クライアントの実プレイは未実施。

- 別 Gateway 招待・再接続・ゾーン移動直後の表示（未確認: Redisと複数Gatewayを使う実行試験は未実施）。
- 旧仕様で想定した経験値／報酬分配（未確認: 本更新の編成・通知コード照合では分配契約を確定していない）。
