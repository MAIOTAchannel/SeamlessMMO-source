# スキルシステム仕様

最終確認: 2026-12-04（develop 6876b29f）

> Item・Inventory・Status・Menu・Equipment・Skill・Shop・Guild・Quest管理画面のうち、
> 第5弾として実装する「スキルの習得（レベル解放）・使用・クールダウン」の成果物。
>
> 初版の最終更新: 2026-08-11（以下の現行確認と区別する）

---

## 1. 目的とスコープ

- **ゴール**: レベル・親・ポイント条件に応じてスキルを習得し、スキル画面から使用でき、
  使用後はサーバー権威のクールダウンが明けるまで再使用できない、という一巡を用意する。
- **前提**:
  - `docs/status-system-spec.md` でレベル・攻撃力・最大HPが実装済み。
  - `ServerCombatSystem` および `ServerSkillCombatSystem` により、プレイヤーの攻撃力・スキル効果・被ダメージ・回復・バフ管理がサーバー権威で統合済み。
- **スコープ外**:
  - 任意習得・スキルツリーは実装済み。UnlockSkill がレベル・親・ポイントを検査する。
  - ターゲット指定・詠唱・MP消費の全経路は（未確認: 現行戦闘の全機能を実行検査していない）。

---

## 2. 配置の判断

スキルの習得状況とクールダウンは**チートの温床になり得るため、必ずサーバーが持つ**。
置き場所は Quest / Inventory / Status と同じ判断（`docs/quest-system-spec.md` 第 2 章）で永続状態は Progress、使用判定とクールダウンは Gateway、効果適用は Zone とする。

- 永続化の対象は**習得済みスキル（`LearnedSkillIds`）と 6 枠のロードアウト（`Loadout`）**（`docs/progress-persistence-spec.md` 参照）。
- **クールダウンの残りは永続化しない**（再起動をまたいで引き継ぐ必要が無く、時計のズレによるロック事故を防ぐため）。メモリ上で「最後に使った時刻」として保持し、残り時間は問い合わせ時に計算する（毎フレーム減算する常駐処理を持たないため、Gateway のメインループに負荷をかけない）。

---

## 3. 習得とクールダウン

| 用語 | 意味 |
|------|------|
| **スキル定義** | 名前・説明・必要レベル・クールダウン秒の静的データ。Gateway が JSON カタログから読む。 |
| **解放（Unlocked）** | `プレイヤーのレベル >= requiredLevel` を満たしている状態。習得済み状態も必要。親・ポイント条件を満たして UnlockSkill する。 |
| **クールダウン** | 最後に使った時刻 + `cooldownSeconds` が明けるまで再使用できない。 |

使用要求に対する結果は `SkillCommandResult` で返す（`QuestCommandResult` / `InventoryCommandResult` 踏襲）。

| 結果 | 条件 |
|------|------|
| `Changed` | 使用が成立し、クールダウンを開始した。 |
| `UnknownSkill` | カタログに無い ID。 |
| `Locked` | レベルが `requiredLevel` に届かない、または未習得。 |
| `OnCooldown` | クールダウン中。 |

**時刻は引数で受け取る**（C++ SkillService は Time 引数で現在時刻を受ける）。
クールダウンの経過を単体テストで検証できるようにするための設計。

---

## 4. カタログとバックエンド

Progress は PROGRESS_SKILL_CATALOG_PATH（既定 skills.json）を読む。原本 backend/gateway/GatewayServer/skills.json をCMakeで配布する。カタログエラーを無視して任意の状態を保存しない。Gateway側の使用カタログとの整合も必要。

```json
{
  "skills": [
    {
      "id": "skill_power_strike",
      "name": "強撃",
      "description": "渾身の一撃を叩き込む。",
      "requiredLevel": 1,
      "cooldownSeconds": 5
    }
  ]
}
```

使用・配信の接続（C++ Gateway の gameshared_skills.hpp と Zone の skill_combat.hpp、比較元C#のフローを対応づける）:

- `FinalizeJoin` で全スキル状態を配信する。
- `SkillUseRequestPacket` を受けて `SkillService::use` を呼び、成功時に該当スキルの状態を配信し直す。
- **レベルが上がった直後にも全スキル状態を配信する**（`OnQuestClaimRequest` で経験値を加算した後）。
  新しく解放されたスキルが、画面上でその場で使えるようになる。

---

## 5. フロント

- **UI は Frost の UI Toolkit とコードで構築する**（既存規約）。
- `ClientSkillSystem`: パケットを受信して**サーバーが送ってきた値をそのまま保持**する。判定はしない。
- `FrostSkillTreePage / FrostSkillLoadoutPage`: 一覧・選択・使用を行う画面。

| キー | 動作 |
|------|------|
| 統合メニュー | キャラクターのスキル表示・習得・ロードアウトを操作 |
| `↑` / `↓` | 選択の移動 |
| ロードアウトの使用操作 | ClientSkillSystemを通じ使用要求。旧E単独画面操作は撤去済み（2026-11-19, 483f6545） |

- **クールダウンの残り秒は表示のためだけにクライアントで減算する**。
  サーバーから受け取った値と受信時刻から差を引いて描画するだけで、使用可否の判定は一切しない
  （実際の可否は必ずサーバーが `SkillCommandResult` で決める）。
- 矢印キーはメニュー・クエスト管理画面とも共有するため、**同時に 1 つの画面しか開かない**
  （`HudInputGate.IsModalOpen`。6 章）。

---

## 6. モーダル画面の排他

`docs/quest-journal-spec.md` 第 4 章で導入した `HudInputGate.IsModalOpen` を、
Frost の統合メニューとHUDで共有する。独立した旧3画面は撤去済み（2026-11-19, 483f6545）。

- 各画面は表示中に `IsModalOpen` を立て、閉じる・無効化・破棄で下ろす。
- 各画面はキー処理の冒頭で「**自分が開いていないのに** `IsModalOpen` が立っている」場合、
  つまり他の画面が開いている場合は、自分の開閉キーも含めて一切入力を受け付けない。
- これにより、矢印キーを使う画面が同時に 2 つ開くことがなくなる。

---

## 7. パケット一覧

以下の表は主要フィールドの抜粋。完全な現行定義は server-cpp/netpacket/generated/packets.hpp と Unity の定義を照合する。

制御チャンネル・グローバル名前空間。`_Client/Scripts/SkillClientPackets.cs`、
`unity/Assets/_Server/Scripts/Packets/GatewayControlPackets.cs`、および
`backend/gateway/GatewayServer/GatewayControlPackets.cs` の定義は必ず同時に変更する。

| パケット | 方向 | 用途 |
|---------|------|------|
| `SkillUseRequestPacket` | C→GW | クライアントからのスキル使用要求（SkillId） |
| `SkillStatePacket` | GW→C | スキル状態（SkillId, Name, Description, RequiredLevel, CooldownSeconds, IsUnlocked, RemainingCooldownSeconds） |
| `ExecuteSkillPacket` | GW→Zone | Gateway 検証済みのスキル実行指示（SessionId, SkillId, ExecutionId, EffectKind, Attack, MaxHealth, PowerMultiplier, DurationSec, Range, HalfAngleDeg, ValuePercent, Distance） |

---

## 8. スキル効果と戦闘連携（実装済み）

Gateway カタログ（`skills.json`）で定義されたパラメータに基づき、権威ゾーンサーバー（`ServerSkillCombatSystem` / `PlayerCombatState`）で判定・適用される。クライアント申告の値は一切信用せず、サーバー側パラメータを正本とする。

### 8.1 10スキル効果表

数値は backend/gateway/GatewayServer/skills.json と照合。C++効果実装は server-cpp/zone/include/seamless/zone/skill_combat.hpp。各効果の実機動作・終了条件は（未確認: 本更新ではプレイしていない）。

| スキルID | 名前 | 種別 | 解放Lv | CT | 効果内容 |
|---|---|---|---|---|---|
| `skill_power_strike` | 強撃 | PowerStrike | 1 | 5s | 前方単体寄り近接攻撃。基礎Attack × 1.75（四捨五入、最低1）。射程3.0m、半角65度。 |
| `skill_guard` | 防御姿勢 | Guard | 1 | 10s | 5秒間、受ける確定ダメージを50%軽減。再適用は加算せず期限更新。 |
| `skill_heal` | 治癒 | Heal | 1 | 20s | 最大HPの35%を即時回復。最大HPを超えず、死亡中は回復不可。 |
| `skill_cleave` | 薙ぎ払い | Cleave | 2 | 8s | 前方広範囲の敵すべてへ基礎Attack × 1.0ダメージ。射程3.5m、半角120度。 |
| `skill_berserk` | 奮起 | Berserk | 4 | 15s | 8秒間、通常攻撃とスキルの与ダメージを150%にする。再適用は加算せず期限更新。 |
| `skill_counter` | 反撃 | Counter | 3 | 9s | 2秒間の構え。次の敵対ダメージを1回だけ0にし、使用者のAttack相当を攻撃者へ反射。発動または期限切れで解除。 |
| `skill_barrier` | 魔力障壁 | Barrier | 5 | 18s | 8秒間、基礎Attack × 2.0分のダメージを吸収する障壁を展開。再適用は大きい残量と新期限を採用。 |
| `skill_regeneration` | 再生 | Regeneration | 2 | 14s | 6秒間、1秒ごとに最大HPの5%を持続回復。死亡時は即座に停止・解除。 |
| `skill_purify` | 浄化 | Purify | 4 | 25s | 自身の一時的な不利効果を解除し、最大HPの20%を即時回復。 |
| `skill_dash` | 疾走 | Dash | 3 | 12s | 最新の移動入力方向（無入力時は正面）へ最大6m突進。回避無敵は付与しない。 |

### 8.2 ダメージ計算と被ダメージ統一パイプライン

- **与ダメージ計算順序**:
  `基礎Attack → 使用スキル倍率 → Berserk倍率`
  乗算後に四捨五入（`AwayFromZero`）し、正の攻撃は最低1。
- **被ダメージ統一パイプライン（`DamageFilter`）**:
  近接攻撃・遠距離投射物・スキル攻撃を問わず、すべての被ダメージで同一の順序を強制する：
  1. `Counter 判定`: 有効ならダメージ0、攻撃者へ使用者のAttack相当を反射、Counter解除、Barrier/Guard未消費。
  2. `Barrier 吸収`: Counterが無ければBarrier残量からダメージを吸収。
  3. `Defense / Guard 軽減`: 吸収後のダメージから defense を引き、その後Guard軽減率を適用（最低1ダメージ）。
  4. `HP 減算`: 最終ダメージを現在HPから減算。
- **Zone 応答によるクールダウン確定フロー**:
  Gateway は `SkillUseRequestPacket` 受信時に `CanUse` で事前検証を行い、`ExecuteSkillPacket` を Zone へ送信する。
  Zone サーバーがエンティティ存在・非prewarm・生存・重複排除・パラメータ検証を経て効果を適用し、`ExecuteSkillResultPacket` (Success=true) を返送した時点で初めて Gateway 上でクールダウンが確定（`Use`）し、クライアントへ通知される。
  Zone 側で拒否された場合（死亡中、prewarm中、エンティティ欠損など）はクールダウンを開始せず、クライアント UI を正常状態へ戻す。

---

## 9. 検証項目

1. 必要レベル未満のスキルは解放されず、使用も拒否される。
2. 必要レベル・親習得・ポイントを満たすと習得できる。ロードアウトは0〜5、同一スキルは重複枠から解除される。
3. 使用直後は同じスキルを再使用できない（`OnCooldown`）。
4. クールダウンが明けると再使用できる。
5. クールダウン中でも**別の**スキルは使用できる（スキルごとに独立している）。
6. クールダウンの残り秒が、経過に応じて減る。
7. 未知のスキル ID は拒否される。
8. クールダウンはユーザーごとに独立している。
9. パケットが往復変換で欠落しない。
10. スキル効果がサーバー権威で判定され、各スキルのパラメータ通りに反映される（攻撃力反映、Guard軽減、Barrier吸収、Counter反射、Heal/Regen回復、Dash移動など）。
11. ゾーン移動・死亡・切断時に一時効果が安全に解除・クリーンアップされる。
12. 死亡中や prewarm 中、エンティティ欠損時にスキルを使用してもクールダウンが開始されない。

比較元C#・クライアント側に残る自動テスト（本更新では未実行。C++本番経路の実行証拠とは区別する）:

| 対象 | 置き場所 | 実行方法 |
|------|---------|---------|
| クールダウン・解放・カタログ（1〜8） | `backend/gateway/GatewayServer.Tests/SkillServiceTests.cs` | `dotnet test backend/gateway/GatewayServer.Tests` |
| 配布カタログの整合 | `backend/gateway/GatewayServer.Tests/SkillCatalogFileTests.cs` | 同上 |
| スキル戦闘統合・パラメータ整合・Zone応答確定 | `backend/gateway/GatewayServer.Tests/SkillCombatIntegrationTests.cs` | 同上 |
| クライアント状態とパケット往復（9） | `unity/Assets/Tests/EditMode/ClientSkillSystemTests.cs` | Unity EditMode |
| パケット往復変換保証 | `unity/Assets/Tests/EditMode/CombatPacketRoundTripTests.cs` | Unity EditMode |
| 戦闘スキル判定・パイプライン・効果・配線（10〜12） | `unity/Assets/Tests/EditMode/CombatSkillSystemTests.cs` | Unity EditMode |

### 実機での確認手順

1. PostgreSQL・Redis・Auth・Progress の前提を整え、ZoneManager → Gateway → ゾーン → クライアントの順に起動する。
2. Frostのスキル画面を開き、Lv1 で解放されるスキル（PowerStrike, Guard, Heal）が使用可能表示になっていることを確認する。
3. 通常攻撃を行い、Lv1 で基礎 Attack（10）相当のダメージが出ることを確認する。
4. ロードアウトに設定した PowerStrike を使用し、正面のエネミーへ Attack × 1.75（Lv1 なら 18 ダメージ）が入り、クールダウンが始まることを確認する。
5. Guard を使用し、敵から受けるダメージが 5秒間 50% 軽減されることを確認する。
6. ダメージを受けた状態で Heal を使用し、HP が最大HPの 35% 即時回復することを確認する。
7. エネミー撃破で Lv2 に上がった後、再接続なしで通常攻撃ダメージが Attack 12 相当へ即時上がること、Cleave（前方3.5m/120度・1.0倍範囲攻撃）および Regeneration（6秒間・毎秒最大HPの5%持続回復）をポイントで習得して動作することを確認する。
8. さらにレベルを上げ、Dash（6m突進）、Counter（2秒構え・被弾無効化+Attack相当反射）、Berserk（8秒間与ダメ150%）、Purify（不利効果解除+最大HP20%回復）、Barrier（8秒間Attack×2.0シールド）を順次確認する。
9. 死亡中やゾーン移動直後のスキル使用が拒否され、クールダウンが消費されないことを確認する。
10. Frost統合メニューの別ページやチャット入力中、スキル使用のショートカットが誤発火しないことを確認する。旧U/O独立画面操作は撤去済み（2026-11-19, 483f6545）。

---

## 10. 未決事項

- **永続化**: 習得済みスキルと 6 枠のロードアウトは C++ Progress の PostgreSQL へ保存し、再起動後に復元する（詳細は docs/progress-persistence-spec.md）。クールダウンの残りは意図的に保存しない。
- **モーダルの閉じ方**: FrostMenuShellPresenter が設定の MenuKey（サービス不在時Escape）とEscape入力を扱う。旧独立画面の開閉規則は適用しない。
- **MP・詠唱・ターゲット指定**: 将来の拡張課題。


## 現行実装の補足と照合根拠（2026-12-04）

## 習得とロードアウト

習得済みIDと6枠ロードアウトは C++ Progress の永続状態。レベルのみの自動解放という旧説明は現行の任意習得を表さない。

- UnlockSkill はカタログの requiredLevel、parentSkillId、pointCost を検査する。
- 既習得、レベル不足、親未習得、ポイント不足はそれぞれ AlreadyLearned / LevelTooLow / ParentNotLearned / NotEnoughPoints。
- 習得成功でポイントを消費し Skill と Status を更新する。
- AssignSkillLoadout の枠は0〜5。未知のID、未習得・レベル不足を拒否する。
- 空IDで枠を解除する。同じスキルを別枠へ割り当てると元枠を解除し、重複登録しない。

保存コマンドの世代・連番・revision・再送契約は [永続化仕様](progress-persistence-spec.md) を参照。

## 使用・戦闘・画面

永続化と戦闘時の使用判定を分ける。C++ Zone の skill_combat.hpp と Gateway の TransferSkillCoordinator が戦闘・転送時のスキル状態を扱う。転送では署名鍵・送受信の admission tuple を検査する。Gatewayの gameshared_skills.hpp は最終使用時刻から残り時間を計算する。転送時はこのローカル計算に加えてhandoff契約を確認する。

クライアントの現行画面は FrostCharacterPage、FrostSkillTreePage、FrostSkillLoadoutPage。サーバーから受け取った状態を表示し、習得・割当を要求する。旧 FrostSkillTreePage / FrostSkillLoadoutPage を現行の操作説明に使わない。

カタログ原本は backend/gateway/GatewayServer/skills.json。C++ Progress は PROGRESS_SKILL_CATALOG_PATH（既定 skills.json）で読む。

## 根拠・確認範囲

- server-cpp/progress/src/normal_domain.hpp、normal_mutation.cpp
- server-cpp/gateway/src/transfer_skill.cpp
- server-cpp/zone/include/seamless/zone/skill_combat.hpp
- unity/Assets/_Client/Scripts/FrostUI/Menu/FrostCharacterPage.cs
- unity/Assets/_Client/Scripts/FrostUI/Menu/FrostSkillTreePage.cs
- unity/Assets/_Client/Scripts/FrostUI/Menu/FrostSkillLoadoutPage.cs

各スキルの消費MP・効果・射程・クールダウン値の全件対応は（未確認: 戦闘実行と全カタログの数値突合をしていない）。旧文書の「MP消費・任意習得はスコープ外」は現行の保証に用いない。実機・テストは本作業で未実行。

パケット照合先: server-cpp/netpacket/generated/packets.hpp と packet_catalog.inc。本文のC#テスト・型名は比較元として残す。未確認の実機手順は実施済みの証拠ではない。
