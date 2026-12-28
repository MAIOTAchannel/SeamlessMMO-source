# Gantt 実機検証の項目と手順（33〜40 / 45〜51 / 57〜58 / 41 / adventure / gate 2）

作成日: 2026-09-16
対象: 自動テストは通っているが**実クライアントで一度も確認していない**項目。結果は表の右列に「合格 / 不合格 / 未実施 / 環境都合で不能」を書く（未実施を合格にしない）。
Adventure の受入シート（`docs/adventure-vs10-human-acceptance-checklist_20260912.md`）と gate 2 の checklist（`docs/gate2-v2-verification-checklist_20260915.md`）はこの文書から参照するだけで重複させない。

## 0. 環境の作り方（Legacy 構成 = 今の Pi 本番と同じ）

すべてローカル 1 台で完結する。Pi には Zone サーバーが無いので、Pi 相手の実機検証は現状できない。

1. `tools\control-panel\control-panel.cmd` を起動し <http://localhost:8081> を開く。
   - 制御パネルでは **`legacy` プロファイル**（既定）で実施する。Gateway は **`GatewayLegacyProofServer`（SQLite）** を起動する（`remote` プロファイルは Redis / PostgreSQL / ProgressServer 前提）。
   - 制御パネル経由では `AUTH_ENVIRONMENT=Development` / `GATEWAY_ENVIRONMENT=Development` が注入されて起動するため、開発用既定 secret がそのまま使用される。
2. 「Build: バックエンド」→「Build: Server」→「Build: Client」（Client は Windows ビルド。エディタ Play では autologin の bot が動かない）。
3. 起動順: ZoneManager → AuthServer → Gateway → ZoneServer（`TestScene`、`Zone2`。Adventure は `AdventureTrailVillage` + `AdventureTrailGrassland`、ダンジョンは `Dungeon_AncientCave`）→ Client ×2。
   - Client の自動ログイン: `-username <name> -password <pw> -autologin`。2 人目は別ユーザー名。
   - 同名ゾーンを 2 本立てるときは control panel が `-zonePort` / `-zoneIntId` を別にする。
4. 証跡: 画面録画（OBS 等）、Gateway と ZoneServer のログ（control panel の「ログ」）。JSON は各シートの指定どおり。秘密（token / secret）を含む行は貼らない。

Gateway が起動直後に落ちたら control panel のログで `[FATAL]` を見る（終了コード 78 = 設定不備。Development 環境変数や secret 設定を確認）。

## 1. エネミー 33〜40（`docs/enemy-system-spec.md` §11 受け入れ条件）

シーン: `TestScene`（`Zone_Default`）と `Zone2`。プレイヤー 1 人で足りる。

| # | 確認 | 手順 | 合否/証跡 |
|---|---|---|---|
| E-1 | `EnemyDefinition` の値だけで挙動が変わる | `Assets/_Shared/Enemy/Definitions/Enemy01_Slime.asset` の移動速度か索敵距離 を変えて Server を再ビルド → 追跡速度 / 索敵距離が変わる。戻して再ビルド | |
| E-2 | 索敵 → 追跡 → 攻撃 → 見失って帰還 | enemy01 の索敵圏へ入って離脱。帰還してスポーン位置に戻る | |
| E-3 | 矢が当たって HP 減少、0 で撃破、`respawnDelaySec` 後に補充 | 弓で 1 体倒し、定義の秒数後に同じスポナーから再出現 | |
| E-4 | エネミーの攻撃でプレイヤー HP が減る | HUD の HP が減る。melee（01）と ranged（02）の両方 | |
| E-5 | ゾーン境界を跨いでも HP を保って活動継続 | enemy を境界（`VerificationAreaLayout` の seam）まで引っ張り、HP を減らした状態で越えさせる。Zone2 側で同じ HP で追ってくる | |
| E-6 | 01〜03 が同一シーンに共存し別プレハブで表示 | 3 種が見える位置で録画 | |
| E-7 | 検証エリアの寸法（39 番） | `SeamlessMMO/検証エリア/サーバーシーンのレイアウトを検証` メニューで警告 0。client 側は床が無い場所を歩けないこと | |

## 2. クエスト 45〜49（`docs/quest-system-spec.md` §7〜8）

| # | 確認 | 手順 | 合否/証跡 |
|---|---|---|---|
| Q-1 | 未受注では進行しない | 受注前に enemy01 を倒して `q_slime_hunt` の進捗が 0 のまま | |
| Q-2 | 進行が必要数で頭打ち | `q_slime_hunt` 受注後 6 体倒して 5/5 で止まる | |
| Q-3 | 全目的で Completed → 報酬受取 → 再受注不可 | HUD の状態遷移と報酬（EXP）を録画 | |
| Q-4 | 放棄で 0 に戻り再受注できる | 途中放棄 → 再受注 → 0/5 | |
| Q-5 | 同時受注上限 | 上限（`quests.json` の `maxActiveQuests`）を超える受注が拒否される | |
| Q-6 | **ゾーン跨ぎ目的** | `q_border_patrol` 受注 → Zone2 へ転送 → `visitZone` 達成 → enemy03 1 体で Completed | |
| Q-7 | 再ログイン後も進行が残る（Legacy SQLite） | Q-2 の途中で client 終了 → 再ログイン → 進捗維持 | |

## 3. パーティ 50〜51（`docs/party-system-spec.md` §7 実機）

Client 2 人（A, B）。

| # | 確認 | 手順 | 合否/証跡 |
|---|---|---|---|
| P-1 | 別ゾーン同士で招待 → 承諾 → 一覧に相手のゾーン名 | A が Zone_Default、B が Zone2 の状態で招待 | |
| P-2 | ゾーンを跨いだ直後に一覧のゾーン名が更新 | B が Zone_Default へ移動 → A の一覧が変わる | |
| P-3 | リーダー脱退でリーダー移譲、最後の 1 人で解散 | A 脱退 → B がリーダー → B 脱退 | |
| P-4 | 切断で外れず IsOnline だけ false | B の client を強制終了 → A の一覧でオフライン表示 → B 再ログインでオンライン | |

## 4. チャット 57〜58（`docs/chat-system-spec.md` §7 実機）

| # | 確認 | 手順 | 合否/証跡 |
|---|---|---|---|
| C-1 | 別ゾーンで Say は届かず Party / Global は届く | P-1 の状態で 3 チャネルを送る | |
| C-2 | 入力欄を開いている間に `J` / `P` が誤爆しない | 入力中にジャーナル / パーティ画面が開かない | |
| C-3 | ゾーンを跨いだ直後の Say が移動先の相手に届く | 転送直後に Say | |
| C-4 | 連投制限 | 1 秒に 4 通送って 4 通目にシステムメッセージ | |

## 5. 全体検証 41 番（通し）

上の 1〜4 を 1 セッションで連続して行い、次を追加で確認する。

| # | 確認 | 合否/証跡 |
|---|---|---|
| A-1 | 30 分連続で Gateway / ZoneServer が落ちない（control panel のログにエラー無し） | |
| A-2 | Zone_Default ⇄ Zone2 を 10 往復して位置・HP・クエスト進行が壊れない | |
| A-3 | 2 人同時に同じ enemy を攻撃して撃破が 1 回だけ数えられる | |
| A-4 | client を 3 回再ログインして進行（EXP / インベントリ / クエスト）が保持される | |

## 6. Adventure（統合後ビルドでやり直し）

`docs/adventure-vs10-human-acceptance-checklist_20260912.md` の M-01〜M-08 を、develop の統合後ビルドで実施する。シーンは `AdventureTrailVillage` + `AdventureTrailGrassland`。優先は M-01（通し）、M-02（防御）、M-08a（ゾーン往復）。M-08b（別 Gateway）は §8 と同時でよい。

## 7. ダンジョン（`Dungeon_AncientCave`）

| # | 確認 | 合否/証跡 |
|---|---|---|
| D-1 | ボス撃破 → 個人チェスト E で `guardian_core` ×1 と 125 EXP | |
| D-2 | 同じチェストを 2 回開けない | |
| D-3 | 脱出ゲートで元のゾーンへ戻る | |

remote 構成（gate 2 後）では D-1 が `ClaimDungeonChest` command で動く（`feature/remote-dungeon-reward`）。Legacy では従来どおり。

## 8. gate 2 昇格後（remote 構成）

`docs/gate2-v2-verification-checklist_20260915.md` の G2-01〜07 に加えて:

| # | 確認 | 合否/証跡 |
|---|---|---|
| R-1 | §2 Q-1〜Q-7 と §7 D-1〜D-3 を remote で再実施（進行は ProgressServer / PostgreSQL に残る） | |
| R-2 | Client 2 人を別 Gateway（Pi の 2 Pod、または control panel の Gateway を 2 本）に繋ぎ、§3 / §4 を再実施 | |
| R-3 | スキル使用の攻撃力が Lv に応じている（remote の Lv1 固定バグは `4dfb95ed` で修正済み） | |

## 記録のしかた

- 1 行ずつ結果を書き、不合格には再現手順と証跡ファイル名を添える。
- 不合格が出たら、その番号（例: `Q-6`）を伝えてください。仕様（docs/*-system-spec.md）と突き合わせて修正に入ります。
