# 撃破報酬Progress基盤 実装記録

作成日: 2026-09-10（Asia/Tokyo）

## 実装範囲

取引実証と同じProgress ServerおよびPostgreSQLに、サーバー由来の撃破報酬を一度だけ確定するAPI基盤を追加した。対象は経験値、敵別撃破数、ドロップ1個、プレイヤー進行revision、操作結果であり、同じトランザクションで保存する。所持品は取引実証と同じ`player_root`と`inventory_stack`を使い、報酬用の別資産を作らない。

この段階ではGateway、Zone、UnityからAPIを呼ばない。通常ゲームの進行保存、旧JSONデータの移行、クエスト進行、全所持品操作のProgress移管を完了したものではない。APIへ送るイベントIDの耐久生成と再送も呼出側の後続実装である。

## API契約

以下はv1の独立実証用契約である。新規v1報酬の適用は既定で無効とし、破棄可能な隔離実証インスタンスで `PROGRESS_ISOLATED_REWARD_PROOF_MODE=true` を明示した場合だけ許可する。この設定を通常進行の切替先へ指定しない。設定省略または `false` の場合、保存済みv1結果は再生できるが、新規イベントはcutoverがReadyなら `LegacyProtocolDisabled`、Ready未確認（表・行欠落を含む）なら `Unavailable` となる。

通常進行のv2は `/api/progress/events` を使用し、Ready、登録済みZone配置、イベント連番を検証する。v1/v2は保存結果の型と版を照合し、別型のイベントID再利用を `IdempotencyConflict` とする。v1実証の成功をGateway/Zone全経路の移管完了とは扱わない。

`POST /api/progress/rewards/kill`は既存の`X-Progress-Secret`を要求し、本文にprotocol version、イベントID、認証済みユーザーID、session epoch、敵IDを受け取る。経験値、ドロップ品、定義版、最大スタックはProgress側の`reward-catalog.json`から決める。呼出側が報酬値を指定する余地はない。

ユーザーごとの要求は既存の有限dispatcherで直列化する。取引と同じ`trade-user:{userId}` advisory lock、`player_root`行ロック、session epochを検証する。Progressの新しい起動世代が同じDBを取得した後は、古いプロセスの更新をservice generationで拒否する。

`GET /health`はDBへ接続して現在のservice generationを照合する。DBへ接続できない場合と、別のProgress起動によって世代が更新された場合は503を返し、更新できない旧プロセスをreadyとして経路へ残さない。

既定の報酬カタログは実行ファイルと同じ配置から読み込む。起動processの作業ディレクトリには依存しない。`PROGRESS_REWARD_CATALOG_PATH`を明示した場合だけ、その指定パスをそのまま使用する。

イベントIDと入力hashが一致する再送には保存済み応答を返す。同じイベントIDで入力が異なる場合は`IdempotencyConflict`とする。`Recorded=true`は、応答payloadを含む`reward_event_result`と進行変更のCOMMIT完了後にだけ返す。DB例外またはCOMMIT結果不明では`Unavailable`、`Recorded=false`を返すため、呼出側は同じイベントIDで照会・再送する。

所持枠が満杯の場合は`AppliedWithoutDrop`を記録し、経験値と撃破数だけを同じTXで確定する。これは現行通常ゲームの「ドロップが入らなくても経験値と撃破は進む」挙動を保つためである。経験値、レベル、スキルポイント、撃破数、スタック量には明示上限を設け、上限到達時は部分更新を行わない。

## 追加スキーマ

- `player_status`: レベル、レベル内経験値、未使用スキルポイント
- `enemy_kill_count`: ユーザー・敵ごとの撃破数
- `reward_event_result`: イベントID、入力hash、確定結果payload

既存スキーマへの追加だけで、取引テーブルや既存データを置換しない。

## 検証範囲

実PostgreSQL試験で、原子的な報酬確定、同一イベント再送、入力hash競合、保存途中の強制失敗による全変更rollback、古いsessionと古いProgress世代の拒否、満杯所持品、数値上限、および取引前後で同じ所持品行を読むことを確認する。

通常ゲームへ接続する前に、全所持品writer、クエスト、ログイン復元、旧JSON移行、GatewayのDB依存除去を一つの切替契約として別途実装・検証する必要がある。
