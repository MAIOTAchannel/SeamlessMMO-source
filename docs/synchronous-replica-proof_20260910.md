# 同期レプリカ・昇格実証

## 再現

Dockerと.NET 10を用意し、リポジトリルートから実行する。

```powershell
./deploy/trade-proof/Test-SynchronousReplica.ps1
```

2つの使い捨てPostgreSQL 16コンテナ、専用ネットワーク、Progressプロセスを生成する。ポート・コンテナ名・パスワード・サービス秘密値は実行ごとに生成し、既存環境を利用しない。パスワードは子プロセス環境に渡す。終了時にプロセス、コンテナとそのボリューム、ネットワークを削除し、結果JSONだけを表示した一時ディレクトリに残す。

## 試験条件と結果

2026-09-10の最終試行は`Passed=true`。Progress実装は取引基盤`1aeebd84`と同じものを使用した。Unityの初回ビルドが同じPCで動作していたため、容量測定の試行としては扱わない。

1. PrimaryとStandbyのストリーミング接続を確認し、`synchronous_standby_names = 'FIRST 1 (standby)'`、`synchronous_commit = 'remote_apply'`を確認した。
2. Standby停止後にProgressへ取引作成を要求した。2秒後にもHTTP要求が完了せず、`pg_stat_activity.wait_event = 'SyncRep'`を確認した。単なるHTTP遅延を同期待ちの証拠にはしない。
3. 同じStandbyを再開すると、保留要求が`Created / Recorded=true`で完了した。
4. Aのポーション1個とBの25 Goldを交換し、`Completed / Recorded=true`を確認した。Aは125 Gold・4個、Bは75 Gold・6個となった。
5. Primaryへ`SIGKILL`を送り、既存Standbyを昇格した。後継Progressで両者の正本スナップショットが完全一致し、元の取引作成コマンドを再送して同じ取引IDの記録済み結果を得た。

記録値: `CommitWaitObserved=true`、`CommittedAssetsPreserved=true`、`ScriptedRecoveryMilliseconds=4122.9836`。計測区間はPrimary強制停止の直前から、昇格、後継Progress起動、資産読込、同一コマンド再照会の完了まで。利用者の成功表示より前に同期先への反映を待つ仕組みは、PostgreSQLの[同期レプリケーション仕様](https://www.postgresql.org/docs/16/warm-standby.html#SYNCHRONOUS-REPLICATION)に基づく。

## 保証範囲

同一Dockerホスト上でのPrimaryプロセス強制停止とスクリプトによる昇格を実証した。PC・ストレージ・拠点の同時喪失、故障検知、自動リーダー選出、自動フェイルバック、分断時の旧Primary排除を実装したものではない。旧Primaryを停止してから昇格しており、復旧時間に人間の判断時間は含まない。3万CCUや本番環境のRPO/RTOを保証する値として利用しない。昇格後は単独Primaryとなるため、同期冗長性の再構成も別途必要となる。
