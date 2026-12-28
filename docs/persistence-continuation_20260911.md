# 永続化実装の継続状態（2026-09-11）

> この文書は作業途中の履歴です。以下の「現在」「未承認」「未統合」は記録時点を指し、最新状態ではありません。2026-09-12 の統合状態と残作業は [継続記録](persistence-continuation_20260912.md) を参照してください。

## 今回の検証

- `ProgressServer.Tests` を依存プロジェクト込みで Release ビルドし、警告 0・エラー 0。
- `ProgressRuntimeSettingsTests` は 34/34 成功。モード・フラグの厳密な解析、実プロセスの不正モード終了コード 78、スキーマ異常検知の保持を確認。
- 初期の全体試験は 250/250 成功。後続修正後は 270 件中 269 件が成功し、唯一の Docker ポート競合は単独再実行で成功した。outage 試験以外の起動ケースを動的ポートへ戻し、起動試験 10/10 も成功。意味的破損の専用試験は 23/23、StatusLimit は 2/2 成功。その後の最終 3 系統（domain 順序、v1 職業値、scalar 型）修正後は Release 0 warnings/errors、focused 6/6、全 Progress 276/276 が成功し、Sol の独立最終再レビューで runtime 全範囲が承認された。
- 実 PG で Canonical 起動の無変更拒否、正常起動、移行排他、異常検知後の不可逆停止、一時 DB 停止・復旧を確認した。再起動試験は同じ接続先を維持する固定ホストポートを使う。
- 通常操作・取引・v1/v2 報酬の保存済み結果破損検知、正常な保存済み結果の再取得、切替中の Trade 読み取り副作用の拒否、実 HTTP の Proof 取引入場から通常入場への接続を確認した。
- rule と拡張機能テーブルへの後付け index/constraint を含む検査試験を実 PG で実行済み。inventory の補足変更も再検証済みで、独立レビュー中。
- 新設 `ProgressSchemaMigration` の transitive dependency を含む NuGet 脆弱性照会で、該当パッケージなし。
- `git diff --check` にエラーなし。

## スキーマ候補のレビュー

`fbd0d97b` は独立 Sol レビューで未承認となり、後継の未コミット修正を進めている。manifest に含まれないユーザーオブジェクトの検査漏れを同原因の二度目の差し戻しとしてプランナーへエスカレーションし、今回のみ承認済みの Sol 代行で以下の設計を決定した。初期 SQL の search_path 固定不足も修正した。

独立 Sol レビューでもスキーマ試験 45/45 は成功したが、HasUnexpectedObjectsAsync 単独入口の transaction/search_path 保護と、lock_stack_identity 関数の組み込み関数修飾・search_path 固定の 2 件を指摘した。Terra が修正し、fresh PG16 から fingerprint を `7c20a03e50f09d6db41df92b15e0f941341bef092e3b09b1e469d5b36b66a82c` に更新。2 DB 一致、単独入口、shadow 下の stack lock を含むスキーマ試験 47/47 が成功。独立 Sol は差分と直接回帰を確認し、このスキーマ範囲を承認した。同 worktree の runtime 検証と競合するため、47 件の独立再実行は行わず作者結果を採用した。

スキーマ範囲は承認済み、runtime 範囲は再レビュー待ち。統合用 `codex/persistence-completion` にはまだスキーマ候補を取り込んでいない。

### Sol 代行プランナーの決定

検査対象は PG16 の schema に属するユーザー DDL オブジェクトとする。namespace を持つ `pg_namespace/class/proc/type/constraint/collation/conversion/operator/opclass/opfamily/statistic_ext/ts_config/ts_dict/ts_parser/ts_template` と、relation に付属する trigger・rewrite・policy を閉じた inventory として検査する。継承 edge は version 1 では拒否する。

OID を保存せず `pg_identify_object_as_address` の型・名前・引数を固定 manifest にする。別途、現在の定義 fingerprint を同じ RepeatableRead snapshot で照合する。拡張機能の直接 `e` 所有と内部 `i` 子だけを除外し、`a/n/x` には所有を伝播しない。明示的に `ALTER EXTENSION ADD` されたオブジェクトは拡張機能所有として許可する。

Inspector の各入口と CLI の transaction 冒頭で `search_path=pg_catalog` を固定する。transaction 前の advisory lock や metadata probe は `pg_catalog` 修飾する。各 catalog 種別、拡張機能への後付けオブジェクト、search_path shadowing を実 PG で試験し、二つの fresh PG16 で manifest 一致を確認してから承認する。

cluster/database/role/ACL/comment/security-label/publication/subscription/行データ/統計値、拡張機能所有オブジェクト自体の改変、superuser による検査中 DDL 競合は今回の schema 定義検査の保証外。PG 全 system catalog の完全性を証明したとは扱わない。inventory 方式を実装し、OID を含む内部 FK trigger 名は固定 address 一覧から除外、既存の定義 fingerprint で別途検証する。

依存種別の根拠: [PostgreSQL 16 pg_depend](https://www.postgresql.org/docs/16/catalog-pg-depend.html)。オブジェクト識別の根拠: [PostgreSQL 16 object addressing](https://www.postgresql.org/docs/16/functions-info.html)。

## Journal

別 worktree `P:/UnityProjects/SeamlessMMO-cutover-journal` に Terra が Journal と専用テストを実装。初回レビューでヘッダー上限、入力コピー、読込上限、復旧時のファイル再 open 競合を指摘し修正した。

差し戻し修正後、作者の Release 専用試験は 10/10 成功。独立 Sol 再レビューでも 10/10 成功し、上記指摘の修正と影響範囲の確認を経て、この Journal 2 ファイルの限定範囲は承認された。移行処理全体の承認ではない。

作者 commit `c8d9f162` を Sol リーダー工程で統合し、統合先 HEAD は `b01e705c5e044631ae829417ac84fbc41857172b`。統合先でも専用 Release テスト 10/10 と diff-check が成功し、作業ツリーは clean。

## Docker と現在の作業

前回は Inference manager の `dockerInference` ソケットを開く際に Docker Desktop がエラーとなった。DB データの削除、初期化、factory reset は行っていない。

継続指示後、Docker Engine 29.6.2 への接続と実 PostgreSQL コンテナの起動を確認した。復旧操作の原因は断定していない。破棄済み DataSource の readiness 回帰は修正・検証済み。

Stage4C1-b source fence は別 worktree で、解除後の関数残留、schema 未修飾、解除結果不明からの再開を独立レビューで指摘して修正した。作者・独立レビューの Legacy 全体試験は 65/65 成功したが、接続先と owner の物理 source identity を照合していない問題が残り未承認。Sol 代行プランナーが Reader と共通の identity 計算と DDL 前照合を承認し、修正中。Auth v3 の入力長の早期制限と Base64URL 正規形検証は修正済み。単体 41 件・E2E 2 件が成功。独立 Sol も単体 41 件と差分を確認し、Auth v3 の範囲を承認した。

runtime の追加レビューでは、保存済み結果と row metadata / 対象 user / snapshot の照合、型不一致・必須 row 欠損の停止処理が差し戻された。Terra が直接回帰を含めて修正し、上記の関連・全体試験を完了。Sol の最終再レビューで runtime 全範囲が承認された。

Auth は `08039cb`、スキーマ追補は `70661e7`（初期候補 `fbd0d97b` に適用）、source fence は `c6571e4` として Terra がコミットした。Source の catalog shadowing 修正も Sol が独立 17/17 と差分を確認して承認済み。Legacy 全体は作者 70/70 成功。各コミットは Sol リーダーが統合し、統合 HEAD は `8140189a`。統合後 Release build、Legacy 70/70、Auth 41/41 と E2E 2/2 は成功。

ただし統合先のスキーマ試験は 24/47 成功・23 件失敗となり、スキーマ承認は撤回。C# raw SQL の混在改行が Git checkout で CRLF へ揃い、PostgreSQL 関数本体の fingerprint を変える問題を確認した。Sol 代行プランナーは、公開する実行 SQL を LF へ正規化し、fingerprint 側の値を正規化しない修正を承認した。実行 SQL 正規化は `289b6479` として commit し、統合先では `d34d23b2`。新 pin は `c0f69ebeb9a6d008024299e96189401d68333b81c9c12e4736f9d694755f404b`。作者の Inspector 41/41・CLI 7/7 と LF/CRLF 同値を確認し、Sol が統合先の clean checkout で Release build と実 PG 48/48 を完了し、最終承認した（13分42秒、並行 Docker 検証下）。orchestration 側にも `0b1c416f` として反映済み。

## 保存結果の形状に関する追加決定

保存結果の意味的破損に関する二度目の指摘を Sol 代行プランナーへ上げ、生成経路ごとの outcome と必須データを固定した。Normal は操作別の合法 outcome を照合し、成功は Player 必須、拒否は Player を持たない。v2 Event は成功・NoChange だけ Player を持ち、LimitReached を含む拒否は持たない。Trade は状態を返す結果に Trade と Player を必須とし、保存行の trade_id を返却 Trade に一致させる。既存の曖昧な proof 結果形式は、空の canonical target への切替・未運用作品という境界で今回正規化する。DB から欠損した既存 status を reward 処理で作り直さない。

## 次の工程

1. スキーマ・runtime の独立再レビューを完了し、指摘があれば修正する。
2. source fence の承認後に coordinator、artifact/importer、CLI 接続を順に進める。
3. Auth v3、consumer fencing、Gateway / Zone の通常進行接続とギルド外部化を既存の承認済み設計に従って進める。
4. 実 Unity / 障害復旧 / Gateway DB 接続ゼロを確認し、承認済み差分をローカル統合する。

全体の実装完了や 3 万同時接続の実証を示すものではない。
