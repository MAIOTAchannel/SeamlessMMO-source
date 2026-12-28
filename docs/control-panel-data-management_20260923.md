# 制御パネルのテーブル・アカウント管理

## 受入条件と変更

| 要件 | 対応 |
| --- | --- |
| ZoneServer全体のビルド操作を集約 | ZoneServerグループに1個のビルドボタン。各シーンはビルド状態と個別起動・停止を表示 |
| テーブルを常時表示して選択 | PostgreSQLを既定タブにし、カテゴリ・名称検索付きテーブル一覧を常設 |
| SQL入力なしでデータを変更 | 選択テーブルの列・行・追加編集フォームを表示。空テーブルも列見出しを維持 |
| 対象切替後にも一覧を取得 | 選択targetと一覧取得targetを分離。古い応答を破棄し、再接続・再読み込みで再取得 |
| ログインアカウントも管理 | Auth SQLite users専用タブ。検索・ページング・追加・ユーザー名/パスワード変更・削除 |

Auth管理は固定CLI `--control-panel-users` と標準入力JSONを使用する。管理HTTPポートは追加しない。localは既存DB、docker/k3sは既存Authコンテナに対して実行する。パスワード、salt、hash、iterationは応答・ログに含めない。通常起動時の加算的なrevision列移行と、更新・削除時のrevision比較で同時編集を保護する。通常ログインの最終ログイン日時更新は管理revisionを変えない。

アカウント削除はゲーム進行データの削除を伴わず、発行済みトークンや接続中セッションを即時失効させない。UIにも影響範囲を表示する。

## 確認済み

- PostgreSQL隔離コンテナで実HTTPの追加・検索・更新・削除、複合主キー、bigint保持、同時編集拒否を確認。SQL単体10件と実HTTP1件の計11/11成功。
- ブラウザーで常設テーブル一覧、分類、空テーブル列表示、フォームによる追加・編集、同じテーブルの再読み込み、ZoneServer共通ビルド1個を確認。
- k3sの実PostgreSQLに対して40テーブルの一覧・プレイヤー情報表示を確認。実データへの変更試験はしていない。
- Authの実SQLiteテスト4件でCRUD、既存認証ハッシュとの互換性、パスワードを省略した更新、古いrevision拒否、旧DBの既存行を保持する移行、欠落DBを作成しないこと、UTF-8 BOM付きのCLI入力を確認。
- 元の作業ディレクトリでAuthのDebug/Releaseビルド成功（警告0）。Authアダプタ1件、隔離SQLite実HTTP1件、UI状態8件の計10/10成功、skipなし。日本語ユーザー名、空検索、競合時表示も含む。
- 検証用パネル（8082）と、所有ラベルを確認した検証専用PostgreSQLコンテナは後片付け済み。

## 検証範囲

実データへの変更試験は行わず、CRUDは隔離DBで検証した。Unityの再ビルドは操作集約の表示確認に不要なため実行していない。Dockerの稼働Authコンテナへの管理経路は実装したが、プロジェクトのDocker Compose一式の起動は検証対象外。既存ComposeのAuthにはHTTPS/環境設定の確認が別途必要で、今回その設定を変更していない。

## k3s反映と最終確認

- [Auth配布CI 35751587155](https://github.com/MAIOTAchannel/SeamlessMMO/actions/runs/35751587155) は成功。実SQLite 4/4、ARM64イメージ生成、隔離コンテナでのCRUD・非root起動確認後に公開範囲を変えず既存privateレジストリへpush。
- 対象revision: `16600466f85ce44fbdd83cf7332625576910c164`。
- Authだけを `ghcr.io/maiotachannel/seamless-auth@sha256:bd5f382ad15f487fa37c42ee8d6c34ca969f6a8b2bd6d7bf6b7e24113cb46fc6` へ変更。変更前generation・image・コンテナ名をJSON Patchのtestで照合し、PVC・環境変数・他サービスは変更していない。
- Deployment generation 91 / revision 90、Ready 1/1。Pod `auth-6787489669-85bhl` はRunning、再起動0。`/readyz`成功、`auth_route_metrics_version 1`、`auth_users_total 77`。
- 実パネルのAuth APIで77件・続きなしを確認。公開フィールドはuserId/username/createdAtUtc/lastLoginUtc/versionのみ。全行でversionを確認し、パスワード・salt・hash・iteration・tokenを含まない。
- ブラウザーで25件ずつの一覧、26–50件目へのページ切替、追加フォームの文字数・password入力型を確認。実アカウントを変更せず、フォームはキャンセルした。
- 更新後もGateway/Auth/ZoneManager/Progressの4計測ソースがfresh。8081のパネルはk3s/remoteで起動し、アカウント一覧を表示している。

配布前のARM64検証では、Windows PowerShell 5.1がstdinへ付けるUTF-8 BOMによるJSON解析失敗を検出した。通常のNode stdin経路は成功し、PS5.1経路だけで再現することと先頭バイトを確認。CLIで先頭BOM1文字だけを正規化する修正後、隔離ARM64コンテナへのPS5.1 native pipelineでlist/create/update/delete/listが成功した。CIの失敗段階では新イメージを配布せず、稼働中Authを変更していない。
