# Canonical schema の明示的な初期作成

就職作品の検証用実装。SchemaVersion 1 は現在の Progress 基盤と cutover state / operation / schema metadata を対象とする。Gateway / Zone / Unity の全面移管や、Stage 5 の consumer / Auth metadata / Prepared cancel は含めない。これらは後続の明示的な schema migration の対象である。

## 操作

接続先は `PROGRESS_POSTGRES_CONNECTION_STRING` から取得する。接続文字列を引数や成果物へ書かない。

```powershell
dotnet run --project backend/gateway/ProgressSchemaMigration -c Release -- status
dotnet run --project backend/gateway/ProgressSchemaMigration -c Release -- apply
```

`status` は読み取り専用で、PostgreSQL 16、記録済み schema version / fingerprint / PostgreSQL major、実 DB の object 集合と定義が一致する場合だけ `SchemaReady` を返す。これはスキーマの一致確認であり、旧データの移行完了やゲーム状態の正しさを示すものではない。検査 transaction は `REPEATABLE READ` と `SET LOCAL search_path = pg_catalog` を使用するため、接続側の search path にある同名関数で catalog inspection や advisory lock の意味が変わることはない。

`apply` は専用の物理接続で cutover の排他 advisory lock を try 取得し、空の target だけに単一 transaction で DDL と metadata を作成する。接続はすべての終了経路で破棄し、lock を残さない。既に厳密一致する target への再実行は、読み取り確認だけで `SchemaReady` を返す。既存の unversioned / 部分 / 不一致 schema は修復、採用、削除しない。COMMIT の結果が不明な場合も、同じ target への再実行と status により、完全一致の成功済み状態を確認できる。

空の既定 public schema と extension 所有の object は許容する。その他の schema や、期待する canonical 集合にない user object は拒否する。extension 所有の relation に後から追加した非 extension trigger も、空 target として扱わない。

## PostgreSQL catalog inventory

manifest は PostgreSQL 16 の fresh target から固定した schema-scoped object address の順序付き集合である。各 address は `pg_identify_object_as_address` から作り、OID、所有者、行データ、時刻を保存しない。同一 `REPEATABLE READ` snapshot で fingerprint と manifest を読む。

inventory は relation、function、type、constraint、collation、conversion、operator、operator class / family、extended statistic、text search configuration / dictionary / parser / template、trigger、rewrite rule、policy を対象とする。継承は version 1 で対応しないため、`trade_proof` の親子 relation は manifest の拒否 entry として扱う。

extension の除外は extension の直接 member（`deptype = 'e'）と、その member の internal child（`deptype = 'i'）だけに限定する。auto、normal、extension reference dependency を伝播して user DDL を隠すことはしない。内部 FK trigger は OID を含む不安定な address を持つため、constraint と fingerprint の内部-trigger definition で検証する。

| 終了コード | 意味 |
|---|---|
| 0 | schema 作成成功、または厳密一致を確認済み |
| 1 | version / 定義 / 空 target 条件の不一致、または cutover lock 競合 |
| 2 | 引数・接続設定の不足 |
| 3 | DB 接続不可、期限切れ、COMMIT 結果不明を含む実行失敗 |

stdout / stderr は固定 code と usage だけを出力する。DB driver の例外本文や接続秘密は出力しない。

## 検証範囲

DDL は Shared の `ProgressCanonicalSchema` と `ProgressCutoverSchema` から構成し、schema tool と Progress が同じ source を compile link する。PostgreSQL 16 の fresh DB から生成した object manifest と定義 fingerprint をコードへ固定する。定義には column、constraint、index、sequence ownership、function、trigger の enabled state、type などを含め、OID、所有者、row data、時刻は比較に含めない。

実 PostgreSQL と実 CLI process による試験では、fresh 作成、厳密再実行、既存データ保持、読み取り専用 status、排他 lock 競合、extension object の許容、予期しない type / schema / trigger の拒否、欠落 table / constraint / index、無効化・no-op 化された trigger function、column 定義差分、sequence ownership 差分、秘密値を出さないエラー経路を確認する。別 fresh database の manifest pin 一致、extension relation への後付け DDL、catalog shadowing、aggregate、operator、collation、conversion、operator class / family、extended statistic、text search object、policy、inheritance の直接拒否も確認対象である。

この文書時点では Canonical runtime の非補正 startup と全 endpoint の mode 接続は別の実装・レビュー工程である。既存 `ProgressDatabase.InitializeAsync` の全経路を安全な Canonical startup とみなしてはならない。実サービスデータへの実行は行っていない。
