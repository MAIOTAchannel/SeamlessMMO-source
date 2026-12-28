# 運用手順書

最終確認: 2026-12-04（develop 6876b29f）

## 現行実装・配備の確認事項（2026-12-04）

対象はC++バックエンドのPi k3sとi3 Zone。本番の変更・復帰操作は [CPP-CUTOVER-PROD.md](../deploy/CPP-CUTOVER-PROD.md) に従う。ここでは確認点をまとめる。以下のコマンドは管理対象contextと権限を照合した端末で実行する。

## 起動前・更新前

- `deploy/k8s-cpp-prod/kustomization.yaml` の4イメージdigestと、i3のrelease内バイナリ・skills.json・world-packの組を照合する。
- Authのauth-data、Progress PostgreSQL、Redis、各Zoneのoutbox/Guardian保存先と権限を確認する。設定値やSecret本体をログへ出さない。
- Gatewayのremoteモード、Progress TLS/CA、共有Redis、lease/handoff資格情報を確認する。C++ Gatewayの設定検査は `server-cpp/gateway/src/config.cpp`。
- 旧C# CDと手動writerを停止・凍結したことを確認する。自動デプロイの再開は所有者判断とする。

## 状態の読み取り

```bash
kubectl -n default get deployments,pods
kubectl -n default rollout status deployment/progress
kubectl -n default rollout status deployment/gateway
kubectl -n seamless-panel get pods
systemctl list-units --all 'seamless-zone@*.service'
```

最後のコマンドはi3上で実行する。起動ログでは設定拒否、Zone登録、outbox再開、Progress接続失敗を確認する。設定拒否を再起動だけで回避しない。C++ Progressのreadinessは `/app/progress-ready`、Recreate方式、終了猶予60秒とpreStop 10秒を `deploy/k8s-cpp/progress.yaml` が定義する。

readinessだけで受入完了としない。認証→入場→双方向越境→ログアウト→再入場を確認し、転送中断・Zone再起動後の回復も対象にする。Gateway最新修正は `3b43b98f`、本番overlayへの固定は `6876b29f`。復旧offerが置き換わった後のrouting owner期限処理も含む。

## バックアップと復旧

Auth SQLiteの定期取得は `deploy/k8s/backup-cronjob.yaml`、クラスタ内Progress PostgreSQLの取得は `deploy/k8s/postgres-backup-cronjob.yaml`。外部DBやi3 gamelogのバックアップは別管理であり、これらのCronJobが取得すると仮定しない。既存の04:00/05:30予定や保持世代・容量は、適用済みCronJobと実バックアップで確認する（未確認: 現地のschedule、容量、復元訓練）。

復元では対象サービスの書き込みを止め、現データを退避し、選択バックアップの整合性を確認してから戻す。AuthはDBとWAL/SHMを一組として扱う。Progressは対応するCanonicalスキーマと接続先を確認する。outboxは削除・初期化せず、停止または静止したコピーを `deploy/i3-cpp/check-outbox.py` で検査する。切替・復帰の詳細は本番手順の停止点と照合条件を使う。

## 観測と障害切り分け

パネルはPiの `deploy/k8s-panel/`、i3の操作はSSHと `deploy/i3/zonectl` を経由する。gamelog PostgreSQL・Loki・Fluent Bitの定義は `deploy/i3/`、共通スキーマと保持処理は `deploy/gamelog/`。ProgressのDBとgamelogのDBを取り違えない。

ゾーン越境が止まる場合はsource/destination、session/transferの識別子、Progress応答、leaseとrouting owner、retirementの到達を照合する。旧TransferReadyだけを根拠に手動で経路を確定しない。旧legacy経路・ダンジョン・ハウジングは2026-11-17に撤去済み（`35c9aa55`、`ee5d1f44`）。

未確認: この更新では本番へ接続せず、バックアップ取得、復元、再起動、E2E試験も実行していない。旧文書の成功実績を現行C++配備の検証結果として扱わない。

---


> 対象: `deploy/k8s-cpp-prod/`（baseは `deploy/k8s/`）、i3 systemd。`deploy/agones/` は比較用資材。
> 背景: `docs/system-gap-analysis.md` 5.3（単一プロセス状態と障害復旧設計）と 5.4（可観測性）

障害時と定期運用でやることを、実行できる形でまとめる。
設計の背景は `docs/seamless-gateway-design.md`、永続化の詳細は `docs/progress-persistence-spec.md` を見る。

## 1. 起動前チェック

> 現行照合: 下記3 Secretに加え、Progress TLS/CA・サービス認証、Redis、outbox lease、handoffのSecret参照を確認する。必須値の一覧は `deploy/k8s/secrets.example.yaml` とC++ overlayを正とする。3 Secretの存在だけで起動条件が揃うわけではない。

外部公開する前に、次がすべて済んでいること。

```bash
# 基本の3 Secretを確認する（追加のProgress/Redis/lease/handoff参照も別途確認）（作り方は deploy/k8s/secrets.example.yaml）
kubectl -n default get secret auth-secret gateway-secret auth-tls

# Auth / Gateway が設定不備で落ちていないか（終了コード 78 は EX_CONFIG）
kubectl -n default get pods
kubectl -n default logs deployment/gateway --previous 2>/dev/null | grep FATAL || true
kubectl -n default logs deployment/auth    --previous 2>/dev/null | grep FATAL || true
```

`CrashLoopBackOff` で `[FATAL] ... configuration rejected` が出ている場合は、
開発用の既定シークレットが残っているか、Auth が平文 HTTP のまま公開されようとしている。
どちらもマニフェストの env と Secret を直すまで起動しない（これは意図した挙動）。

## 2. バックアップ

> 現行照合: 以下のSQLite/pg_dump手順と予定時刻・PVC・14世代保持はリポジトリのCronJob定義に残る。適用済み状態・復元訓練は未確認。クラスタ外i3 gamelogはこの対象に含めない。

現行 Kubernetes base では、AuthServer だけが SQLite（`auth.db`）を PVC `auth-data` に保持する。
進行データの authority は ProgressServer の外部 PostgreSQL であり、Gateway は DB PVC を持たない。

| ファイル / DB | 置き場所 | 中身 | 失うと |
|---|---|---|---|
| `auth.db` | PVC `auth-data` (`/data`) | アカウントとパスワードハッシュ | 全員ログインできない |
| Progress PostgreSQL | 外部 DB 運用。クラスタ内の `progress-postgres`（PVC `progress-postgres-data`）を使う構成では、同じ PVC の中身 | レベル・所持品・クエスト・スキル・ギルド | 進行が復旧できない |

### 定期取得

```bash
kubectl apply -f deploy/k8s/backup-cronjob.yaml
```

この CronJob は毎日 04:00 に **`auth.db` だけ**を `sqlite3 .backup` でオンラインバックアップし、
`PRAGMA integrity_check` で検証してから 14 世代を残す。**単純な `cp` は使わないこと** —
WAL モードで開かれているファイルをそのままコピーすると壊れたコピーになる。

Progress PostgreSQL のバックアップと復旧は外部 DB の運用手順で実施する。この SQLite CronJob は
Progress データを保護しない。外部 DB のバックアップ取得・復元成功は、Progress 復旧の前提であり、
このリポジトリの Kubernetes manifest では未実証である。

取得したファイルは必ずクラスタ外へ退避する。同じノードに置いたままではノード故障で一緒に失われる。

```bash
# 直近のバックアップを手元へ取り出す。
# backups PVC は CronJob の Pod にしかマウントされていないので、取り出し用に一度起こす。
kubectl -n default apply -f - <<YAML
apiVersion: v1
kind: Pod
metadata:
  name: backup-fetch
spec:
  restartPolicy: Never
  containers:
    - name: fetch
      image: alpine:3.20
      command: ["sleep", "600"]
      volumeMounts:
        - { name: backups, mountPath: /backup, readOnly: true }
  volumes:
    - name: backups
      persistentVolumeClaim: { claimName: seamless-backups, readOnly: true }
YAML

kubectl -n default wait --for=condition=Ready pod/backup-fetch --timeout=120s
kubectl -n default cp backup-fetch:/backup ./seamless-backups
kubectl -n default delete pod/backup-fetch
```

### 手動で 1 回だけ取る

```bash
kubectl -n default create job --from=cronjob/seamless-sqlite-backup manual-backup-$(date +%s)
```

### PostgreSQL（クラスタ内 `progress-postgres`）の定期取得

`deploy/k8s/postgres-backup-cronjob.yaml` が、毎日 05:30（クラスタのタイムゾーン）に `pg_dump --format=custom` で取り、`pg_restore --list` で読めることを確かめてから、PVC `seamless-postgres-backups`（5Gi）に保存する。14 世代を保持し、古いものは削除する。Auth のバックアップ（04:00）とは重ねない。

```bash
kubectl apply -f deploy/k8s/postgres-backup-cronjob.yaml
kubectl -n default create job --from=cronjob/seamless-postgres-backup manual-pg-backup-$(date +%s)
```

保存先の容量が 5Gi の 70% を超えたら、世代数を減らすか PVC を広げる。

## 3. 復旧

### 3.1 進行データを戻す

Progress PostgreSQL の復旧は、外部 DB 運用者がその DB のバックアップから復元し、接続先と資格情報を
`progress-secret` に設定してから Progress を再開する。このリポジトリの CronJob と Kubernetes manifest は
外部 DB のバックアップ・復元を実行も検証もしない。復旧訓練の結果を外部 DB の運用記録で確認してから
Progress と Gateway を再開すること。

**クラスタ内の `progress-postgres` を使う場合**（未試験。実クラスタでの試験が必要）:

1. Progress を止め、書き込みを止める: `kubectl -n default scale deployment/progress --replicas=0`
2. 戻す対象のダンプを、`seamless-postgres-backups` の `progress/` から選ぶ（ファイル名は取得時刻）。
3. 復元: バックアップ PVC と `progress-postgres` のサービスへ届く一時 Pod から `pg_restore --clean --if-exists --no-owner --host=progress-postgres --username=progress --dbname=progress <ダンプ>` を実行する。接続パスワードは `progress-postgres-secret` から環境変数で渡す（値を手で書かない）。
4. 復元後、`progress` の行数などを確かめてから `kubectl -n default scale deployment/progress --replicas=1` で再開する。

注意: 上の NetworkPolicy は、バックアップ用ラベル（`app: seamless-postgres-backup`）の Pod だけを `progress-postgres` へ許可している。復元用の一時 Pod は同じラベルを付けるか、一時的に許可を足す。許可を広げたままにしない。

### 3.2 アカウントを戻す

`auth.db` を戻すときは、Auth を止めてから、`auth-data` と `seamless-backups` をマウントした一時 Pod で
差し替える。`STAMP` は戻すバックアップの時刻、`RESTORE_ID` は今回の退避ディレクトリと Pod 名を分ける値である。

```bash
# 途中で失敗したら直ちに止め、Auth を再開する行へ進ませない。
set -euo pipefail

# 1. Auth を止める。この後のどの手順が失敗しても、確認が終わるまで Auth を再開しない。
kubectl -n default scale deployment/auth --replicas=0
kubectl -n default wait --for=delete pod -l app=seamless-auth --timeout=120s

# 2. STAMP を選択し、衝突しない restore ID を作る。
STAMP=20260912T040000Z
RESTORE_ID=$(date -u +%Y%m%d%H%M%S)
RESTORE_POD="auth-restore-${RESTORE_ID}"
kubectl -n default apply -f - <<YAML
apiVersion: v1
kind: Pod
metadata:
  name: ${RESTORE_POD}
spec:
  restartPolicy: Never
  containers:
    - name: restore
      image: alpine:3.20
      command: ["/bin/sh", "-c"]
      args:
        - |
          set -eu
          apk add --no-cache sqlite >/dev/null
          # 現在の DB に触れる前に、選択したバックアップが存在し整合していることを確かめる。
          candidate="/backup/auth/auth-${STAMP}.db"
          [ -f "\$candidate" ] || { echo "backup does not exist" >&2; exit 1; }
          sqlite3 "\$candidate" "PRAGMA integrity_check;" | grep -qx ok
          # 同じ restore ID の退避先があれば中断し、既存退避を上書きしない。
          archive="/backup/auth/replaced-${RESTORE_ID}"
          [ ! -e "\$archive" ] || { echo "archive already exists" >&2; exit 1; }
          mkdir -p "\$archive"
          for suffix in "" "-wal" "-shm"; do
            src="/auth-data/auth.db\${suffix}"
            [ -f "\$src" ] || continue
            mv "\$src" "\$archive/auth.db\${suffix}"
          done
          cp "\$candidate" /auth-data/auth.db
          sqlite3 /auth-data/auth.db "PRAGMA integrity_check;" | grep -qx ok
          echo restored
      volumeMounts:
        - { name: auth-data, mountPath: /auth-data }
        - { name: backups, mountPath: /backup }
  volumes:
    - name: auth-data
      persistentVolumeClaim: { claimName: auth-data }
    - name: backups
      persistentVolumeClaim: { claimName: seamless-backups }
YAML

kubectl -n default wait --for=jsonpath='{.status.phase}'=Succeeded "pod/${RESTORE_POD}" --timeout=180s
kubectl -n default logs "pod/${RESTORE_POD}"
kubectl -n default delete "pod/${RESTORE_POD}"

# 3. 検証済みの復元 Pod を片付けてから Auth を戻す。
kubectl -n default scale deployment/auth --replicas=1
kubectl -n default rollout status deployment/auth --timeout=180s
```

候補バックアップが欠落または整合性検査に失敗した場合は、現行 `auth.db`、WAL、SHM を退避する前に Pod が失敗する。
`auth.db` 本体だけを差し替えず、WAL / SHM も同じ退避先へ移す。古い WAL が再生されると中途半端な状態になる。
進行データも復旧する場合は、アカウントを先に復旧する。Progress PostgreSQL のデータは userId を参照するため、
アカウントがない進行データは参照できない。

### 3.3 進行データが読めないとき

Progress が外部 PostgreSQL に接続できない場合は、外部 DB の可用性、接続先、資格情報、復元状態を確認する。
Kubernetes 側に SQLite へ退避する代替経路はないため、外部 DB が復旧するまで Progress の復旧完了を宣言しない。

## 4. 監視とアラート条件

> 現行照合: 以下の閾値は運用目安とbaseの監視契約を維持する。C++専用監視overlayは `deploy/k8s-cpp-monitoring/`。旧SQLite保存指標は撤去済みlegacyの説明であり現行の監視対象に含めない。各メトリクスの本番系列・通知実績は未確認: 今回scrapeしていない。

Prometheus は `deploy/k8s/servicemonitors.yaml` の 3 つの ServiceMonitor で取り込む。

| メトリクス | 見るもの | アラート条件の目安 |
|---|---|---|
| `gateway_client_sessions` | 接続中セッション数 | 想定同時接続の上限に近づいたら通知 |
| `gateway_zone_connections` | 接続中のゾーン数 | 1 未満が 1 分続いたら即通知（誰もゲームに入れない） |
| `zonemanager_zone_servers_total` | 登録中のゾーンサーバー | 想定インスタンス数を下回ったら通知 |
| `auth_users_total` | 登録ユーザー数 | 減少したら通知（DB の差し替え事故・巻き戻りの検知） |
| Pod の再起動回数 | CrashLoop | 10 分で 3 回以上で通知 |
| 証明書の有効期限 | `auth-tls` | 残り 14 日で通知（Uptime Kuma の HTTPS モニタ） |

Uptime Kuma 側の外形監視は `deploy/k8s/monitoring/uptime-kuma-monitors.json` に入れてある。
公開 FQDN を設定したら、HTTPS のモニタを 1 つ足して証明書の期限監視を有効にすること。

`gateway_progress_save_failures_total` と `gateway_progress_saves_total` は LegacyProof 向けの旧 Gateway SQLite 保存指標であり、
remote Gateway の本番保存監視には使わない。本番の保存失敗は ProgressServer（9185 `/metrics`）の
`progress_save_failures_total{operation}` で見る（アラート `ProgressSaveFailures`、PodMonitor `seamless-progress`）。
数えるのは、保存トランザクションが DB／スキーマ起因で失敗してロールバックされた回数で、残高不足などの業務上の拒否は含まない。
対象は normal_command / kill_reward / server_event / trade_command（変更系のみ）/ session_registration / guild_command /
friend_command / zone_placement / lifecycle_recovery の書き込み経路。
読み取り経路と、通知の配信済み記録（invalidation ACK）は数えない。

### 監視できていないもの

`docs/system-gap-analysis.md` 5.4 が挙げた項目のうち、認証失敗率・ゾーン移動の失敗率・
切断理由の内訳・レイテンシ分布・構造化ログの correlation ID はまだメトリクス化していない。
Progress PostgreSQL の保存成功数はまだメトリクス化していない。
認証・業務イベントはtyped `seamless.v1` stdoutログとして収集する構成。旧 `AuthAuditLog` を含むlegacy AuditLog資材は撤去済み（2026年11月の `092f16ff`）。Fluent Bit・Loki・gamelog PostgreSQLの定義は `deploy/i3/` と `deploy/gamelog/` にあり、現地での収集成功は未確認。

## 5. ゾーンサーバーの計画停止（drain）

`deploy/README.md` の drain 節を参照。要点だけ再掲する。

- 同名ゾーンを 2 インスタンス以上動かしておくこと。退避先が無いと、猶予切れで切断される。
- `POST /api/zones/{zoneId}/drain` で退避を始め、`/undrain` で取り消せる。
  ただし在席 0 のインスタンスは drain を検知した時点で即終了するため、実質取り消せない。
- `kubectl delete` による SIGTERM 起点の drain は `/undrain` では取り消せない。
- ローリング更新は blue → green の順に 1 つずつ。

## 6. 複数レプリカにするときの制約（マルチ Gateway 移行）

共有状態の対応表。C#由来のインターフェース名は比較元を示し、C++実装は `server-cpp/gateway/src/stores.cpp`、`social.cpp`、`topology.cpp` と `server-cpp/zonemanager/` を参照する。

| 課題 | 状態 | 内容 |
|---|---|---|
| 進行データ | **対応済み** | `PostgreSqlPlayerProgressStore` を実装。`IPlayerProgressStore` 経由で共有 PostgreSQL を利用可能。 |
| セッション所有権 | **対応済み** | セッション所有権・リース・fencing token・Gateway ID を実装（`ISessionOwnershipStore`）。 |
| ギルド保存 | **対応済み** | 全体1行から1ギルド1行（`guild_row`）へ分割し、保存競合時の再試行を実装。 |
| 分散 ID 採番 | **対応済み** | Party / Guild の ID 採番をプロセス連番から分散対応 ID スキームへ切り替え。 |
| 原子的単位操作 | **対応済み** | Party / Guild の変更を CAS / revision 付き単位操作へ移行。 |
| 連投制限ストア | **対応済み** | `IChatRateLimitStore` による抽象化完了。 |
| Gateway 間 pub/sub | 実装あり | Chat・Party・Guild の Gateway 間配信と presence（Redis pub/sub）。 |
| ZoneManager / トポロジー | Redis共有レジストリ・topology実装あり | 共有 Zone レジストリと Ghost トポロジーの整理。 |

旧 `SqlitePlayerProgressStore` 経路は撤去済み（2026-11-17, `35c9aa55`）。C#比較元の `PostgreSqlPlayerProgressStore` は行の `revision` で楽観的ロックをかけており、
別プロセスが同じ行を書き換えていた場合は保存に失敗して応答を返さない。
複数レプリカを共有ストアで動かす場合も、この検査はそのまま効く。

## 7. シークレットのローテーション

手順は `deploy/k8s/secrets.example.yaml` に書いてある。要点。

- `auth-secret`（トークン署名鍵）を替えると発行済みトークンが全部無効になる。
  ログイン中のクライアントは再ログインが必要なので、メンテナンス時間に実施する。
- `gateway-secret`（サーバー間シークレット・接続キー）は Gateway とゾーンサーバーを
  **同時に**入れ替える。片側だけ替えるとゾーン登録が全滅する。

## 8. ログイン失敗（Gateway 切断・拒否）の切り分け

> 現行照合: 以下のログ文言・SQLは元の診断契約を保持する。C++側のReady期限と拒否処理は `server-cpp/gateway/src/recovery_admission.cpp` と `placement_recovery.cpp`。8秒の一部期限は存在するが全転送phaseの共通期限ではない。Data ExplorerはPiのremote-onlyパネルを利用する。

Auth が成功したのにログイン画面へ戻される場合、Gateway 側のログを見る。
クライアント表示と Gateway ログの対応は次の通り。

| クライアント表示 | Gateway ログ | 意味 |
|---|---|---|
| `Gateway に拒否されました: ProgressUnavailable` | `[DBG-DISCONNECT] AdmissionFailed ... reason=ProgressUnavailable` | Progress の admission が不許可（open placement 残留など）。拒否理由が届いている状態 |
| `Gateway に拒否されました: ZoneReadyTimeout` | `[DBG-REJECT] ... reason=ZoneReadyTimeout` | ゾーンが 8 秒以内に Ready を返さなかった。ゾーンホストの生死を確認 |
| `Gateway から切断されました（RemoteConnectionClose）` | 対応する `[DBG-...]` 行の直後 | 拒否応答が届く前に切られた古い挙動。Gateway 更新後は原則起きない |

### 残留 placement の確認（読み取りのみ）

制御パネル → k3s → Data Explorer（PostgreSQL）で次を実行する。

```sql
SELECT user_id, placement_id, session_epoch, zone_id, zone_name, state
FROM trade_proof.player_zone_placement WHERE state IN ('Prepared','Active');
```

### ゾーン死による自動解消

`tombstone` 作成から 10 分を過ぎてもゾーンの proof が届かず、かつ ZoneManager 上で
当該ゾーンが未登録・長期期限切れの場合、Gateway が orphan-close を送出する
（`[OrphanClose] closed ...`）。対象は 0 イベント確定の行のみで、イベント有り・
回収 claim 有りの行は `RecoveryRequired` へ回して自動では閉じない。
件数はメトリクス `gateway_orphan_placement_closes_total{outcome}` で見える。

### 自動解消しない場合の手動対応

> 現行照合: 下記UPDATEは既存の緊急対応例として残すが、C++移行後のswitch中断・転送先回復ではplacement以外にowner/fence/lease/outboxの整合も必要。件数0だけを根拠に実行しない（未確認: 現行稼働DBに対するこの手動SQLの安全性）。通常は専用recovery経路を先に調べ、所有者承認のもと停止・退避・整合条件を決める。

書き換えは必ず本項の読取確認の後に行い、実行前に承認を得ること。

```sql
-- 対象行が 1 件の Active/Prepared で、対応するイベントが 0 件であることの確認
SELECT count(*) FROM trade_proof.reward_event_result WHERE user_id='<user>' AND placement_id='<placement>';
-- 0 件の場合のみ閉じる（通常フローと同じ PreparedCanceled 扱い）
UPDATE trade_proof.player_zone_placement
SET state='Closed', final_event_sequence=0, close_reason='PreparedCanceled'
WHERE user_id='<user>' AND placement_id='<placement>' AND state IN ('Prepared','Active');
```

閉じた後は対象ユーザーが再ログインできることと、Gateway ログに
`Session accepted` が出ることを確認する。再発する場合はゾーンホスト側
（`ClientJoin` 応答停止など）の調査が先。詳細は
`docs/orphan-placement-cleanup-design_20260917.md` を見る。
