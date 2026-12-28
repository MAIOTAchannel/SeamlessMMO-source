# AAA計画29: クエスト定義の起動前検証（限定実装）

2026-09-30。基点は `ae87c3383c78e309d309c25600490d16eedebf7e` と現行未コミット作業ツリー。指定README、ロードマップ、計画13/29、計画書レビュー、正本 `AGENTS_20260909-1633.md` を確認した。StarterTown分割・進行連携に多数の既存変更があるため、最初の変更はクエストカタログ検証に限定した。Unityは6000.3.16f1、SDKは.NET 10.0.301。Unity Editorの操作・既存プロセス停止は行っていない。

## 実装と判断

AC-29-1のうち、クエストJSON単体の不正検出を実装した。`QuestCatalog` は配列内のnull、未定義数値目的種別、負の経験値報酬をエラーとして返す。失敗時に部分カタログを返さない。負報酬は従来の0への補正から拒否へ変わる。既存の正常データ、定義済み数値種別、大文字小文字、報酬省略・0、VisitZone目的数補正を維持する。

`tools/QuestCatalogValidator` は同じパーサーソースを直接使う読取り専用CLI。重複ID、未定義依頼人・前提クエスト、循環も既存ロジックでゲーム起動前に検査できる。新たなDB表・通信契約・認証・ネットワーク設定は追加しない。

変更ファイル:

- `backend/gateway/GatewayServer/QuestCatalog.cs`
- `backend/gateway/GatewayServer.Tests/QuestCatalogValidationTests.cs`
- `tools/QuestCatalogValidator/Program.cs`, `QuestCatalogValidator.csproj`, `.gitignore`, `README.md`
- 本文書

## 実測検証

専用worktreeで検証し、今回の差分だけを元のツリーへ反映した。既存変更を破棄・上書きしていない。

- HEAD基準のクエスト関連テスト: **145件成功、失敗0、skip0**。今回の新規8ケースを含む。
- 現行の未コミットBackend/共有ソースを隔離先へコピーしたクエスト関連テスト: **158件成功、失敗0、skip0**。`dotnet test backend/gateway/GatewayServer.Tests/GatewayServer.Tests.csproj -c Release --filter "FullyQualifiedName~Quest" --no-restore`。
- CLI: **13ケース成功**。現行6件のカタログ、help、引数なし・過多、存在しないファイル、負報酬、未定義数値種別、nullクエスト・目的、不正JSON、未定義前提、重複ID、循環を終了コード込みで確認。
- `git diff --check`（今回の追跡ファイル差分）成功。独立担当の読取りレビューで重要指摘なし。

最初のビルドは疎なworktreeに共有ソースが不足して失敗し、必要なソースを展開して解消した。現行コピーの初回テストでは`PreserveNewest`により出力先に旧5件カタログが残り、期待6件のテスト1件が失敗した。隔離コピーの日時を更新して再実行し、158件すべて成功した。元のカタログは変更していない。既存ソースのnullable等の警告は残る。

証跡: `outputs/aaa-mmorpg/29/quest-preflight-20260930-163101/cli-results.json`（ケース別結果・ソース/build hash）と `quest-current-snapshot.trx`。outputsはGit追跡対象外。検証worktreeは `P:/UnityProjects/SeamlessMMO/.worktrees/catalog-preflight` に保全している。Tempへの移動はドライブをまたぐためGitが`Improper link`で失敗し、移動していない。`.worktrees/`は元ツリーでは未追跡として表示されるため、コミット対象へ含めない。

ユーザーの一時中断指示によりここで停止した。今回起動したテスト・CLIプロセスは終了済み。追加実装・テストは再開指示まで行わない。本文書は中断チェックポイントであり、最終完了宣言ではない。

## 未検証と次の範囲

AC-29-1全体、AC-29-2/3、AAA全体の完了ではない。全Gateway/Progressテスト、実DB、旧セーブ、Unity EditMode/PlayMode・実Player、複数Client E2E、公開・push・デプロイは今回未実施。

次は敵・ゾーン・素材・レシピ・装備の権威あるカタログを確定し、クエスト目的とProgress報酬カタログの参照不整合を起動前CLIから検出する。現在のStarterTown変更を統合する担当と参照元・版の契約を合わせてから着手する。

復元は今回の `QuestCatalog.cs` 差分のみを戻し、上記の新規ファイルを除く。既存StarterTown変更・カタログ・セーブ・outputsには触れない。
