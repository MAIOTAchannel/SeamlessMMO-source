# 取引実証の実装・検証記録

対象worktreeは `P:/UnityProjects/SeamlessMMO-trade-proof`、ブランチは `codex/trade-proof`。基点は `43bd1965`。設計承認済みの [取引契約](trade-contract_20260910.md) を、独立した取引モードとして実装した。通常ゲーム側の並行変更は取り込まず、このworktree内で検証する。

## 実装した経路

```text
Unity（取引モード・認証済み本人）
  └─ Gateway A / Gateway B（経済DB接続なし）
       └─ Progress Server（唯一の現行起動世代）
            └─ PostgreSQL / trade_proof schema
```

Gatewayは認証、通信上限、応答相関とProgressへの転送を担当する。`PROGRESS_SERVICE_ADDRESS`指定時に通常のゲーム処理より先に専用ループへ入り、旧インベントリキャッシュ・保存ワーカー・Zone接続を起動しない。旧SessionHelloは拒否し、新しいSessionHelloTradeを明示的に使用する。通常モードでは取引Helloを拒否する。

Progressは資産と取引の正本を持つ。数量・残高はlong、スタックはUUIDで識別する。最終承諾のTXで双方資産、revision、取引結果、台帳、command_result、outboxをまとめて確定する。応答はCOMMIT後に返す。試験用初期資産は各人100 Gold・potion_small 5個で、初回作成時の同一TXだけで付与する。

業務の重複実行防止は本人ID・commandEpoch・sequenceと入力hashで行う。通信応答の対応付けには別途envelopeのRequestId（GUID N形式）を使用する。GatewayはHTTP呼出ごとにRequestIdを保持してBusy/Unknownを含む応答へ返す。遅延した別要求の応答で、現在の保留操作を解除させない。

関係するユーザー集合を先読みし、同じ順序でユーザー単位のadvisory lockとroot行を取得する。ロック後にactive参照を再検証し、変化していればTXを戻してBusyとする。期限回収で影響する相手も最初の集合に含める。無関係な取引は同じロックへ集約しない。

結果照会で保存結果があればそれを返す。結果がなく現行epochの次番号ならRetrySameCommandで同じ操作の再送を許可する。既知epochが失効して以後実行不可かつ未受付番号ならNotExecutedで未実行を確定する。過去受付番号の結果欠損はResultExpiredとして保留し、未実行と誤認しない。

outboxは本人の未受領イベントをReadOutboxで取得し、最新正本snapshotを表示してAckOutboxで受領確認する。Ackは資産sequenceから独立し、本人・現行セッションを検証して冪等に更新する。受領確認前の切断は同じeventIdを再配送する。資産は差分加算せず、revision付き正本snapshotで置換する。

UnityはF8の操作画面で空取引の作成、提示変更、双方承諾、取消を行う。通常インベントリUIとは分離している。結果不明のmutationは同じ操作キーを維持し、セッション切替やepoch失効時にも結果照会で解決する。

## 実証上限と未対象

- この実装は2人の取引を再現する機能・障害試験用であり、3万CCUの性能実装ではない。1 Gatewayの接続上限256、並行HTTP上限128、同一接続の実行中要求1件。
- Progressのユーザーゲートは最大1024ユーザーを保持する。1ユーザーの受付枠8には実行中1件を含む。通常変更2件/秒・burst4、作成10秒間隔。長期間の入退場を想定するゲート回収や負荷に応じた調整は対象外。
- 専用PostgreSQL・単一現行Progressを使用する。同期レプリカ、DBノード喪失からの無損失復旧、物理DBをまたぐ取引、経済シャード移動、取引所・共有倉庫・課金連携は未実装。
- 既存ゲーム保存からの汎用移行ツール、経験値・討伐数等の通常進行のProgress移管、旧キャッシュの本移行は未実装。そのため取引モードの通常ゲーム操作を停止している。
- 24時間のcommandEpoch期限を検証するが、7日経過後の履歴整理ジョブや運用監視基盤は今回含めない。専用空スキーマでの導入を前提とし、任意の旧DB版からのmigrationを保証しない。
- UIの状態機械試験とUnityコンパイルの結果を、実クライアント2画面の目視確認や本番負荷の測定と混同しない。

## 検証

以下はこのworktreeで確認した検証結果。再現コマンド・手動操作は [起動手順](../deploy/trade-proof/README.md) を参照。

| 検証 | 結果 |
|---|---|
| Gateway既存テスト（パケット宣言突合を新プロトコルへ拡張） | 554件合格。追加のUnity/Progress JSON契約突合1件も合格。共有LaunchArgsの既存nullable警告1件 |
| 通常モードのAuth→Gateway実通信回帰試験 | 20件合格 |
| backendソリューションReleaseビルド | 成功（増分ビルド時は警告・エラー0件） |
| 一時PostgreSQL + Progress + Auth + 2 Gateway起動スクリプト | SmokeTest正常起動・停止・一時コンテナ削除を確認 |
| Progressの実PostgreSQL TX試験 | 13件合格。競合・冪等性・期限・容量・世代・結果照会・outbox・故意のDB失敗によるrollback・無関係取引の並列実行を検証 |
| 2 Gateway実プロセスE2E | 3件合格。別Gateway取引、同一操作再送、Gateway停止、Progress再起動、旧session拒否、outbox再配送・本人Ack、旧版/なりすまし/未認証HTTP拒否 |
| Unity 6000.3.16f1 EditMode状態機械・接続配線試験 | 関連Client系125件合格。最終Bootstrap修正後、TradeClientStateTests 23件を再実行して合格。Unity全テストの実行結果ではない |
| GPT5.6 Sol独立レビュー | 最終承認済み。DB/Progressの承認後、Unityの応答相関・本人結合・再認証・旧Bootstrap遮断を限定再レビュー。コード実証範囲の承認であり、未実施の2画面目視や負荷試験の承認とは区別する |

DBプロセスが生存した状態で、Progress起動開始から再接続した本人資産の復元まで **710 ms** をこのローカル2クライアント試験で観測した（1回の測定、1分以内の試験上限）。負荷時の復旧保証やDBホストそのものの喪失に対するRPO 0達成とは区別する。応答喪失の一部は、確定済み応答を適用せず同じ操作キーを再送する方法で再現する。全COMMIT位置での強制停止・長時間の負荷試験は未実施。
