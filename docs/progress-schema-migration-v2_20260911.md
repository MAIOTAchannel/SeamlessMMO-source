# Progress schema version 2 migration

`ProgressSchemaMigration` は V1 を既定として維持する。通常の初期化と既存の監視は変更しない。

```text
ProgressSchemaMigration status
ProgressSchemaMigration apply
```

V2 は明示指定だけで適用する。接続文字列は従来どおり `PROGRESS_POSTGRES_CONNECTION_STRING` から読み、標準出力・標準エラーには接続文字列を出力しない。

```text
ProgressSchemaMigration status --expect-version 1
ProgressSchemaMigration status --expect-version 2
ProgressSchemaMigration apply --to-version 2
```

`apply --to-version 2` は、PostgreSQL 16 の strict V1 catalog、`Ready` cutover state、`Completed` operation、および一致する batch hash を必要とする。`Prepared` または `Active` placement が残る target、empty target、partial target、別 version は拒否する。repair、adopt、downgrade、旧 `auth_session_id` NULL registration の再結合は行わない。

適用は一つの transaction で V2 DDL、Closed placement の `Sealed` backfill、catalog 検査、schema state 更新、service generation の一回だけの増分を確定する。失敗時は rollback し、commit 結果が不明な場合の再実行は strict V2 no-op として収束する。
