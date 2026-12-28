# Pi k3s を remote 構成（Redis / PostgreSQL / Progress / remote Gateway）へ移す手順と現状

作成日: 2026-09-16
対象: `maiota@192.168.0.71`（arm64、k3s、namespace default）。memory `pi-k3s-deployment` の前提に従う。

## 現状（2026-09-16 時点）

| 構成要素 | 状態 |
|---|---|
| auth / zonemanager / gateway | 2026-09-08 の image `99450321`。gateway は **Legacy artifact**（`PROGRESS_DB_PATH=/data/progress.db`、SQLite は 4KB + WAL、restored guilds 0） |
| Redis（`deploy/k8s/redis.yaml`） | **配備済み**。`redis:7.4-alpine`、AOF、PVC `redis-data` 1Gi、Service `redis:6379` |
| PostgreSQL 16（`deploy/k8s/postgres.yaml`） | **配備済み**。StatefulSet `progress-postgres`、PVC 4Gi、DB/ユーザー `progress` |
| canonical schema | **V5 適用済み**（`ProgressSchemaMigration status --expect-version 5` → `SchemaReady`） |
| cutover state | **fresh install として Ready**。旧 SQLite からの import は行っていない（中身が空だったため）。`source_manifest_sha256` は `sha256("seamless-pi-fresh-install-no-legacy-source-2026-09-16")`、guild cutover も同じ manifest で Ready |
| Secret | `gateway-realtime-secret`（`redis:6379`）、`progress-postgres-secret`、`progress-secret`、`zone-outbox-lease-secret`、`zone-transfer-handoff-secret`、`progress-tls`（自己署名 CA、SAN: progress / progress.default.svc / progress.default.svc.cluster.local、10 年）、ConfigMap `progress-ca`。生成値は Pi 上で作り、どこにも表示していない。TLS 素材は `/home/maiota/seamless/tls/`（600） |
| ProgressServer | **未配備**。GHCR に `seamless-progress` image が無い（CI が 09-15 から赤で build/push まで到達していなかった）。CI 緑化後の deploy job が overlay `pi-gate1` で配備する |
| remote Gateway | **配備不可**。remote artifact は protocol gate 1 では exit 78。gate 2 昇格（`docs/gate2-readiness-inventory_20260916.md`）が前提 |

## CI の deploy job の挙動

- repository variable `GATEWAY_DEPLOY` が `true` でない間は `deploy/k8s/overlays/pi-gate1`（Gateway を除いた base）を apply し、Gateway の image 更新も行わない。既存 Legacy Gateway Pod はそのまま。
- gate 2 昇格後に `GATEWAY_DEPLOY=true` を設定すると base（`deploy/k8s`）を apply し、Gateway も同じ SHA へ更新する。
- render は `kubectl kustomize <dir> --load-restrictor LoadRestrictionsNone | kubectl apply -f -`（skills.json を repository root から読むため。従来の `kubectl apply -k` はこの制限で失敗する）。

## 2026-09-16 完了: gate 2 昇格と Gateway の切替

- `64d7ef97` で gate 2 昇格、repository variable `GATEWAY_DEPLOY=true`、CI `51db80a1` の deploy で Gateway が remote artifact へ切替（`docs/gate2-readiness-inventory_20260916.md`）。
- `ZONEMANAGER_ADDRESS` は FQDN（`zonemanager.default.svc.cluster.local`）にした。短い名前だと Pod の resolver の search domain / AAAA で 1 呼び出しが 2 秒 deadline を超え、`[WARN] Runtime zone topology refresh failed closed: RpcException` が出続けた。
- `replicas: 2`（`fde6653d`）。`sessionAffinity: ClientIP` は先に入れてある。
- 旧 Legacy の `gateway-data` PVC は内容（空の progress.db + WAL）を `/home/maiota/seamless/backup/gateway-data-legacy-sqlite-20260916.tgz` に退避してから削除。`seamless-sqlite-backup` CronJob は auth.db 用なので残す。

## 残りの手順（gate 2 昇格後）— 完了済みの記録

1. `RemoteProgressProtocolCapability.CurrentClientProgressProtocol = 2`、`RemoteGatewayAdmissionBridgeTests` の assert、`AdventureTrailRemoteE2ETests` の Skip 解除を 1 コミットで入れる。
2. GitHub の repository variable `GATEWAY_DEPLOY=true` を設定して develop を push。deploy job が Gateway を remote artifact へ切り替える。
3. `kubectl logs deploy/gateway | head` で `GATEWAY_PROGRESS_MODE=remote` の起動と Progress への TLS 接続を確認。exit 78 なら `[FATAL]` 行を読む。
4. `gateway-data` PVC と `seamless-sqlite-backup` CronJob は remote 構成では不要。Gateway が remote で安定してから削除する（`backup-cronjob.yaml` は CI が apply し続けるので、削除時は workflow からも外す）。
5. Unity 実機で `docs/gate2-v2-verification-checklist_20260915.md` G2-01〜07。

## 手作業で行った操作の再現（新しい Pi を作るとき）

```bash
# Pi 上、KUBECONFIG=/home/maiota/.kube/config
kubectl create secret generic gateway-realtime-secret --from-literal=REDIS_CONNECTION_STRING="redis:6379"
PG_PASSWORD="$(openssl rand -hex 24)"
kubectl create secret generic progress-postgres-secret --from-literal=POSTGRES_PASSWORD="$PG_PASSWORD"
kubectl create secret generic progress-secret \
  --from-literal=PROGRESS_POSTGRES_CONNECTION_STRING="Host=progress-postgres;Port=5432;Database=progress;Username=progress;Password=$PG_PASSWORD" \
  --from-literal=PROGRESS_SERVICE_SECRET="$(openssl rand -base64 48)"
kubectl create secret generic zone-outbox-lease-secret --from-literal=ACTIVE_SECRET="$(openssl rand -base64 32)" \
  --from-literal=RECOVERY_SECRET="$(openssl rand -base64 32)" --from-literal=VALIDATOR_SECRET="$(openssl rand -base64 32)"
kubectl create secret generic zone-transfer-handoff-secret --from-literal=ZONE_TRANSFER_HANDOFF_SECRET="$(openssl rand -base64 32 | tr -d '\n')"
# TLS: EC P-256 の自己署名 CA と SAN 付きサーバー証明書（10 年）→ secret tls progress-tls / configmap progress-ca
# Redis / PostgreSQL を apply → ProgressSchemaMigration（linux-arm64 self-contained publish を scp）で
#   apply → cutover Ready 行 → apply --to-version 2 → 3 → guild_cutover_state Ready → 4 → 5
```

`ProgressSchemaMigration` は `dotnet publish -c Release -r linux-arm64 --self-contained -p:PublishSingleFile=true` で 80MB の単一バイナリになり、`kubectl port-forward svc/progress-postgres 15432:5432` 越しに実行した。接続文字列は `progress-secret` から読んで環境変数に入れるだけで、出力には含めない。
