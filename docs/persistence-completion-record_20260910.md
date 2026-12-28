# 永続化の追加実装・検証記録

## 担当と設計判断の扱い

今回の子エージェントは明示的に最小コンテキスト (`fork_turns: none`) で依頼した。`capacity_proof` は GPT5.6 Terra / high、`progress_plan` は GPT5.6 Sol / high。既存の `trade_final_review` を継続利用している。継続依頼によってモデルやコンテキスト設定を変更したとは扱わない。

後続の`uuid_invariant`もGPT5.6 Terra / high / fork_turns: noneで作成し、DB制約と通常進行aggregateを担当した。通常所持品APIのレビュー指摘修正は親担当が専用worktreeで実施し、Solが独立レビューした。子エージェントの担当実績と親の修正を混同しない。

`progress_plan` への最初の依頼は既存設計・コードを読み、通常進行の移管範囲を調べる読み取り調査だった。この時点ではSolを正式なプランナーの代行として扱う根拠・承認は未確定だった。今回公開されている子エージェントの選択肢にFable / Opsがないこと、移管案、担当変更の扱いを説明し、2026-09-10にユーザーから「今回に限りSolの代行を認める」と明示承認を受けた。以後の正式な設計工程では今回限りの代行としてSol / high / fork_turns: noneを使用する。承認前の読み取り調査を遡って承認済み工程とは扱わない。

既存の合意済み要件（成功表示前の保存、取引との資産整合、再送時の重複排除）に沿う実証実装と、新しい通常ゲームへの移管判断は区別する。通常ゲーム全体の書き込み主体変更、旧データ移行、公開・運用への切替は今回の調査だけで承認された扱いにしない。

## 検証の区分

共通規約はDriveから直接確認した（キャッシュ利用ではない）。参照先は[AGENTS_20260805-2049.md](https://drive.google.com/file/d/1Cyz6CawZbsxJXr8NTKHwvh0WAruQZtpQ/view)と[naming-conventions_20260711-1955.md](https://drive.google.com/file/d/1pnIDd4oEpDXScRK7evXmESPj_rgBtyH6/view)。Drive正本のプランナー指定はOps、今回ユーザー提示の規約はFable / Opsという相違があるが、いずれも今回の明示的なSol代行承認が優先する。共通規約は変更していない。

- 2クライアント自動デモは実Unityプロセス、通常Auth登録、異なるGateway、Progress応答による正本表示を対象とする。手操作の全項目を検証したとは扱わない。
- 容量測定は実行条件と実測値を記録し、3万CCUの設計目標と区別する。
- DB停止・復旧と同期レプリカの検証は、実際に実行した障害条件だけを証拠とする。
- 報酬保存APIの実証を、通常ゲームの全進行データ移管完了とは扱わない。

## 実行済み

- `80d0df1`: backend CIにProgress PostgreSQL統合テストを追加。solutionに含まれるプロジェクトをReleaseビルド後に実行する。ソースレビュー済み。リモートCIの実行・公開は未実施。
- `dotnet list backend/gateway/GatewayServer.slnx package --vulnerable --include-transitive`: 2026-09-10、終了コード0。対象8プロジェクトで検出なし。実装基点は`1aeebd84`。

- `8932a183`: Gatewayの保存初期化失敗時は終了コード78で停止し、無保存ストアへ自動降格しない。実プロセス起動試験2件と通常Auth→Gateway試験20件が成功。独立レビュー承認済み。
- `83c6a7ea`、`ff765365`: 撃破報酬の同一TX保存基盤と、カタログの実行ファイル基準読込。カタログを持たない作業ディレクトリからの実起動試験も成功。通常ゲームへの接続は未実施。
- `3f72f9d9`、`58728fe0`: 共通domain抽出とDocker配置。関連127件、solution build、実Gateway Docker buildを確認し、独立レビュー承認済み。
- `e8bb0515`: 同期Standby停止時のCOMMIT待ちとPrimary強制停止後の昇格を実証。[実行条件と限界](synchronous-replica-proof_20260910.md)を参照。
- `179b573`: [32/128/512ユーザーの有限HTTP測定とDB復旧](trade-proof-capacity-results_20260910.md)。全条件PASS、原JSON同梱。独立レビュー承認済み。
- `90293aa`: [実Unity 2クライアントの取引と正本資産表示](trade-proof-unity-validation_20260910.md)。両者PASS。自動表示を確認し、手動F8は未確認として区別した。独立レビュー承認済み。
- 共通domainと報酬基盤を統合したProgress PostgreSQLテストは22/22成功。TRXは一時ディレクトリへ退避し、生成物をコミットしない。
- `575d2218`から`458339ff`: 通常所持品8操作、取引との共有操作番号、装備UUID制約、カタログ整合性とO(1)healthを実装。独立Solレビュー承認後、統合作業用ブランチでProgress全70件成功。[Stage2検証記録](ordinary-progress-stage2-validation_20260910.md)を参照。
- `8b74f082`: Status/Quest/Skill/Compendiumのrequest-local aggregate。純粋単体試験7件成功・独立Sol再実行承認済み。DB/HTTP接続は次段階。
- `93499f18`: 正式計画に採集期限、カタログ検証、数値の投影上限、旧データ移行hashの境界を追補。独立レビュー承認済み。
- `b7fc720a`: Gateway向け通常進行HTTP transport。同時16件・待ち32件、待ち1秒・要求3秒、要求4KiB・応答1MiBを既定上限とし、送信内容を固定して自動再送しない。null入力、応答のユーザー/操作番号/確定revision相関、timeout、応答サイズ、queue/cancel回収を26件で検証し、Solも独立再実行して承認した。ユーザー別順序制御・session/handler/UI接続は未実装。
- `fffa288d`、`62ae90b1`: 旧JSONの固定decoder、SQLite/PGの有限snapshot読込、canonical不変条件検証、明示変換計画と決定的asset UUID、SourceManifest/Plan hash、write-fence SQL。実SQLite/PGを含む31件成功・独立再実行承認済み。CLIはinspect/dry-runのみで、実際のfreeze/apply/Readyは未実装。
- `b32f1e1d`: Legacy app/testをsolutionへ追加し、CIに10分上限の専用test stepとTRX出力を追加。統合後Release build成功、CIと同じ`--no-build`で31件成功。独立レビュー承認済み。GitHub上のCI自体は未実行。

Gateway全体テストには既存失敗1件（`GatewayGhostTopologyCoordinatorTests.InterruptedSnapshotRequestsRecovery(timeout:true)`）がある。554/555成功で、基点`1aeebd84`でも独立担当が同じ失敗を再現した。今回の変更による回帰とは扱わず、無関係な修正を混ぜていない。

## 継続中

追補を含む[正式実装計画](ordinary-progress-implementation-plan_20260910.md)はSolの独立レビューを通過した。Stage2とStage4Aは承認統合済み。Stage3の通常進行DB/API接続と、Stage4Bのcanonical importer coreを別worktreeで実装・レビュー中。Gateway向け有限HTTP transportは承認統合済み。

通常進行の全所持品操作、Quest/Skill/Status、旧データimport、Gateway/Zoneの切替は段階実装中。基盤・実証の成功だけで通常ゲームの正本移管が完了したとは扱わない。開発ブランチへの統合とリモートCIも未実施。元の作業ツリーにある別の変更は保持している。
