# ステータスシステム仕様

最終確認: 2026-12-04（develop 6876b29f）

> Item・Inventory・Status・Menu・Equipment・Skill・Shop・Guild・Quest管理画面のうち、
> 第2弾として実装する「レベル・経験値・派生ステータスの永続化と表示」の成果物。
>
> 初版の最終更新: 2026-08-11（以下の現行確認と区別する）

---

## 1. 目的とスコープ

- **ゴール**: プレイヤーがクエスト報酬で経験値を得てレベルアップし、レベルに応じた派生ステータス
  （最大HP・攻撃力）を画面で確認できるようにする。
- **前提**:
  - `docs/quest-system-spec.md` の報酬は経験値の通知のみで、成長要素とは未接続だった
    （5.3節「実際の成長要素とは接続しない」）。本仕様がその接続先になる。
  - プレイヤーの被弾・HP 管理および戦闘ステータスは `EntityHealth`、`ServerCombatSystem`、`PlayerCombatState` により実装・接続済み。
- **戦闘統合（実装済み）**:
  - プレイヤーの派生ステータス（MaxHealth, Attack）は、スポーン時に `ClientJoinPacket` で、レベルアップ時に `PlayerCombatStatsUpdatePacket` でゾーンサーバーへ通知され、権威戦闘システム（`EntityHealth`, `PlayerCombatState`）へ即時反映される。
- **スコープ外**:
  - 装備によるステータス補正（`docs/item-inventory-system-spec.md` 8章で装備反映を保留した理由と同じ）。
  - ステータス振り分け・スキルポイント（Skill システムの領域）。
  - レベル上限は実装上1,000,000（※クラスチェンジは後から追加実装済み。`CharacterClassChangeRequestPacket` および UI・進行データ永続化と接続）。

---

## 2. 配置の判断

経験値・レベルは Quest 報酬やエネミー撃破から増える**プレイヤーに紐づく永続状態**なので、
`docs/quest-system-spec.md` 第2章・`docs/item-inventory-system-spec.md` 第2章と同じくゾーンを跨ぐ状態だが、保存と加算の権威は C++ Progress に置く。
ゾーンサーバーは撃破結果と報酬量を報告し、加算とレベル判定は Progress が行い、Gateway は結果を投影する。

```
[Client / Zone] クエスト報酬受取要求 または エネミー撃破報告
   ▼
[Progress] 報酬を保存・確定
   │  grantedExperience
   ▼
[Progress] normal_domain::add_experience … レベルアップ判定
   │  StatusStatePacket
   ▼
[Client] ClientStatusSystem … 受信した値をそのまま保持し、FrostStatusHudPresenter が表示
```

Quest の経験値通知（`QuestRewardGrantedPacket.TotalExperience`）とは別に、
受取累計 ClaimedExperience と現在レベル内の Experience は別項目として保持する。報酬受取は同じトランザクションで Quest と Status を更新する。

---

## 3. レベルと派生ステータス

| 用語 | 意味 |
|------|------|
| **経験値（Experience）** | プレイヤーごとの現在レベル内の値。Quest 報酬受取時とエネミー撃破時に加算される。 |
| **レベル（Level）** | 経験値から一意に決まる値。初期値 1。 |
| **派生ステータス** | レベルから計算する値。プレイヤーは直接操作しない。 |

### 3.1 必要経験値

レベル `L` から `L+1` へ上がるのに必要な経験値は `100 * L`（累積ではなく差分）。
例: Lv1→2 に 100、Lv2→3 に 200、Lv3→4 に 300。単純な線形式を採用し、将来のバランス調整で
差し替えやすくする（server-cpp/progress/src/normal_domain.hpp の add_experience）。

### 3.2 派生ステータスの式

| ステータス | 式 |
|-----------|-----|
| MaxHealth | `100 + (Level - 1) * 20` |
| MaxMana | `50 + (Level - 1) * 10` |
| Attack | `10 + (Level - 1) * 2` |

いずれも仮のバランス値。将来の Status 画面拡張・装備反映で調整する前提のプレースホルダ。

---

## 4. バックエンド

- C++ Progress の normal_domain.hpp が add_experience を実装する。閾値を超えた分だけレベルを上げ、余剰を繰り越す。レベルアップごとに未使用スキルポイントを1増やす。
- normal_mutation.cpp の ClaimQuestReward と normal_event.cpp の敵撃破で保存する。レベル・ポイントには1,000,000の上限を設け、上限超過は拒否する。
- Gateway の progress_projection.cpp が StatusStatePacket を作り、初期状態と変更状態を配信する。最大HP、最大MP、Attackは前節の式による。
- 現在HPは以前の最大HPからの不足分を考慮してクランプする。戦闘側は server-cpp/zone/ の PlayerCombatState 等を参照する。
- SetCharacterClass は0〜3を受理し、同職は NoChange。スキル習得は Status のポイントと Skill を同時更新する。
- 比較元 backend/gateway/GatewayServer/StatusService.cs と StatusServiceTests.cs は残るが、本番通常経路の成長確定先ではない。

## 5. フロント

- **UI は Frost の UI Toolkit とコードで構築する**（既存規約）。
- `ClientStatusSystem`: パケットを受信して**サーバーが送ってきた値をそのまま保持**する。判定はしない。
- `FrostStatusHudPresenter`: レベル・経験値（現在値 / 次のレベルまでの必要値）・MaxHealth・Attack を表示する。

| キー | 動作 |
|------|------|
| メニューのキャラクターページ | FrostCharacterPageで状態を表示。FrostStatusHudPresenterはHUD表示 |

操作要求は無い（表示専用）ため、ホットキーの競合は発生しない。

---

## 6. パケット一覧

以下の表は主要フィールドの抜粋。完全な現行定義は server-cpp/netpacket/generated/packets.hpp と Unity の定義を照合する。

制御チャンネル・グローバル名前空間。`_Client/Scripts/StatusClientPackets.cs`、
`unity/Assets/_Server/Scripts/Packets/GatewayControlPackets.cs`、および
`backend/gateway/GatewayServer/GatewayControlPackets.cs` の定義は必ず同時に変更する。

| パケット | 方向 | 用途 |
|---------|------|------|
| `StatusStatePacket` | GW→C | Level, Experience, ExperienceToNextLevel, MaxHealth, Attack |
| `ClientJoinPacket` | GW→Zone | 参加通知。Attack, MaxHealth, CurrentHealth を含む。 |
| `PlayerCombatStatsUpdatePacket` | GW→Zone | レベルアップ時の戦闘ステータス通知（SessionId, MaxHealth, Attack） |

表示自体はサーバー配信値を用いる。職変更要求 CharacterClassChangeRequestPacket は別に存在する。

---

## 7. 検証項目

1. 経験値がレベル閾値未満なら Level は変化しない。
2. 経験値が閾値を超えると Level が上がり、余剰経験値は繰り越される。
3. 一度に複数レベル分の経験値を得ても正しく段階的にレベルが上がる。
4. MaxHealth / Attack が Level から式通りに計算される。
5. クエスト報酬受取に連動して Status が更新される（Gateway 統合）。
6. パケットが往復変換で欠落しない。

比較元C#・クライアント側に残る自動テスト（本更新では未実行。C++本番経路の実行証拠とは区別する）:

| 対象 | 置き場所 | 実行方法 |
|------|---------|---------|
| 上記 1〜4 | `backend/gateway/GatewayServer.Tests/StatusServiceTests.cs` | `dotnet test backend/gateway/GatewayServer.Tests` |
| クライアント状態とパケット往復（6） | `unity/Assets/Tests/EditMode/ClientStatusSystemTests.cs` | Unity EditMode |

項目5の旧C#での配線説明（現行C++で同じ配線とはしない）は `GatewayServer.cs` の配線であり、単体テスト対象の
`QuestService` / `StatusService` はそれぞれの比較元テストがあるため、結合部分は実機確認で担保する
（下記手順）。

### 実機での確認手順（本セッションでは未実施）

1. PostgreSQL・Redis・Auth・Progress の前提を整え、ZoneManager → Gateway → ゾーン → クライアントの順に起動する。
2. Frost のキャラクターページを開き、Lv1・EXP0/100・MaxHealth100・Attack10 を確認する。
3. クエストを受注・達成し、報酬を受け取る。EXP が増え、閾値を超えたら Lv が上がり
   MaxHealth/Attack が再計算されることを確認する。

---

## 8. 未決事項

- **永続化**: 対応済み。レベル・経験値・未使用スキルポイント・職を C++ Progress の PostgreSQL へ保存し、
  再起動後に復元する（詳細は docs/progress-persistence-spec.md）。
- **装備・スキルによる補正**: 基本投影式は装備補正を含まない。スキルの一時効果は戦闘側が扱う。全補正の実機反映は（未確認: 実行していない）。
- **バランス**: 必要経験値・派生ステータスの式は仮値。


## 現行実装の補足と照合根拠（2026-12-04）

## 成長と保存

レベル・レベル内経験値・未使用スキルポイント・職は C++ Progress の永続状態。クエスト報酬受取と敵撃破で経験値を加算する。Gateway 内の StatusService のみが成長を確定するという旧記述は通常経路に適用しない。保存・再送契約は [進行データ永続化](progress-persistence-spec.md) を参照。

レベル L から次へは 100 × L の経験値が必要。レベルアップで経験値を差し引き、レベルと未使用ポイントを各1増やす。1回の加算で複数レベル上がる。レベル・ポイントには実装上1,000,000の上限があり、加算不能は失敗として扱う。

## 配信と表示

Gateway の progress_projection.cpp が保存値から StatusStatePacket を作る。

| 値 | 計算 |
| --- | --- |
| 最大HP | 100 + 20 × (Level - 1) |
| 最大MP | 50 + 10 × (Level - 1) |
| 攻撃力 | 10 + 2 × (Level - 1) |
| 次レベル必要経験値 | 100 × Level |

この投影の式には装備補正を含まない。現在HPは既知の最大HPとの差分を保ってクランプする。パケットの現在MP表現と戦闘中の消費状態は同一視しない。

職変更は SetCharacterClass。値0〜3を受理し、同じ職は NoChange。スキル習得は未使用ポイントを消費するため「スキルポイントは未実装」としない。

クライアントは ClientStatusSystem がサーバー配信値を保持する。FrostFrostStatusHudPresenter と FrostCharacterPage が現行の表示側。旧 FrostStatusHudPresenter を現行画面の名称として使わない。

## 根拠・検証

- server-cpp/progress/src/normal_domain.hpp: add_experience、SetCharacterClass、ClaimQuestReward
- server-cpp/progress/src/normal_snapshot.cpp: 状態検証・保存値の投影
- server-cpp/gateway/src/progress_projection.cpp: StatusStatePacket
- unity/Assets/_Client/Scripts/FrostUI/Hud/FrostFrostStatusHudPresenter.cs
- unity/Assets/_Client/Scripts/FrostUI/Menu/FrostCharacterPage.cs

静的照合のみ。装備補正を含む戦闘全体の計算、実機レベルアップと転送時のHP/MP連続性は（未確認: 本作業では実行していない）。旧 C# 単体テストの成功を現行 C++ サービスの実機検証とみなさない。

パケット照合先: server-cpp/netpacket/generated/packets.hpp と packet_catalog.inc。本文のC#テスト・型名は比較元として残す。未確認の実機手順は実施済みの証拠ではない。
