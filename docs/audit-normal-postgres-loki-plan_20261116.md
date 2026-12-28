# 監査ログの簡素化計画（Normal 基本・PostgreSQL + Loki）

2026-11-16 作成（同日改訂：ProgressServer にログの取り込み口を足す案を取り下げ、収集ツールで運ぶ構成に変更）。状態: 計画（未着手、§4 の D1〜D7 はすべて確定）。対象: `backend/AuditLog` と、それを使っている各サーバー・Unity・制御パネル・CI・配備定義。

## 1. 目的

自作の監査ログ基盤（collector、耐久 journal、専用スキーマ8世代、隔離、importer）の管理工数をなくす。記録する範囲は Normal を基本にし、Full は調査対象のプレイヤーだけに期限付きで使う。

- 各サーバーは、イベントを1行 JSON で標準出力に書くだけにする。ログを運ぶ処理や保存する処理を、ゲームのサーバーに持たせない。
- 収集ツールが標準出力を読み、Normal のイベントを PostgreSQL に、すべての行を Loki に送る。
- Grafana から、PostgreSQL は SQL で、Loki は LogQL で調べる。
- 負荷計測は既存の Prometheus に任せる。

## 2. 現状（2026-11-16、ブランチ `refactor/gateway-legacy-removal` で確認）

### 2.1 本番では動いていない

- `RuntimeLoggingProcess.StartFromEnvironment` は `AUDIT_POLICY_BASE_URL` が未設定なら null を返す（`AuditLog.Runtime/RuntimeLoggingProcess.cs:77-78`）。
- ゲームサーバー用の `deploy/k8s` に `AUDIT_` で始まる設定も `PROGRESS_ITEM_AUDIT_ENABLED` もない。あるのは未適用の雛形 `deploy/k8s-audit` と `deploy/docker/auditserver.Dockerfile` だけ。
- collector は `127.0.0.1:39186` 固定で、別 Pod から届かない（`deploy/k8s-audit/README.md`）。

### 2.2 AuditLog を使っている箇所

| 利用元 | 場所 | 内容 |
| --- | --- | --- |
| Gateway | `GatewayServer.cs:663-664`、`5331-5333`、`RemotePlayerIntentGate.cs` | 監査が有効なときだけ、ゾーン入場の前に `Zone.Join` の記録を journal に書き、成功するまで入場を待つ（期限5秒、失敗すると `ProgressUnavailable` で拒否）。無効なら素通し |
| Progress | `Program.cs:283-300`、`ItemAcquisitionAudit.cs` | `PROGRESS_ITEM_AUDIT_ENABLED=1` のとき、アイテム取得（`Inventory.ItemAcquired`）を業務トランザクション内で `trade_proof.item_acquisition_audit_outbox` に書き、collector へ配送してから削除する |
| Auth | `AuthServer.cs:112` | runtime の起動だけ。認証操作の記録は別の `AuthAuditLog`（標準出力への1行 JSON）が担っており、AuditLog とは無関係 |
| ZoneManager | `ZoneManagerServer.cs:195` | runtime の起動だけ |
| Unity サーバー | `Server.cs:37`、`ServerCombatSystem.cs:385`、`CombatAuditProjection.cs`、`ProjectileMovement.cs` | 戦闘（ダメージ・死亡）の記録 |
| Unity クライアント | `Client.cs:951` ほか | `RuntimeLoggingBridge` の取り付け |
| Unity 共通 | `Assets/_Shared/Scripts/Logging/` の9ファイル | bridge、方針、journal、checkpoint、資源計測 |
| 制御パネル | `logging-management.js`、`local-audit-launcher.js`、`audit-producer-bridge.js`、`audit-producer-slots.js`、`feature-availability.js`、`server.js`、`control-panel*.cmd` | 取得量の変更画面、ローカル collector の起動、producer の資格情報の割当 |
| ビルド | 5つの csproj（Auth 26行目、ZoneManager 24行目、Progress 39行目、Gateway 103行目、GatewayLegacyProofServer 101行目）、4つの Dockerfile、`GatewayServer.slnx:7-10` | `AuditLog.Runtime` への参照 |
| テスト | `GatewayPlayerIntentHookTests`、`ItemAcquisitionAuditTests`、`ServerEventItemAuditTests`、`ItemAuditSchemaStartupTests`、Unity の `ZoneAuditLifecycleTests` と `ZoneAuditJournalTests` | 上記の呼び出し箇所のテスト。P2〜P3 で書き換えるか削除する |
| CI | `backend-cicd.yml:100-166` | AuditLog のテスト4プロジェクトと、証拠ハーネス付きの3ステップ |
| ツールと資料 | `tools/player-audit`、`docs/player-audit`（約770ファイル） | 受入ハーネスと検証記録 |

`backend/AuditLog` は13プロジェクトで、各プロジェクト直下の C# だけで約24,000行ある。

仕様書と `AuditLog.Runtime/README.md` には取引・フレンド・ギルド・住宅などの記録も書かれているが、このブランチのゲームサーバー側で確認できた呼び出しは上の表のとおり。`claude/audit-6b-quarantine-0b54f7` など、監査関連の未マージのブランチが残っている。

### 2.3 保存と監視の現状

- Pi の k3s に kube-prometheus-stack（Prometheus と Grafana、Alertmanager は停止）が入っている（`deploy/pi/import-and-deploy.sh:86-114`）。Loki もログの収集ツールも入っていない。
- 業務 DB は `progress-postgres`（`postgres:16-alpine`、PVC 4Gi、データベース名 `progress`、`deploy/k8s/postgres.yaml`）。
- Progress のスキーマ検査は、`progress` データベースに `public` と `trade_proof` 以外のスキーマがあると拒否する（`backend/Shared/ProgressSchemaInspector.cs:159`）。`trade_proof` の中身は版ごとの定義と照合される。
- ZoneServer は i3 で動いており、Pi の k3s の外にある。Pi の SD カードは使用率が高く、2026-10-21 に I/O 詰まりを起こしている。この2点は過去の記録によるもので、今回は実機で確認していない。

## 3. 目標の構成

各サーバーの責務は「イベントを1行 JSON で標準出力に書く」までとする。ProgressServer を含め、どのゲームサーバーもログの取り込みや保存を受け持たない。

| 記録するもの | 出し方 | 保存先 | 調べ方 |
| --- | --- | --- | --- |
| Normal のイベント（入場、アイテム取得、戦闘結果、拒否、認証操作） | 各サーバーが標準出力へ1行 JSON | 収集ツール経由で PostgreSQL と Loki の両方 | Grafana の PostgreSQL データソース（SQL） |
| アプリ出力、例外 | 標準出力 | Loki | Grafana の Loki データソース |
| 調査対象の Full の記録（全 tick の位置など） | 標準出力へ1行 JSON | Loki | 同上。`operationId` と時刻で PostgreSQL 側と照らす |
| CPU・メモリなどの負荷計測 | 既存のメトリクス | Prometheus | Grafana |

収集ツールは Fluent Bit を第一候補にする。公式の出力プラグインに PostgreSQL と Loki の両方がある。PostgreSQL 出力は、タグ・時刻・本文（jsonb）の3列のテーブルに1行ずつ INSERT する方式で、テーブルはプラグインが作る（[Fluent Bit の PostgreSQL 出力](https://docs.fluentbit.io/manual/data-pipeline/outputs/postgresql)）。Vector にも PostgreSQL 向けの出力がある（[Vector の postgres sink](https://vector.dev/docs/reference/configuration/sinks/postgres/)）が、挿入の方式は未確認。

設計上の決めごと：

- **イベントの行と普通のログ行を区別できるようにする**。イベントの行には決まった目印の項目を入れ、収集ツールはその行だけを PostgreSQL に送る。
- **列はビューで作る**。保存は jsonb のままにし、プレイヤーID、操作ID、イベント種別などはビューと式の索引で取り出す。
- **重複はビューで落とす**。収集ツールは再送時に同じ行を2回入れることがあるので、イベントIDで1件にまとめる。
- **古い行は定期的な DELETE で消す**。日次パーティションは作らない。
- **耐久 journal は持たない**。標準出力に書いた行は、コンテナのログファイルに残り、収集ツールが読んだ位置を覚えて続きから送る。
- **秘密の除外は今の方式を引き継ぐ**。イベントは型付きの項目からだけ組み立て、自由な文字列や生のパケットを入れない。
- **Gateway は記録の成功を待たずに入場させる**。今の「journal に書けるまで入場を待つ」動作はやめる。

## 4. 判断した点

D1〜D7 はすべて 2026-11-16 にユーザーが確定した。D1 は 2026-11-18 にユーザーが変更した。比較した案と元の判断は経緯として残す。

### D1. イベントのテーブルをどこに置くか

**確定（2026-11-18 に変更、ユーザー判断）：i3 の専用インスタンスに置く。** i3 に `gamelog` 専用の PostgreSQL 16 を Docker で立てる（`deploy/i3/gamelog/`）。

- 変更の理由: Pi の SD カードの容量と書き込みの遅さ、業務 DB との WAL の共有。Pi は 32GB の SD カード 1 枚で、ルートは 82% 使用している。k3s の local-path は容量を制限しないので、`gamelog` が増えるとルートの空きを直接食う。書き込みも既に遅い（`DiskWriteLatencyDegraded` が発火中。1 回の書き込み待ちが平均 36〜130ms）。同じインスタンスに置くと、業務 DB の `progress` と WAL を共有する。
- 置き方: 待ち受けは `192.168.0.50:15433` と `127.0.0.1:15433`（i3 の 5432 は別のサービスが使用中）。データは固定サイズ 8G のループバックボリューム（ZoneServer の outbox と同じ HDD を食い尽くさない）。メモリの上限は 512m。`synchronous_commit=off`。接続は pg_hba で、`gamelog` の 3 ロールを Pi と i3 自身からだけ許可する。
- 業務 DB の `progress` には、新しいスキーマもテーブルも足さない。

| 案 | 内容 | 長所 | 短所 |
| --- | --- | --- | --- |
| A（2026-11-16 に確定、2026-11-18 に取り消し） | 同じ PostgreSQL インスタンス（Pi の `progress-postgres`）に `gamelog` データベースを作る | スキーマ検査に影響しない。新しい Pod が要らない | 業務 DB と同じディスクと PVC（4Gi）、WAL を使う |
| B | 別の PostgreSQL インスタンスを立てる | 検索の負荷とディスクを業務 DB から分けられる | 運用する DB が1つ増える |
| B'（2026-11-18 に確定） | B のうち、インスタンスを i3 に Docker で置く | Pi の SD カードを使わない。i3 の Fluent Bit から同じホストで書ける | Pi の Fluent Bit・保持削除・Grafana が LAN をまたぐ。i3 の HDD を ZoneServer と分け合う |

どの案でも、書き込むのは収集ツールだけで、INSERT 専用のロールを使う。Grafana は読み取り専用のロールを使う。

経緯: 2026-11-16 に A で確定した。`progress` データベースには置けないので（新しいスキーマやテーブルを足すと、Progress のスキーマ検査に引っかかる。§2.3）、同じインスタンスの別のデータベースにする判断だった。配備後に Pi の SD カードの容量と書き込みの遅さが分かり、2026-11-18 に i3 の専用インスタンスへ変更した。

### D2. Normal のイベントを SQL に入れるか

**確定（2026-11-16、ユーザー判断）：A。収集ツールが PostgreSQL と Loki の両方に送る。**

| 案 | 内容 | 長所 | 短所 |
| --- | --- | --- | --- |
| A（確定） | 収集ツールが PostgreSQL と Loki の両方に送る | サーバー側は標準出力に書くだけ。SQL で全イベントを突き合わせられる | i3 の収集ツールから PostgreSQL へ届く経路と、INSERT 専用の鍵が要る |
| B | Loki だけに送る | 経路も鍵も最小。PostgreSQL が要らない | 複数イベントをまたぐ SQL の検索ができない |
| C | ログ専用の小さな取り込みサービスを新しく作る | 重複排除や検証をサーバー側で厳密にできる | 自作のサービスが1つ増える。collector を作り直すことになる |

i3 から PostgreSQL への経路と鍵は権限とネットワークの変更にあたるので、独立レビューを通す。2026-11-18 の D1 の変更で、i3 の収集ツールは同じホストの PostgreSQL（`127.0.0.1:15433`）へ書くようになった。ホストをまたぐのは Pi の収集ツール・保持削除・Grafana から i3 への通信になった（D3）。

### D3. Loki をどこに置くか

**確定（2026-11-16、ユーザー判断）：i3 に置く。**

Pi は SD カードの I/O 詰まりの前歴があるので、Pi には置かない。収集ツールは Pi の k3s と i3 の両方に入れる。この配置で、ホストをまたぐ通信は次のとおりになる（2026-11-18 の D1 の変更後）。P1 で経路と認証の方式を決め、独立レビューを通す。どれも LAN を通る（Pi は Tailscale に入っていない）。

| 通信 | 向き | 用途 |
| --- | --- | --- |
| Pi の収集ツール → i3 の Loki（`192.168.0.50:3101`、Basic 認証のプロキシ） | Pi から i3 | Pi 上のサーバーのログを送る |
| Pi の収集ツール → i3 の PostgreSQL（`192.168.0.50:15433`、`gamelog_writer`） | Pi から i3 | Pi 上のサーバーの Normal のイベントを送る |
| Pi の保持削除 CronJob → i3 の PostgreSQL（`gamelog_cleaner`） | Pi から i3 | 古い行の削除と容量の確認 |
| Pi の Grafana → i3 の Loki | Pi から i3 | ログの検索 |
| Pi の Grafana → i3 の PostgreSQL（`gamelog_reader`） | Pi から i3 | イベントの SQL 検索 |

2026-11-16 の配置では「i3 の収集ツール → Pi の PostgreSQL」（SSH トンネル経由）があった。D1 の変更で無くなり、i3 の収集ツールは同じホストの PostgreSQL へ書く。

i3 では ZoneServer が動いているので、Loki のメモリとディスクの使用量に上限を設け、ZoneServer の tick に影響が出ないことを P3 で確かめる。

### D4. Full の対象者をどう切り替えるか

**確定（2026-11-16、ユーザー判断）：対象プレイヤーIDと期限の一覧を設定ファイルで持つ。**

今は AuditLog が、設定の配布、期限、適用の確認、変更の監査まで持っている。これを「対象プレイヤーIDと期限の一覧」に単純化する。一覧は設定ファイルとして置き（k3s は ConfigMap、i3 はファイル）、各サーバーが定期的に読み直す。変更したことは、変更そのものをイベントとして記録に残す。サーバー単位の Off と Normal は環境変数で切り替える。

### D5. クライアント側の記録を続けるか

**確定（2026-11-16、ユーザー判断）：やめる。**

Unity クライアントにも bridge が入っている。クライアントの申告はサーバーの判定の証拠にならないうえ、クライアントの標準出力は収集できないので、クライアント側の bridge は外す。

### D6. AuditLog のコードと資料をどうするか

**確定（2026-11-16、ユーザー判断）：コードとツールは削除し、資料と出力は残す。**

- `backend/AuditLog`、`tools/player-audit`、制御パネルの監査まわりは削除する。git の履歴には残る。
- `docs/player-audit` は検証の記録なので残す。
- `outputs/player-audit` は、以前のユーザー決定どおり削除しない。
- 監査関連の未マージのブランチは、この計画では触らない。

就活資料でログ基盤を主役にしている場合、撤去後は「稼働中の自作基盤」とは書けなくなる。資料の書き方はこの計画の対象外とする。

### D7. Progress のアイテム取得の記録をどう出すか

**確定（2026-11-16、ユーザー判断）：A。コミットが成功した直後に、標準出力へ1行 JSON を書く。**

今は、業務の変更と同じトランザクションで outbox に書いている。

| 案 | 内容 | 長所 | 短所 |
| --- | --- | --- | --- |
| A（確定） | コミットが成功した直後に、標準出力へ1行 JSON を書く | Progress からログの配送処理がなくなる。他のサーバーと同じ出し方になる | コミットの直後、行を書く前にプロセスが落ちると、その1件の記録が失われる |
| B | outbox への書き込みを残し、Progress が自分の outbox の行を標準出力に出してから消す | 業務の変更と記録が必ず対になる | Progress に配送の処理とテーブルが残る |

どちらでも、進行データそのものは業務 DB に残る。失われうるのは「いつ何を取得したか」の履歴の行だけである。

## 5. 進め方

上から順に進める。P3 まで終えた時点で、新しい経路で記録が Grafana から見える状態になる。

### P0. 着手前の準備

- Gateway Legacy 撤去（`docs/gateway-legacy-removal-plan_20261116.md`）を先に終える。どちらも `GatewayServer.cs`、`GatewayServer.slnx`、`backend-cicd.yml`、制御パネル、`tools/player-audit` を触るので、同時に進めると差分が混ざる。
- develop から作業ブランチを切る。
- 基準として、`GatewayServer.Tests`、`ProgressServer.Tests`、E2E、Unity EditMode を通しで実行し、結果を保存する。

完了条件：基準のテスト結果が保存されている。

**P0 実施結果（`develop` `2b1b47db` 基準、作業ブランチ `refactor/audit-normal-postgres-loki`）**:
- `GatewayServer.slnx` Release ビルド（0 errors）および `GatewayServer.csproj` Release publish 成功
- `GatewayServer.Tests`（Release, `--no-build`）: `total=1682, passed=1679, skipped=3, failed=0`（5m 27s）
- `ProgressServer.Tests`（Release, `--no-build`）: `total=451, passed=451, skipped=0, failed=0`（42s）
- `E2ETests`（Release, `--no-build`, `SEAMLESS_TEST_TIMEOUT_SCALE=2`）: `total=84, passed=83, skipped=1, failed=0`（8m 5s）
- Unity `EditMode`（`--timeout 1800`）: `total=1440, passed=1435, failed=1, skipped=4`（694.8s）。失敗 1 件は既存の `ClientSkillSystemTests.BuildUi_CreatesSlotsWithConfiguredSize`（`スキルバーのルートが作られていません。`）。
- 基準ログ・結果ファイル保存先: `P:\Temp\audit-normal-postgres-loki\P0\`

### P1. 記録するイベントと形式を決め、収集ツールを試す

- 残すイベントを一覧にする（現状は `Zone.Join`、`Inventory.ItemAcquired`、戦闘のダメージと死亡、認証操作）。Normal で記録するものと、Full のときだけ記録するものを分ける。
- 制御パネルの操作（scale、restart、drain、ゾーンの起動・停止、データの書込み、Full の対象者の変更）も、Normal のイベントとして一覧に入れる（2026-11-16 ユーザー確定。`docs/control-panel-remote-only-redesign_20261116.md` §4.9）。操作した人のメールアドレスが記録に入る。
- 1行 JSON の形式、イベントの行の目印、秘密を入れないための規則を決める。
- 開発機で、収集ツールが標準出力の行を PostgreSQL と Loki に送れることを試す。イベントの行だけを PostgreSQL に送れること、再送で重複したときにビューで1件になること、arm64 で動くことを確かめる。
- Normal の1日あたりの行数と容量を見積もる。

完了条件：イベントの一覧、行の形式、ビューの定義、容量の見積もり、収集ツールの試行結果があり、独立レビューを通っている。収集ツールが要件を満たさない場合は、D2 を選び直す。

**P1 確定仕様・試行結果**:
- **イベント一覧**:
  - **Normal（PostgreSQL `gamelog` + Loki）**:
    - `Zone.Join`（`source: "gateway"`）
    - `Inventory.ItemAcquired`（`source: "progress"`）
    - `Combat.Damage`, `Combat.Death`（`source: "zoneserver"`）
    - `auth.register`, `auth.login`, `auth.validate`（`source: "auth"`）
    - `control-panel.operation`（`source: "control-panel"`、scale / restart / drain / ゾーン起動・停止 / データ書込み / Full 対象者変更。`actor` に操作者メールアドレスを含む）
    - `management.full_targets_changed`（`source: "control-panel"`、Full 対象者一覧・期限の変更イベント）
  - **Full（Loki のみ、`level: "full"`）**:
    - `Zone.TickPosition`（`source: "zoneserver"`、Full 対象者一覧に一致し UTC 期限内のプレイヤーのみ出力）
- **1行 JSON 形式（`seamless.v1`）と目印**:
  - 共通必須フィールド: `seamlessEvent: true`、`eventSchema: "seamless.v1"`（Fluent Bit フィルタ用文字列目印）、`eventId`（UUIDv4）、`ts`（UTC ISO-8601 **小数秒必須**: .NET `yyyy-MM-ddTHH:mm:ss.fffffffZ` / JS `.toISOString()`。Fluent Bit `Time_Format %Y-%m-%dT%H:%M:%S.%LZ` 整合のため）、`level`（`"normal"` | `"full"`）、`source`、`serverId`、`event`、`outcome`。
  - 任意型付きフィールド: `playerId`, `subjectPlayerId`, `operationId`, `sessionId`, `zoneId`, `actor` ほかイベント固有の型付き項目。
  - Fluent Bit フィルタ: `eventSchema == "seamless.v1"` かつ `level == "normal"` かつ `eventId` が UUID 形式の行のみ PostgreSQL `gamelog` へ配送し、全標準出力行（通常ログ・Normal・Full）は Loki へ配送する。
- **秘密を入れないための規則**:
  - イベントは型付き項目のみから組み立て、生パケット、SQL 本文、Authorization ヘッダ、トークン、パスワード、秘密鍵、自由記述文字列を含めない。
  - 文字列項目から `\r`・`\n`・`\t` をサニタイズし、1行 JSON が分断されないことを単体テストで検証する。
- **PostgreSQL `gamelog`・ビュー・ロール定義（`deploy/gamelog/init-gamelog.sql`, `deploy/gamelog/retention-delete.sql`）**:
  - `progress` DB には一切スキーマ・テーブルを追加しない。
  - Fluent Bit `out_pgsql`（5.2.0）が起動時に `CREATE TABLE IF NOT EXISTS "raw_events"` を実行する仕様に合わせ、生テーブルを `ingest.raw_events`（所有者 `progress`）とし、`gamelog_writer` には `gamelog` への `CONNECT`、`ingest` スキーマへの `USAGE, CREATE`、`ingest.raw_events` への `INSERT` のみを付与する（`search_path = ingest`、`SELECT`/`UPDATE`/`DELETE`/`DROP`/`public`/`progress` DB は拒否）。
  - 重複排除ビュー `public.events` は `NOT EXISTS (... prev."time" < r."time" OR (prev."time" = r."time" AND prev.ctid < r.ctid))` を採用し、`ix_raw_events_time` と `ix_raw_events_event_id` によるインデックス参照で 5万件検証 0.12〜0.90 ms（`DISTINCT ON` の全件ディスクソートを回避）で重複を 1 件に集約する。
  - `gamelog_reader` には `public` スキーマの `USAGE` と `public.events` の `SELECT` のみを付与し、`default_transaction_read_only = on`・`statement_timeout = '5s'` を強制する。
  - 保持期間削除は `deploy/gamelog/retention-delete.sql` により 10,000 行単位のバッチ `DELETE ... COMMIT` で既定 14 日超の行を削除する。
- **D2 / D3 クロスホスト経路と鍵・NetworkPolicy 設計**:
  - （2026-11-18 に D1 の変更に合わせて更新）
  - Pi Fluent Bit → i3 Loki（認証プロキシ `192.168.0.50:3101/tcp`）、および i3 PostgreSQL（`192.168.0.50:15433/tcp`、`gamelog` DB、`gamelog_writer`）。
  - i3 Fluent Bit → i3 PostgreSQL（`127.0.0.1:15433`、`gamelog_writer`）。SSH トンネル（以前の `seamless-gamelog-tunnel.service`、`127.0.0.1:15432`）は使わない。
  - Pi Grafana（`monitoring` ns）→ i3 Loki（認証プロキシ）、および i3 PostgreSQL（`gamelog` DB、`gamelog_reader`）。
  - Pi 保持削除 CronJob → i3 PostgreSQL（`gamelog_cleaner`）。
  - i3 PostgreSQL の pg_hba は、`gamelog` の 3 ロールを `gamelog` DB へだけ、Pi（`192.168.0.71/32`）と i3 自身（docker ネットワークのゲートウェイ `10.203.54.1/32`、`127.0.0.1/32`）から scram-sha-256 で許可する。スーパーユーザーはコンテナ内のローカル接続だけ。それ以外は拒否する。
  - Pi K8s NetworkPolicy: 業務 DB の `progress-postgres-progress-only` はそのまま。以前の `progress-postgres-allow-gamelog`（業務 DB への gamelog 関係の接続の許可）は消した。Pi の Pod から外への通信を止める egress ポリシーは無いので、i3 への接続のための追加は不要。
- **容量見積もり**:
  - **Normal**: 通常 2.5万〜6.5万行/日、上限目安 10万行/日（1行あたり JSONB + 5インデックスで約 800〜850 B → 14日保持で約 0.6〜1.2 GB。2026-11-18 からは i3 の 8G のボリュームに置き、保持削除の CronJob が 6GiB を超えると失敗して警告する）。
  - **Full**: 対象プレイヤー 1人あたり 30 Hz = 1,800 行/分（非圧縮約 28 MB/時、Loki 圧縮後約 3〜5 MB/時/人）。
- **開発機での収集ツール試行結果**:
  - `fluent/fluent-bit:5.2.0` と `grafana/loki:3.7.10` のマルチアーキテクチャイメージに `linux/arm64` が含まれること、および `docker run --platform linux/arm64 fluent/fluent-bit:5.2.0 --version` が `aarch64` で動作することを確認。
  - `postgres:16-alpine` + `grafana/loki:3.7.10` + `fluent/fluent-bit:5.2.0` の結合試行で、Normal イベントのみが `ingest.raw_events` に配送され、重複 `eventId` が `public.events` で 1 件に絞られ、Loki `query_range` で全行が参照でき、`gamelog_writer` / `gamelog_reader` 権限分離および `retention-delete.sql` が正常動作することを確認。

### P2. 各サーバーの出力を付け替える

- 共通の小さな出力処理（型付きの項目から1行 JSON を作って標準出力に書く）を用意する。
- Gateway：`RemotePlayerIntentGate` の「記録できるまで入場を待つ」処理を外し、入場の記録を出力に付け替える。
- Progress：アイテム取得の記録を、コミット成功の直後に標準出力へ書く形に付け替える（D7）。outbox への書き込みと配送の処理（`ItemAcquisitionAudit`）は外す。
- Auth：`AuthAuditLog` の行に、イベントの行の目印を足す。
- Unity サーバー：戦闘の記録を出力に付け替える。調査対象のプレイヤーについてだけ、tick ごとの記録を出す。
- 各サーバーから `AuditLog.Runtime` の起動を外す。クライアント側の bridge を外す（D5）。

完了条件：
- 監査の設定がない本番と同じ条件で、E2E の入場・転送のテストが変更前と同じ結果になる。
- 各イベントが、決めた形式の1行で標準出力に出ることを、単体テストで確かめている。
- EditMode と PlayMode の関連テストが通る。
- ゾーン入場の経路と業務トランザクションの周辺に触れる変更なので、実装とレビューの担当を分ける。

### P3. 収集ツール・PostgreSQL・Loki・Grafana

- `gamelog` データベース、INSERT 専用と読み取り専用のロール、ビュー、古い行を消す定期処理を用意する。
- Loki を i3 に入れ、保持期間と、メモリ・ディスクの上限を設定する。
- 収集ツールを Pi の k3s と i3 に入れる。k3s 側は、`default` に加えて、制御パネルが動く `seamless-panel` ネームスペースの Pod のログも読む。
- Grafana に Loki と PostgreSQL（読み取り専用ロール、実行時間の上限つき）のデータソースを足し、プレイヤーIDと操作IDで絞り込めるダッシュボードを作る。

完了条件：Grafana で、1人のプレイヤーの時系列（SQL）と、同じ時間帯のサーバーのログ（Loki）を並べて見られる。保持期間を過ぎた行とログが消える。収集ツールを止めて再開しても、止めていた間の行が届く。Loki を動かした状態で、ZoneServer の tick の所要時間が導入前と変わらない。

### P4. Full の対象者の切替

- D4 の一覧と、各サーバーがそれを読み直す処理を入れる。
- 制御パネルの取得量の変更画面を外す。一覧の編集は制御パネルに持たせる（2026-11-16 ユーザー確定。`docs/control-panel-remote-only-redesign_20261116.md` §4.11）。パネルは k3s の ConfigMap と i3 のファイルの両方へ同じ一覧を書くので、この段で、一覧の形式、ConfigMap の名前とキー、i3 のファイルの場所、期限と件数の上限を決める。パネル側の実装は、この段の後に行う（同設計書の R8）。

完了条件：一覧に対象者を足すと、決めた時間内に反映される。期限が来ると止まる。変更がイベントとして記録に残る。

**P4 確定仕様**:
- **ファイル形式（`full-targets.json`）**: `{"version":1,"targets":[{"playerId":"<id>","expiresAtUtc":"<ISO-8601 UTC>"}]}`。
- **k3s ConfigMap**: `namespace: default`、`name: seamless-full-targets`、キー `full-targets.json`（`deploy/gamelog/k8s/full-targets-configmap.yaml`）。
- **i3 ファイル配置**: `/etc/seamless/full-targets.json`（`SEAMLESS_FULL_TARGETS_PATH` で上書き可能）。
- **再読込間隔と上限**: 5 秒周期でファイル変更を確認（`FullTargetRegistry.PollFileIfDue`）。有効期限は最大 24 時間（超過分は読込時に 24 時間に丸め）、同時対象者数は最大 10 名。
- **変更イベント**: 一覧変更反映時に `management.full_targets_changed`（`level: "normal"`）を標準出力へ出力。

### P5. AuditLog の撤去

- 5つの csproj、4つの Dockerfile、`GatewayServer.slnx` から AuditLog を外す。
- `backend-cicd.yml` の AuditLog のステップを外す。
- `deploy/k8s-audit`、`deploy/docker/auditserver.Dockerfile`、制御パネルの監査まわり、`tools/player-audit`、`backend/AuditLog` を D6 に従って削除する。
- 使わなくなる outbox と所有者のテーブルの扱いを決める。canonical スキーマに入っている（`backend/Shared/ProgressCanonicalSchema.cs`）ので、消すには版を上げる必要がある。使わないまま残す選択もある。

完了条件：`AuditLog` と `Seamless.Audit` への参照が、資料と履歴の記述を除いて残っていない。全テストと CI が通る。

**P5 確定事項**:
- `ProgressCanonicalSchema.V7` の `trade_proof.item_acquisition_audit_owner` および `trade_proof.item_acquisition_audit_outbox` は、既存の `progress` DB への破壊的移行を避けるため未使用のまま残す。

### P6. 実機での確認

Pi と i3 の実環境で、ログイン、ゾーン入場、アイテム取得、戦闘を1回ずつ行い、Grafana で SQL と Loki の両方から追えることを確かめる。対象者を Full にして、tick の記録が Loki に出て、期限で止まることも確かめる。配備はユーザーの承認を得てから行う。

## 6. 失うものと残るリスク

- **耐久性**：標準出力に書く前にプロセスが落ちた分は失われる。収集ツールが長く止まり、コンテナのログファイルが先に切り替わって消えた分も失われる。
- **欠損と重複の保証**：送信元ごとの連番による欠損検知と、内容の違う再送を競合として止める仕組みはなくなる。重複はビューでまとめるだけになる。
- **取得量の細かい制御**：プレイヤー個別の Off、複数参加者の取得量の合成、適用の確認応答はなくなる。
- **全体を Full にする運用**：全プレイヤーの全 tick を取る使い方は想定しない。
- **受理前の検証**：今の collector はイベントの型ごとに項目を検査して受理する。新しい構成では、出力する側のコードとテストだけが形式を守る。
- **i3 の PostgreSQL のディスク**（2026-11-18 から。以前は「Pi のディスク：記録が業務 DB と同じ PVC（4Gi）に入る」）：記録は i3 の固定サイズ 8G のボリュームに入る。満杯になると `gamelog` に書けなくなる（Loki には届く）。保持削除の CronJob が 6GiB を超えると失敗し、`GamelogRetentionNotSucceeding` が鳴る。
- **PostgreSQL が落ちたときの直近のコミット**（2026-11-18 から）：i3 の PostgreSQL は `synchronous_commit=off` で動かす。HDD の fsync を ZoneServer の outbox と競わせないため。PostgreSQL かホストが落ちると、直近 1 秒弱（`wal_writer_delay` の 3 倍まで）にコミットしたイベントの行は失われうる。データベースが壊れることはない。同じ行は Loki には残る。
- **i3 の HDD の共有**（2026-11-18 から）：PostgreSQL・Loki・ZoneServer の outbox が同じ回転式 HDD に書く。ボリュームの大きさで容量は分けたが、I/O の帯域は分けていない。
- **i3 への同居**：Loki が ZoneServer と同じホストで動く。Loki の負荷が高いと ZoneServer に影響しうる。
- **i3 が止まったとき**：Loki と PostgreSQL（2026-11-18 から i3 にある）に届かない間、収集ツールは読んだ位置を覚えて待つ。待てる長さは、コンテナのログファイルが切り替わって消えるまでに限られる。Fluent Bit の PostgreSQL 出力は起動時にだけ接続する。そのため Pi の Fluent Bit は、i3 の PostgreSQL が戻ったあと、Pod を起動し直すまで PostgreSQL へ書かない可能性がある（init container は起動時にだけ待つ）。

## 7. この計画で確認していないこと

- 収集ツールの実際の動作（行の振り分け、再送、arm64、必要なメモリ）。P1 で試す。
- Loki の版と、置くホストでの動作。
- Normal の実際の行数と容量。
- ZoneServer の配置、Pi の SD カードの使用率などの実機の現在の状態。
- 未マージの監査関連ブランチに、このブランチにない呼び出し箇所があるかどうか。
