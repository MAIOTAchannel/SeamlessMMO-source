# クエスト管理画面（クエストジャーナル）仕様

最終確認: 2026-12-04（develop 6876b29f）

> Item・Inventory・Status・Menu・Equipment・Skill・Shop・Guild・Quest管理画面のうち、
> 第4弾として実装する「クエストの一覧・絞り込み・詳細表示・操作」の成果物。
>
> 初版の最終更新: 2026-08-11（以下の現行確認と区別する）

---

## 1. 目的とスコープ

- **ゴール**: 受注中・受注可能・達成済みのクエストを**件数制限なく**一覧でき、絞り込み・選択・
  詳細確認をしたうえで受注／報酬受取／放棄ができる管理画面を用意する。
- **既存の `FrostQuestHudPresenter` との関係**:
  既存 HUD（`J` キー）は「今追いかけている進行を常時ちらっと見る」**トラッカー**であり、
  `docs/quest-system-spec.md` 6 章の通り現在は追跡表示専用であり、受注・放棄は管理ページで操作する。
  本仕様の管理画面はそれを置き換えず、**併存**させる。役割分担は以下の通り。

  | | `FrostQuestHudPresenter`（既存・`J`） | `FrostQuestPage`（統合メニュー） |
  |---|---|---|
  | 役割 | 常時表示のトラッカー | 開いて操作する管理画面 |
  | 件数 | 追跡表示（直接操作なし） | **全件**（カタログが増えても操作できる） |
  | 絞り込み | 無し | 状態で絞り込み |
  | 詳細 | 目的の進行のみ | 概要・報酬・全目的を表示 |

- **サーバー側の変更は無い**: 一覧・進行・状態はすべて既存の `QuestService` が
  `QuestStatePacket` / `QuestObjectiveStatePacket` で配信済みで、操作要求も
  `QuestAcceptRequestPacket` 等が実装済み。**本仕様は `_Client` のみで完結し、
  制御パケットも Gateway 側の実装も追加しない**（`docs/menu-system-spec.md` と同じ性質）。
- **スコープ外**: クエストの追跡ピン留め（トラッカーに出す／出さないの選択）、並び替え、
  NPC依頼人との対話は現在存在する。ページ側はNPC操作要否を判定して案内する。

---

## 2. 絞り込みと選択

`ClientQuestJournal`（`unity/Assets/_Client/Scripts/System/ClientQuestJournal.cs`）は
`MonoBehaviour` ではないプレーンな C# クラスとして、**絞り込みと選択位置のロジックだけ**を持つ
（`ClientMenuSettings` と同じ理由。Unity のライフサイクルに依存せず単体テストできるようにするため）。

| 絞り込み | 対象の状態 |
|---------|-----------|
| すべて | 全件（`Claimed` を含む） |
| 進行中 | `Active` |
| 未受注 | `Available` |
| 達成 | `Completed` |

- 絞り込みは `←` / `→` で循環し、変更時の選択は先頭へ戻る。
- 選択位置は `↑` / `↓` で移動し、**絞り込み後の件数へクランプ**する（循環しない）。
  絞り込みを切り替えて件数が減った場合も、範囲外に取り残されないようクランプする。
- 表示順は `ClientQuestSystem.GetOrderedQuests()`（＝カタログ配信順）をそのまま保つ。

---

## 3. フロント

- **UI は Frost の UI Toolkit とコードで構築する**（既存規約）。
- 表示するのは `ClientQuestSystem` が保持するサーバー配信値だけで、この画面は判定を一切行わない。
  操作要求は既存の `ClientQuestSystem.RequestPrimaryAction` / `RequestAbandon` をそのまま使う。

| キー | 動作 |
|------|------|
| MenuKey（設定サービス不在時Escape） | 統合メニューを開いてクエストタブを選択 |
| `↑` / `↓` | 選択の移動 |
| `←` / `→` | 絞り込みの切替 |
| `F` / Enter / テンキーEnter | 選択中クエストの主操作（未受注なら受注 / 達成なら報酬受取） |
| `X` | 選択中クエストの放棄（進行中のときのみ） |

キー選定の理由:

- FrostQuestPage は F と Enter を主操作に使い、メニューとチャットの入力調停を行う。
- `L` は `PartyHudPresenter` の脱退に割り当て済みのため使わない。
- `↑`〜`→` は `FrostMenuShellPresenter` も使うが、メニューは**モーダル**として扱い、
  開いている間は他 HUD がキー入力を受け付けない（4 章）。

---

## 4. モーダル入力の調停

チャット入力中に他 HUD のショートカットが誤爆しないよう、既存の
`HudInputGate.IsComposingText`（`docs/chat-system-spec.md` 6 章）がある。
本仕様では同じ考え方で `HudInputGate.IsModalOpen` を追加する。

- `FrostMenuShellPresenter` は表示中に `IsModalOpen` を立て、閉じる・無効化・破棄で下ろす。
- 他の HUD はキー処理の冒頭で `IsComposingText` と `IsModalOpen` の両方を確認する。
- メニュー自身は `IsModalOpen` を見ない（見ると自分で閉じられなくなるため）。

これにより、メニューを開いている間に `↑` / `↓` がジャーナルの選択を動かしてしまう衝突を防ぐ。

---

## 5. 検証項目

1. 絞り込みが状態と正しく対応する（進行中に `Available` が混ざらない等）。
2. 絞り込みの切替が循環する（両方向）。
3. 選択の移動が 0〜件数-1 にクランプされ、範囲外へ出ない。
4. 絞り込みで件数が減ったとき、選択位置がクランプされる。
5. 絞り込み後も表示順が元の配信順を保つ。
6. 対象が 0 件のとき、選択位置が 0 のままで例外にならない。

比較元C#・クライアント側に残る自動テスト（本更新では未実行。C++本番経路の実行証拠とは区別する）:

| 対象 | 置き場所 | 実行方法 |
|------|---------|---------|
| 上記 1〜6 | `unity/Assets/Tests/EditMode/ClientQuestJournalTests.cs` | Unity EditMode |

Gateway 側の実装が無いため `backend/gateway/GatewayServer.Tests` に対応するテストは無い
（クエスト進行のルール自体は `QuestServiceTests.cs` で固定済み）。

### 実機での確認手順（本セッションでは未実施）

1. PostgreSQL・Redis・Auth・Progress の前提を整え、ZoneManager → Gateway → ゾーン → クライアントの順に起動する。
2. 統合メニューのクエストページを開き、配布済み一覧が並ぶことを確認する。
3. `←` / `→` で絞り込みを切り替え、対象外のクエストが消えることを確認する。
4. `↑` / `↓` で選択し、詳細（概要・目的・報酬）が切り替わることを確認する。
5. F / Enterまたは依頼人NPCで受注 → 討伐等の目的達成 → 報酬受取まで一巡する。
6. `X` で放棄し、進行が 0 に戻ることを確認する。
7. メニューの別タブやチャット入力中に、クエストページへ誤入力しないことを確認する。

---

## 6. 未決事項

- **追跡の選択**: FrostQuestHudViewModelが追跡対象を組み立てる。任意ピン留めの提供範囲は（未確認: 全経路を検査していない）。
- **並び替え・検索**: ClientQuestJournalは入力順を保持する。ページ以外を含む検索提供範囲は（未確認: 全UIを調べていない）。
- **NPC クエストギバー**: RequiresRequesterInteraction の対象はページで主操作を無効化しNPCへ案内する。全実機導線は未確認。


## 現行実装の補足と照合根拠（2026-12-04）

## 現行画面

Frost 統合メニューの FrostQuestPage（PageId: quest）が一覧・絞り込み・詳細・受注／報酬受取／放棄を担当する。旧 FrostQuestPage の U キー独立ウィンドウと旧 FrostQuestHudPresenter の数字操作を現行仕様として扱わない。旧UIの切替・撤去は2026-11-19の483f6545で行われた。

FrostMenuShellPresenter がメニューを開閉する。キーは ClientSettingsService の MenuKey を使い、サービスがない場合は Escape。J は別の FrostFrostQuestHudPresenter の追跡表示切替。

## 絞り込みと選択

ClientQuestJournal は MonoBehaviour ではない状態ロジック。ClientQuestSystem.GetOrderedQuests() の順序を保って絞り込む。

| フィルタ | 状態 |
| --- | --- |
| すべて | Claimed を含む全件 |
| 進行中 | Active |
| 未受注 | Available |
| 達成 | Completed |

左右キーでフィルタを循環し、切替時の選択は先頭へ戻る。上下キーは件数内へクランプし、循環しない。対象0件でも選択位置0で安全に扱う。画面のチップ・行クリックでもフィルタと選択を変更できる。

## 操作と権威

- F / Enter / テンキーEnter: 選択中の主操作を要求する。
- X: Active かつ CanAbandon のとき放棄を要求する。
- 詳細は概要・報酬・目的を表示する。状態はサーバー配信値で確定する。
- RequiresRequesterInteraction の未受注・達成済みは画面の主ボタンを「NPC で操作」として無効にする。
- 主操作は ClientQuestSystem.RequestPrimaryAction、放棄は RequestAbandon を使う。

統合メニューはモーダル入力を調停し、追跡HUDは HudInputGate.IsComposingText / IsModalOpen 中にショートカットを処理しない。旧「Enterはチャット専用なので使わない」は現行ページに適用しない。

## 根拠と確認範囲

- unity/Assets/_Client/Scripts/System/ClientQuestJournal.cs
- unity/Assets/_Client/Scripts/System/ClientQuestSystem.cs
- unity/Assets/_Client/Scripts/FrostUI/Menu/FrostQuestPage.cs
- unity/Assets/_Client/Scripts/FrostUI/Menu/FrostMenuShellPresenter.cs
- unity/Assets/_Client/Scripts/FrostUI/Hud/FrostFrostQuestHudPresenter.cs
- unity/Assets/Tests/EditMode/ClientQuestJournalTests.cs

この更新では静的照合のみ。実機のNPC対話から受注・報酬受取、メニューとチャットの入力競合、追跡ピン留め・検索・並べ替えの提供範囲は（未確認: 実機操作と関連機能の全経路を確認していない）。テストは未実行。

パケット照合先: server-cpp/netpacket/generated/packets.hpp と packet_catalog.inc。本文のC#テスト・型名は比較元として残す。未確認の実機手順は実施済みの証拠ではない。
