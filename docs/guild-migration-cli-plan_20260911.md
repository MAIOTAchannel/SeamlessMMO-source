# Guild migration CLI

`LegacyProgressMigration` は、レビュー済みの親プレイヤー計画とギルド計画を同時に受け取るギルド移行コマンドを提供する。これは実行手順の記録であり、DDL の自動適用、既存状態の採用、修復を行うコマンドではない。

```text
guild-status | guild-dry-run | guild-freeze | guild-apply | guild-rollback-freeze
  --plan parent.json --guild-plan guild.json --journal guild.journal [--output new-file]
```

すべてのパスは完全パスに正規化され、重複・未知・不足した引数は終了コード 2 で拒否される。ターゲット接続は `PROGRESS_POSTGRES_CONNECTION_STRING` のみから取得する。PostgreSQL のレガシーソース接続名は両アーティファクトに記録された環境変数名だけを使用する。出力やエラーには接続文字列、パス、資格情報を含めない。

親計画とギルド計画は `LoadBoundAsync` で束縛を検証してから、共通の親リーダー、親フェンス、ギルドリーダー、ギルドフェンスをアーティファクトの順序で構成する。実行コンテキストを破棄すると、親・ギルドのすべてのリーダーも破棄される。

`guild-status` は最初に読み取り専用のコーディネーター状態を取得する。`Unstarted`、`Freezing`、`Frozen`、`RollingBack`、`RolledBack`、`RecoveryRequired` はそのまま返す。親が前進済みの場合、V1/V2 では `ForwardRequiredV1` / `ForwardRequiredV2` を返す。正確な V3 ではギルドインポーターの読み取り専用検査を行い、`Pending`、`Importing`、`Ready` を返す。

`guild-freeze` は正確な V1 の親 `Frozen` 状態だけで既存のギルドフェンス処理を実行する。`guild-rollback-freeze` は V1 の正確な親フェンス（許可された同一タプルの `RecoveryRequired` を含む）を維持したまま、ギルドフェンスだけを解除する。親が `Ready` / `Completed`、V2、V3 の場合は `RollbackDenied` となり、変更しない。

プレイヤーの `apply`、続く明示的な schema V2 適用、続く明示的な schema V3 適用は別操作である。`guild-dry-run` と `guild-apply` は正確な V3 と親の前進完了後だけ実行できる。dry-run は読み取り専用トランザクションの検査のみで、`Pending` / 空の `Importing` を `DryRunReady`、`Ready` を `ReadyAlreadyApplied` として返す。apply は最初に検査を行い、`Pending` / 空の `Importing` をインポートし、`Ready` は再実行成功として扱う。

`--output` は新規作成のみで、既存ファイルを上書きしない。成功出力は安全な JSON で、コード、プロトコル、schema version、親・ギルド操作 ID、ターゲット ID、計画ハッシュ、インポート状態と件数を含む。歴史的なフィールド名に従い、`sourceManifestSha256` は `GuildBatchManifestSha256`、`batchManifestSha256` は `GuildPlanSha256` を表す。正常・再実行成功・無操作は 0、引数エラーは 2、復旧要求・不明結果・ロック・利用不能・操作後の出力失敗は 3、その他の契約違反は 1 を返す。
