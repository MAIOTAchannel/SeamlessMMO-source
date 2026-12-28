# ギルドシステム仕様

最終確認: 2026-12-04（develop 6876b29f）

> Item・Inventory・Status・Menu・Equipment・Skill・Shop・Guild・Quest管理画面のうち、
> 最後の第6弾として実装する「ギルドの設立・勧誘・脱退・除名」の成果物。
>
> 現行実装: C++ Gateway / Frost UI（末尾に照合根拠と未確認事項）。

---

## 1. 目的とスコープ

- **ゴール**: プレイヤーがギルドを設立し、他プレイヤーを勧誘して長期的な所属関係を持てるようにする。
- **パーティとの違い**（`docs/party-system-spec.md` との対比）:

  | | パーティ | ギルド（本仕様） |
  |---|---|---|
  | 目的 | 一時的な共闘 | 恒久的な所属 |
  | 定員 | 4 | 50 |
  | 設立 | 招待で暗黙に作られる | **明示的に設立**する |
  | 1 人になったら | **解散**する | **維持**する（最後の 1 人が抜けたときだけ解散） |
  | 切断したら | リーダーが移譲される | **マスターは移譲しない**（オフラインでもマスターのまま） |
  | 名前 | 無し | 有り |

  「一時的な集まり」であるパーティと違い、ギルドは**居続けること**が価値なので、
  人数が減っても切断しても関係を壊さない。これが両者の設計上の分岐点になる。

- **スコープ外**: ギルド倉庫、ギルドチャット（現行Gateway入口はchannel 0〜2のみ許可）、役職（マスター / 一般のみ）、
  ギルドレベル・貢献度、同盟、ギルド名の変更。

---

## 2. 配置の判断

ギルドは**ゾーンを跨ぎ、かつ接続していないメンバーも含む**関係なので、
ゾーンサーバーには置けない。`docs/party-system-spec.md` と同じ判断で Gateway が持つ。

- 所属は UserId で持つため、ゾーン移動でも再接続でも切れない。
- 表示に必要な「今どのゾーンにいるか」「接続中か」は Gateway が把握しているため、
  ローカルセッションとRedis presenceを重ねて一覧を組み立てる。

---

## 3. 状態遷移と規則

```
                設立                    勧誘 → 承諾
  ┌──────────┐ ────> ┌──────────┐ ────────────────> ┌──────────┐
  │  未所属   │       │ マスター  │                   │  メンバー │
  └──────────┘ <──── └──────────┘ <──────────────── └──────────┘
              最後の1人が脱退      脱退 / 除名
```

- **1 人 1 ギルド**。所属中に別のギルドを設立・加入することはできない。
- **定員 50 人**。超える勧誘は拒否する。
- **勧誘できるのはマスターのみ**。除名も同様。マスターは自分を除名できない。
- **脱退**:
  - 一般メンバーが抜けても、ギルドはそのまま残る。
  - マスターが抜けた場合、**残っている最古参**へマスターを移譲する（オンラインかどうかは問わない）。
    パーティと違い、オフラインでも所属は続くため、オンライン優先で選ぶ理由が無い。
  - **最後の 1 人**が抜けたときだけ解散する。
- **切断**: メンバーからは外れず、`IsOnline` が false になるだけ。**マスターも移譲しない**。
  保留中の勧誘だけ破棄する。
- **勧誘の有効期限**は60秒。`server-cpp/gateway/src/social_guild_reads.cpp` が `now + std::chrono::seconds(60)` で発行する。

### ギルド名

- GatewayのRemote要求検査は空でない名前、前後空白なし、UTF-16 24単位以下かつUTF-8 96 bytes以下を要求する。空白をGatewayで自動除去する前提にしない。
- 重複は許可する（同名ギルドが並立してよい。ID で一意に識別する）。

以下は従来の `GuildCommandResult` の業務結果分類。現行wireは `GuildTerminal2Packet` を使い、operation IDとRecorded等も扱う。下表の各条件のRemote API全経路での同値性は未確認（理由: 今回は静的照合のみ）。

| 結果 | 条件 |
|------|------|
| `Changed` | 状態が変化した。 |
| `InvalidTarget` | 対象が不正（自分自身・非メンバーなど）。 |
| `InvalidState` | 現在の状態では実行できない（未所属で脱退、所属中に設立など）。 |
| `NotMaster` | マスターでないと実行できない操作。 |
| `GuildFull` | 定員に達している。 |
| `InviteExpired` | 勧誘が無いか期限切れ。 |
| `NameInvalid` | ギルド名が不正。 |

---

## 4. バックエンド

現行は `server-cpp/gateway/src/social_guild_commands.cpp`、`social_guild_reads.cpp` と `server-cpp/progress/src/guild_friends_api.cpp`。従来の `backend/gateway/GatewayServer/GuildService.cs` は参照実装として区別する。
**時刻は呼び出し側から渡す**（勧誘の期限切れをテストで決定的に再現するため。`PartyService` と同じ）。

現行の接続責務（従来の `GatewayServer.cs` の同名メソッドをC++の実行先としない）:

- セッション開始時にRemote snapshotを取得して所属状態を配信する。
- 勧誘・応答・脱退・除名の各要求を購読し、変化したギルドの状態を関係者へ配信し直す。
- ゾーン移動時に、パーティと同様ギルド一覧のゾーン名表示を更新する。
- 切断時に保留中の勧誘を破棄する。
- 従来は勧誘を5秒周期で掃除した（未確認: 現行Remote経路の掃除周期）。

---

## 5. フロント

- UIはFrostのUI Toolkit統合メニューとして構築する。
- `ClientGuildSystem`: パケットを受信して**サーバーが送ってきた値をそのまま保持**する。業務成否はサーバーに従うが、protocol 2のpeer・identity・generationとbatch整合性はクライアントでも検査する。
- `FrostGuildPage`: 一覧・選択・操作を行う画面。矢印キーを使うため
  メニュー・クエスト管理・スキルと同じ**モーダル**として排他する（`HudInputGate.IsModalOpen`）。

| キー | 動作 |
|------|------|
| メニューのギルドタブ | ギルド画面を表示 |
| `S` | 「メンバー一覧」と「勧誘候補」の切替 |
| `↑` / `↓` | 選択の移動 |
| `F` / `Enter` | 勧誘が届いていれば承諾 / 未所属なら設立 / 候補一覧なら選択中を勧誘 |
| `X` | 勧誘が届いていれば辞退 / 所属中なら脱退 |
| `R` | 選択中メンバーを除名（マスターのみ・メンバー一覧のとき） |

- **ギルド名はプレイヤーが入力しない**。protocol 2では `ClientGuildSystem.DefaultGuildName` が `<UserId> の団` を基に24単位以内に切り詰めて生成し、設立要求に載せる
  （現行にはFrostのTextFieldがあるが、ギルド設立はこの自動命名経路を使う）。

---

## 6. パケット一覧

制御チャンネル・グローバル名前空間。`_Client/Scripts/GuildClientPackets.cs` と
C++側の生成wire定義との一致を保つ。旧C#定義の参照は `backend/gateway/GatewayServer/GatewayControlPackets.cs`。
配列型は使わず、一覧は「件数つきの要約」＋「1 件ずつの明細」で表す（パーティと同じ）。

以下の表は旧v1 wireの参照一覧。型は残るがC++ Gatewayは要求を `RemoteGuildUnavailable` で拒否するため、現行の要求手順には使わない。現行protocol 2は第9章と末尾を参照。

| パケット | 方向 | 用途 |
|---------|------|------|
| `GuildCreateRequestPacket` | C→GW | 設立要求 |
| `GuildInviteRequestPacket` | C→GW | 勧誘要求（TargetUserId） |
| `GuildInviteResponsePacket` | C→GW | 勧誘への応答（GuildId, Accept） |
| `GuildLeaveRequestPacket` | C→GW | 脱退要求 |
| `GuildKickRequestPacket` | C→GW | 除名要求（TargetUserId） |
| `GuildCandidateRequestPacket` | C→GW | 勧誘候補の再取得要求 |
| `GuildInvitePacket` | GW→C | 勧誘の到着（GuildId, GuildName, FromUserId, ExpiresInSec） |
| `GuildStatePacket` | GW→C | 要約（GuildId, Name, MasterUserId, MemberCount）。MemberCount=0 は未所属／解散 |
| `GuildMemberStatePacket` | GW→C | メンバー 1 名（GuildId, MemberIndex, UserId, ZoneName, IsMaster, IsOnline） |
| `GuildCandidatePacket` | GW→C | 勧誘候補 1 名（CandidateIndex, CandidateCount, UserId, ZoneName） |

---

## 7. 検証項目

1. 設立でマスターになり、1 人でもギルドが維持される。
2. 所属中に再度設立できない。
3. 空・空白・25 文字以上のギルド名は拒否される（現行Gatewayでは前後空白も不正として検査）。
4. マスター以外は勧誘・除名ができない。
5. 定員を超える勧誘は拒否される。
6. 勧誘 → 承諾で加入し、辞退では加入しない。
7. 期限切れの勧誘では加入できない。
8. 一般メンバーが抜けてもギルドは残る（**パーティとの違い**）。
9. マスターが抜けると最古参へ移譲される。
10. 最後の 1 人が抜けたときだけ解散する。
11. 切断してもメンバーから外れず、マスターも移譲されない（**パーティとの違い**）。
12. 除名された本人は未所属に戻る。
13. パケットが往復変換で欠落しない。

実装済みの自動テスト:

| 対象 | 置き場所 | 実行方法 |
|------|---------|---------|
| 上記 1〜12 | `backend/gateway/GatewayServer.Tests/GuildServiceTests.cs` | `dotnet test backend/gateway/GatewayServer.Tests` |
| クライアント状態とパケット往復（13） | `unity/Assets/Tests/EditMode/ClientGuildSystemTests.cs` | Unity EditMode |

### 実機での確認手順（本セッションでは未実施）

1. 現行のC++サービス起動手順でZoneManager・Gateway・ゾーンとクライアント2台を起動する（実環境の設定は運用手順を参照）。
2. 片方で 統合メニューのギルドタブを開き、`F` でギルドを設立する。1 人でも一覧に残ることを確認する。
3. `S` で候補へ切り替え、もう片方を選んで `F` で勧誘する。
4. 勧誘された側で 統合メニューのギルドタブを開き、`F` で承諾してメンバーが 2 人になることを確認する。
5. 片方がゾーンを跨ぎ、一覧のゾーン名が更新されることを確認する。
6. 片方を切断し、`IsOnline` が false になるだけでメンバーから消えないことを確認する。
7. マスターが `X` で脱退し、もう片方へマスターが移ることを確認する。

---

## 8. 未決事項

- **永続化**: 現行はProgress APIを正本とする。以下は旧ローカル保存実装の説明（未確認: 稼働中の保存設定・移行状態）。ギルドデータは SQLite(`progress.db`) または PostgreSQL の `guild_progress` テーブルへギルド単位（1 ギルド 1 行）で保存し、Gateway 起動時に復元する（詳細は docs/progress-persistence-spec.md）。保存競合時の再試行および分散 ID 採番に対応済み。保留中の勧誘は有効期限つきの一時状態なので保存しない（再起動すると勧誘は消える）。
- **ギルド名の入力**: 現行はクライアントによる自動命名。任意名を入力する導線は本ページに設けていない。
- **ギルドチャット**: 内部enumの追加だけでは使えず、現行の入口はGuildを拒否する。
- **役職・権限**: マスターと一般のみ。副長・権限設定は未実装。

---

## 9. Remote Guild 段階導入（G3-B1）

G3-B1 は Gateway 内の境界を先に固定する段階である。旧 `Guild*Packet` のレイアウトは変更しない。
`Guild*2Packet` は protocol 2 の専用 wire として定義するが、Unity 側の schema・登録・クライアント実装はB1時点では対象外だったが、現行の `ClientGuildSystem` はprotocol 2を実装済みである。

- durable mutation は Create / AcceptInvite / Leave / Kick の 4 種だけで、canonical UUID の operation id と authenticated consumer tuple を必須にする。
- AcceptInvite は Redis の claim を凍結してから送信し、Progress 側の記録後に claim の exact cleanup が成功したときだけ完了とみなす。cleanup が失敗した結果は Unknown として保持する。
- state は `GuildState2Begin`、join order 順の `GuildState2Member`、`GuildState2End` を ReliableOrdered で連続送信する。1 batch は 0〜50 members、sequence overflow は当該 session を fail-closed にする。
- canonical guild cache には guild snapshot だけを保存する。zone / online presence は Redis の最新値を packet 作成時に overlay し、cache へ保存しない。

当初のG3-B2はUDP handler、MainTick、host composition、Redis/HTTP/invalidationを接続する工程としていた。現行C++の接続先は末尾の対応コードを参照。B1 の bridge は worker completion を main loop へ渡すだけで、B2 が peer、attempt generation、ownership fencing token、consumer tuple を再照合してから cache、publish、packet、terminal を適用する。現行でも旧v1要求の拒否は維持し、protocol 2と区別する。

G3-B1 の seam は完了している。OwnSnapshot と GuildChanged hint は同じ frozen consumer tuple の再照会として扱い、hint 自体を state 正本にしない。InviteEligibility は completion が current であることを確認してから exact invite を発行し、発行済み revision を含む delivery を realtime publisher へ渡す。Decline は guild / inviter / revision が全て一致する Offered invite だけを消し、PendingAcceptance には作用しない。この接続を保留中とするB1当時の工程状態は現状に適用しない。接続済みコードと実環境での受入試験を区別する。


## 追加照合: 現行実装と確認範囲

### 現行の構成

ギルドはゾーンをまたぐ所属関係で、C++ Gateway の Remote Guild protocol 2 と Progress の API を使う。C# Gateway 内のローカル保存を本番経路として扱わない。

- `server-cpp/gateway/src/social_guild_commands.cpp`: Create / AcceptInvite / Leave / Kick の要求処理。canonical operation ID を伴い、結果を `GuildTerminal2Packet` で通知する。
- `server-cpp/gateway/src/social_guild_reads.cpp`: 読み取り・招待・状態配信。
- `server-cpp/progress/src/guild_friends_api.cpp`: Progress のギルド API。
- `server-cpp/gateway/src/social_guild.cpp`: 旧 v1 の設立・招待・応答・脱退・除名・候補要求は `RemoteGuildUnavailable` で拒否する。旧パケット型の残存は利用可能の証拠ではない。

### クライアントと wire

`unity/Assets/_Client/Scripts/System/ClientGuildSystem.cs` は protocol 2 を実装済み。G3-B1 時点の「Unity 実装は対象外」「B2 接続は保留」という記述は現状に適用しない。

- `GuildState2BeginPacket` → `GuildState2MemberPacket` → `GuildState2EndPacket` の batch を `ClientGuildState` で検査し、完成した snapshot を表示へ反映する。
- peer、identity、generation が現行 binding と一致する場合だけ状態・招待・terminal を受け付ける。
- 操作の pending と完了通知を区別する。再照会・sequence exhaustion・recovery required を状態として扱う。
- `GuildClientPackets.cs` の旧型と protocol 2 型を混同しない。単に旧型のレイアウトを書き換えて移行しない。

### 制約と画面

現行 C++ 要求検査はギルド名を空でなく、前後空白なし、UTF-16 24単位以下かつ UTF-8 96 bytes 以下とする。state/terminal のメンバー上限は50。最終的な所属更新は Progress の結果による。

画面は `unity/Assets/_Client/Scripts/FrostUI/Menu/FrostGuildPage.cs`。UI Toolkit の統合メニューでメンバー／勧誘候補を表示する。

| 操作 | 動作 |
| --- | --- |
| S | メンバー／候補の切替 |
| ↑ / ↓ | 選択 |
| F / Enter | 設立・勧誘・承諾など文脈に応じた主操作 |
| X | 辞退・脱退 |
| R | 除名 |

pending 中は処理中表示と操作制限を行う。旧 `G → Tab → E` の手順を現行の操作手順にしない。

### 確認と残課題

コード照合のみ実施し、実サーバーへの設立・招待・切断復元試験は未実施。`server-cpp/gateway/tests/social_guild.cpp`、`social_guild_refresh.cpp`、Unity の `ClientGuildStateTests.cs`、`ClientGuildCommandStateTests.cs`、`FrostSocialAndProgressMenuTests.cs` が関連試験。

- Progressの `guild_friends_api.cpp` で1人1ギルド、定員50、マスターだけの除名、最古参移譲、最後の脱退で解散を静的照合した。招待60秒はGateway側で確認した。Redisを接続した一連の実行は未実施。
- 旧仕様の SQLite/`guild_progress` 直接保存と Gateway 起動時全復元は、Remote API の保存契約と区別する（未確認: 現在稼働中の保存設定・移行状態）。
- 倉庫、役職追加、ギルド名変更、ギルドチャットは本書の操作対象外。チャット受信口は channel 0〜2 のみを許す。

同名許可は設立時の名前重複照会がない実装として維持する。自動命名はクライアント側、マスター移譲・解散はProgress側で確認した。副長・権限追加は対象外。
