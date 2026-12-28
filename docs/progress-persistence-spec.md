# 進行データ永続化 仕様

最終確認: 2026-12-04（develop 6876b29f）

> 稼働前の容量・責務分離・過負荷制御の協議案は[進行データ・永続化容量設計（2026-09-10）](persistence-capacity-design_20260910.md)を参照。
> 本書には同期保存のフローや共有DBの未対応事項など、現行コードと一致しない記述が残る。
> 実装状況はコードと照合し、新設計の提案を実装済み・稼働検証済みと解釈しないこと。
> 独立した取引モードのProgress/PostgreSQL実装は[取引実証の実装記録](trade-proof-implementation_20260910.md)を参照。通常ゲームの保存経路とは切り替えて使用する。

> 対象: `backend/gateway/GatewayServer/Persistence/`
> 背景: `docs/system-gap-analysis.md` 4.5「ゲーム進行データが Gateway のメモリにしかない」

## 1. 目的とスコープ

Gateway プロセス内の Dictionary にしか無かった進行データを、プロセス再起動・Pod 再配置・
障害をまたいで保つ。あわせて「保存できていないのに成功応答を返さない」を保証する。

**対象（保存する）**

| システム | 保存する内容 |
|---|---|
| Status | レベル、経験値、未使用スキルポイント、職 |
| Inventory | 所持スロット（アイテム ID と個数）、装備、所持金 |
| Quest | クエストごとの状態と目的の達成数、受取済み報酬経験値の累計 |
| Skill | 習得済みスキル、6 枠のロードアウト |
| Compendium | 発見済みアイテム、敵ごとの撃破数 |
| Guild | ギルド一覧（ID・名前・マスター・加入順のメンバー） |

**対象外（意図的に保存しない）**

| 対象 | 理由 |
|---|---|
| スキルのクールダウン残り | 再起動をまたいで引き継ぐ必要が無く、時計のずれでロックされ続ける事故を避ける |
| パーティ編成 | 接続中の関係。全員切断で消えるのが正しい |
| ギルドの保留中の勧誘 | 60 秒の有効期限つき一時状態 |
| チャットログ | 進行スナップショットの対象外。監査・チャット保存の現行運用は別仕様で確認する |
| HP / MP の現在値 | ゾーンサーバー権威。ゾーン側の責務 |

## 2. 保存先

通常ゲームでは C++ Progress サービスが PostgreSQL を所有する。Auth の認証データとは責務を分ける。Gateway は remote クライアントであり、ローカル SQLite を選択する運用ではない。

| 設定先 | 環境変数 | 現行の意味 |
|---|---|---|
| Progress | PROGRESS_RUNTIME_MODE | Canonical が通常経路。IsolatedProof は隔離検証用 |
| Progress | PROGRESS_POSTGRES_CONNECTION_STRING | 必須のDB接続設定。値は文書に記載しない |
| Progress / Gateway | PROGRESS_SERVICE_SECRET | サービス間認証。値は記載しない |
| Gateway | GATEWAY_PROGRESS_MODE | remote が必須 |
| Gateway | PROGRESS_SERVICE_ADDRESS | Progress の接続先 |
| Gateway | PROGRESS_STORE / PROGRESS_DB_PATH / PROGRESS_POSTGRES_CONNECTION_STRING | 旧Gateway DB設定として起動時に拒否 |

### スキーマ

現行は trade_proof スキーマに player_root、inventory_stack、player_equipment、wallet、normal_command_result 等を持つ。資産を旧 player_progress JSON 1行だけに保存する構造ではない。normal_snapshot.cpp が状態・資産を統合したスナップショットを返す。DB定義は server-cpp/progress/src/BaseSql.inc、v6_manifest.inc、v7_manifest.inc と照合する。

旧 SQLite の WAL / synchronous=NORMAL、gateway-data PVC、replicas:1 / Recreate は通常経路の保存要件ではない。旧ローカルDBへの切替で障害を回避しない。DBの型・カタログ定義版・保存値域が不整合なら正常な状態として読み出さない。

## 3. 読み書きの流れ

セッション確立時に /api/progress/normal/session で登録し、normal/query で状態を取得する。Gateway は取得した進行をパケットへ投影して初期表示を確定する。

通常操作は normal/command。UserId、認証セッション、SessionEpoch、consumer の世代・claim・Gateway所有情報、CommandEpoch、Sequence、ExpectedProgressRevision を照合してからDBを変更する。成功した進行と保存結果、revision、invalidation を同一トランザクションで確定する。

### 保存失敗時の後発 Zone 操作

Zoneの撃破・到達は /api/progress/events のイベントとして扱う。placement、イベントIDと連番の照合を行い、保存済み再送を識別する。クライアントのコマンドをGatewayメモリで巻き戻し、その後のZone操作を差分で再適用する旧TryCommitフローではない。

結果不明なら同じ識別子・同じ入力で照会または再送する。別の番号へ振り直して二度適用しない。転送や切断が中断された場合には placement / lifecycle-recovery の照合と保存結果回収を用いる。

### 保留の対象

Gateway はユーザーごとの進行操作レーンとHTTP応答を調停する。進行確定待ちの処理を成功扱いで先行配信しない。リアルタイムのゴースト配信と進行保存は同じDB書き込み処理ではない。

### 書き込みの省略

旧JSON一致によるTryCommit省略ではなく、保存済みの同一コマンドを結果行から再生する。再送時は入力ハッシュを照合し、異なる入力を同じ番号で使うことを拒否する。

## 4. 同時更新と冪等性

- **競合制御**: ユーザー単位の advisory transaction lock と行ロックで直列化し、ExpectedProgressRevision を検査する。不一致は StaleRevision。
- **所有者の更新**: SessionEpoch と consumer claim、fencing token 等で旧所有者を拒否する。別Gatewayへの移動を単なるメモリ共有で代替しない。
- **二重送信**: LiteNetLibの配送重複排除だけに依存しない。CommandEpoch / Sequence と入力ハッシュ、保存結果を用い、同一入力は再生、異入力は IdempotencyConflict。
- **原子性**: 対象進行・資産・保存結果・revision・invalidation を同一DBトランザクションで確定する。
- **負荷制御**: Busy、OutboxBackpressure、Unavailable を成功とみなさず、同一要求の回収・再送契約に従う。

## 5. スキーマ変更の手順

1. 現行DB定義、DTO、カタログの版を照合し、既存行・保存結果・新旧プロセスの互換性を確認する。
2. SQLの変更は Progress のスキーマ世代・manifest と整合させる。旧 SqlitePlayerProgressStore.Migrate のみを変更しても現行保存先は移行されない。
3. 新旧の双方向読み取りと保存結果の再送を、隔離DBの比較ケースで検査する。稼働DBの移行はこの文書更新では実行しない。
4. items.json / quests.json / skills.json の削除は保存状態との整合を壊し得る。現行読取は不正な状態を検査するため「復元時に黙って捨てる」とは扱わず、配布済み定義の移行を用意する。

## 6. 観測

Progress の server-cpp/progress/src/progress_metrics.cpp と audit.cpp が現行の観測実装。保存失敗と結果不明は normal_mutation.cpp の応答と合わせて確認する。認証情報や接続文字列は記録しない。

旧観測名 gateway_progress_saves_total / gateway_progress_save_failures_total と、旧ログ文言 Progress save failed, response discarded、Progress persistence initialization failed、終了コード78は（未確認: C++版との完全対応を検査していない）。これらだけを現行の監視契約にしない。

起動時の不正なサービス認証・モード・DB設定を正常とみなさず、メモリ保存へ黙ってfallbackしない。PROGRESS_PERSISTENCE=off を通常経路の復旧手順として使わない。

## 7. 未対応

- **複数Gateway**: 共有PostgreSQLとconsumer所有者の照合があるため「個別progress.dbしかなく引継ぎ不能」は現行の制約ではない。実構成でのフェイルオーバー受入は（未確認: 本更新では未実施）。
- **バックアップ・リストア**: PostgreSQLの復元手順と稼働配置の確認は（未確認: 実DBへ接続していない）。
- **アイテム・通貨の監査**: audit.cpp の記録が存在する。保持期間・検索経路・障害時の運用は（未確認: 稼働ログ未確認）。

## 8. 動作確認

```powershell
dotnet test backend/gateway/GatewayServer.Tests/GatewayServer.Tests.csproj -c Release
```

以下は旧ローカル永続化の比較元テストの検査項目（未確認: 現行C++通常経路で全項目を実行していない）。C++側は server-cpp/progress/tests/ と gateway/tests/ の対象を用いる。

- 再起動をまたいだ Status / Inventory / Quest / Compendium / Guild の復元
- 保存に失敗したときの巻き戻し（旧ローカルストアの検査条件。現行では同一コマンド再送と保存結果回収を検証する）
- 版番号の不一致による上書きの拒否
- 変更が無いときに書き込みが増えないこと
- 永続化を無効にしても応答が止まらないこと


## 現行実装の補足と照合根拠（2026-12-04）

## 現行の責務

通常ゲームの保存先は C++ Progress サービスと PostgreSQL。Gateway は remote の進行クライアントとして状態を取得・投影し、Zone は戦闘と進行イベントを扱う。旧 Gateway 内 SQLite と同期 TryCommit の説明は現行の通常経路に適用しない。C# backend は比較用実装・カタログの参照元として残っている。

保存対象はレベル・経験値・未使用ポイント・職、所持品・装備・通貨、クエスト状態と目的進行・受取経験値、習得スキル・6枠ロードアウト、図鑑。ギルド・フレンドは同サービスの別 API が扱う。現在 HP/MP、戦闘バフ、クールダウンをこの永続スナップショットの項目として扱わない。

## 設定とカタログ

- Progress: `PROGRESS_RUNTIME_MODE=Canonical`、`PROGRESS_POSTGRES_CONNECTION_STRING`、`PROGRESS_SERVICE_SECRET`。隔離検証の IsolatedProof は通常運用と区別する。
- カタログ: `PROGRESS_ITEM_CATALOG_PATH`（items.json）、`PROGRESS_QUEST_CATALOG_PATH`（quests.json）、`PROGRESS_SKILL_CATALOG_PATH`（skills.json）、`PROGRESS_REWARD_CATALOG_PATH`（reward-catalog.json）。
- Gateway: `PROGRESS_SERVICE_ADDRESS`、サービス認証、Redis realtime store を用いる。`PROGRESS_STORE`、`PROGRESS_DB_PATH`、`PROGRESS_POSTGRES_CONNECTION_STRING` を Gateway に渡すと設定エラーになる。Progress 自身の同名 PostgreSQL 設定と混同しない。
- カタログ原本は backend/gateway/GatewayServer/、報酬は backend/gateway/ProgressServer/。C++ の CMake がコピーする。

## 読み書きと競合

`/api/progress/normal/session` で登録し、`normal/query` でスナップショットを取得する。変更は `normal/command`、Zone の撃破・到達は `/api/progress/events` を使う。

通常コマンドは UserId、SessionEpoch、consumer 所有情報、CommandEpoch、Sequence、ExpectedProgressRevision を照合する。ユーザー単位の advisory lock と行ロックで直列化し、保存結果と進行、revision、invalidation を同一トランザクションで確定する。同じ入力の再送は保存結果を返し、同じ番号で異なる入力は IdempotencyConflict。古い revision は StaleRevision、古い所有者は ConsumerSuperseded。結果不明時は同一コマンドを再送し、別番号での二重実行を避ける。

資産は trade_proof スキーマの inventory_stack / player_equipment / wallet 等へ保存する。旧 player_progress JSON 1行だけのスキーマ説明や SQLite WAL の運用手順は現行保存契約ではない。読み取りにはカタログ版・型・値域の検証があり、壊れたデータを成功として投影しない。

`invalidations/read` と `invalidations/ack`、recorded-command、placement と lifecycle-recovery の経路がある。ゾーン移動・切断で保存済みイベントを失わないための回復契約であり、Gateway メモリだけの巻き戻し説明で代替しない。

## 根拠・確認範囲

- server-cpp/progress/src/main.cpp、runtime_settings.cpp、normal_mutation.cpp、normal_snapshot.cpp、normal_event.cpp、normal_invalidations.cpp
- server-cpp/gateway/src/config.cpp、progress_projection.cpp
- server-cpp/progress/CMakeLists.txt、tests/compare/cases/normal-quest.json

この更新はコード・履歴の静的照合。実 DB のバックアップ／リストア手順、現在の配置・保存成功率は（未確認: 稼働環境へ接続していない）。旧文書のメトリクス名・ログ文言・終了コード78は（未確認: C++ への完全な対応を保証していない）。テストは本作業で未実行。

パケット照合先: server-cpp/netpacket/generated/packets.hpp と packet_catalog.inc。本文のC#テスト・型名は比較元として残す。未確認の実機手順は実施済みの証拠ではない。
