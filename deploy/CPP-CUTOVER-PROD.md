# SeamlessMMO C++ 本番切り替え手順

対象は Pi の k3s `default` にある Auth・ZoneManager・Progress・Gateway 各1台と、i3 の `seamless-zone@*.service` 4台。PostgreSQL 16 Canonical V6、Redis、Auth の `auth-data`、i3 の outbox を引き継ぐ。Gateway の LoadBalancer UDP 9050、Auth の Ingress、配布済み Unity クライアント、DNS、既存の接続キーと Secret を維持する。以下の本番コマンドは承認済みの作業枠で所有者が実行する。


## 1. メンテナンス前（停止枠とは別）

1. 越境修正を含む確定コミットと、同じソースから生成した4本の `linux/arm64` イメージと `linux/amd64` ゾーンを用意する。確定成果物で [ローカル往復の入口](./pi/rehearse-cpp-release.ps1) を実行し、§8 の全項目が合格するまで本番は止めない。
2. 所有者が C++ 専用の GHCR private パッケージを使う。既存の `ghcr-pull` に各パッケージの read 権限が既存の資格情報のまま付与できることを確認する。C# パッケージ、既存の `:latest`、Secret 値を維持する。
3. i3 のゾーンは [world pack 手順](../server-cpp/zone/WORLD_PACK.md) に従い確定コミットからビルドする。4 ゾーンの名前・ID・座標原点、`/app/seamless-zone`、`/app/skills.json`、`/app/world-pack` のハッシュ、Ubuntu 24.04 での起動を確認する。所有者が承認済み経路で bundle と `deploy/i3-cpp/{switch-zone-release.sh,zone-launch,override.conf,check-outbox.py}` を i3 に渡し、`bash ./switch-zone-release.sh stage "$bundle" "$release"` で確認後、`sudo bash ./switch-zone-release.sh stage "$bundle" "$release" --apply` で事前配置する。
4. i3 の全4ユニットのユーザー、`HOME`、`XDG_CONFIG_HOME`、outbox と Guardian の実パスを所有者が確認する。既存 `zone-env.sh` → `zone-secrets.env` → `zones/<名前>.env` を同じ順に読む。環境ファイルの中身を表示せず、参照される保存先と権限だけ照合する。Gateway の管理 world に別の実データが見つかった場合は、双方で同じ既存保存経路を使えるまで保留する。

### ビルド・push・固定

Windows のローカル Docker Desktop で、`$build` に成果物の新規保存先を指定し、確定コミットだけをビルド対象にしたことを確認して実行する。

```powershell
$approvedSha = git rev-parse HEAD
$sha = $approvedSha.Substring(0,8)
pwsh -NoProfile -File deploy/pi/build-cpp-images-arm64.ps1 -ExpectedCommit $approvedSha -Tag "cpp-$sha-arm64" -OutputDirectory "$build"
python deploy/k8s-cpp-prod/prepare.py pin --build "$build" --overlay deploy/k8s-cpp-prod/kustomization.yaml
kubectl kustomize deploy/k8s-cpp-prod --load-restrictor LoadRestrictionsNone
```

4本の `*-build.json`、`images.txt`、ソースと tar の SHA-256 を保存する。リポジトリの digest は準備試験の候補を指すため、確定ビルドの出力で上書きする。以下だけは所有者が Docker/GHCR 認証済みのビルド端末で実行する。タグはアップロードの目印に使い、稼働定義は digest を使う。各 push の前に未使用のリリースタグであることを所有者が確認し、digest が変換・不一致だった場合は中止する。

両スクリプトはビルド入力に未コミットの変更があると停止する。指定した SHA の入力だけを承認済みコミットから展開する。コマンドに `-ValidateOnly` を追加すると、Docker 起動と成果物作成より前に入力の検査だけを実行できる。

```bash
set -euo pipefail
services=(progress auth zonemanager gateway)
tag="cpp-$short_commit-arm64"
manifest_digest() {
    docker buildx imagetools inspect "$1" --format '{{json .Manifest}}' |
        jq -er '.digest | select(test("^sha256:[0-9a-f]{64}$"))'
}
for service in "${services[@]}"; do
    repo="ghcr.io/maiotachannel/seamless-cpp-$service"
    expected=$(jq -er '."containerimage.digest"' "$build/$service-build.json")
    docker push "$repo:$tag"
    test "$(manifest_digest "$repo:$tag")" = "$expected"
    test "$(manifest_digest "$repo@$expected")" = "$expected"
    docker buildx imagetools inspect "$repo@$expected" --format '{{json .Image}}' |
        jq -e '.os == "linux" and .architecture == "arm64"' >/dev/null
done
```

コマンド仕様は Docker の公式資料を参照する。[imagetools inspect](https://docs.docker.com/reference/cli/docker/buildx/imagetools/inspect/)

### Pi の残容量

Pi で `df -B1 /var/lib/rancher/k3s` と node の imagefs 使用率を確認する。調査時の空きは約4.6 GiB、84%から GC 開始の85%までの目安は約297 MiB、GC の低水位は80%。確定版の4本は圧縮 blob 約39 MiB、展開した layer tar 約130 MiB。隔離した ext4・containerd の実測では tar を1本ずつ置いて import し、依存順で約226 MiB 増が一時ピーク、取込後は約178 MiB 増だった。Pi は計測対象外であり、バックアップ、一時書き込み、使用率の丸めを含めて現地の値から再計算する。4本は依存順に1本ずつ Pod を上げ、readiness、digest、容量を確認してから次へ進む。C# を即時再起動できる容量と再取得経路が確保できない場合、使用率が想定を超えた場合は中断する。不要イメージは所有者が対象を個別照合し、現在の Pod と旧 C# 復帰用の参照を保全する。

## 2. CD 凍結・現行定義の保存（目安 10～20 分、通常は停止前）

所有者が `github_repo`、`approved_context`、Pi の登録 runner 名と `runner_unit` を指定する。`restore` にクラスタ外のアクセス制限済み絶対パスを指定し、`mkdir -m 0700 "$restore"` で新規作成する。自動 `AUTO_DEPLOY` と手動 `workflow_dispatch` は同じ workflow を無効化する。GitHub 上で待機・実行中の該当 run や他の本番 writer が一つでも残っていれば停止に進まない。既に動いている deploy は完了後に定義を取り直すか、所有者が履歴を確認して処置する。

```bash
gh workflow disable backend-cicd.yml --repo "$github_repo"
test "$(gh api "repos/$github_repo/actions/workflows/backend-cicd.yml" --jq .state)" = disabled_manually
gh api --paginate "repos/$github_repo/actions/workflows/backend-cicd.yml/runs?per_page=100" \
    --jq '.workflow_runs[] | select(.status != "completed") | [.id,.event,.status,.html_url] | @tsv' > "$restore/backend-cd-pending.tsv"
test ! -s "$restore/backend-cd-pending.tsv"
gh api --paginate "repos/$github_repo/actions/runners?per_page=100" \
    --jq '.runners[] | [.name,.status,.busy] | @tsv'
```

Pi 上で `systemctl list-units --all 'actions.runner.*.service'`、`systemctl status "$runner_unit"` を確認する。該当 runner が idle で機器・リポジトリ・ユニットを特定できたら `sudo systemctl stop "$runner_unit"`、`test "$(systemctl is-active "$runner_unit" || true)" = inactive` を実行し、GitHub 上でも offline を確かめる。runner 停止が他作業と競合する、状態の取得に失敗する、共有 runner や別の配備経路を封じられない場合は中止する。workflow 無効の確認と pending 一覧は入口閉鎖の直前にもう一度確認する。C++ 稼働中は C# workflow を無効のままにする。runner 再起動は別用途が必要な場合に所有者が判断する。C# 復帰後も無効を維持し、所有者が再開対象の定義を確認してから `gh workflow enable backend-cicd.yml --repo "$github_repo"` を判断する。

恒久対策案は、旧 workflow が最初の scale/apply より前に稼働中の4 Deployment と cutover 作業を識別する明示的な状態を検査し、C++ または切り替え中なら終了させること。GHA の concurrency と手動切り替えで共通のロックを設け、状態の読み取り失敗でも停止させる。今回の運用では workflow 無効化と runner 停止を必須にする。[gh workflow disable](https://cli.github.com/manual/gh_workflow_disable) [gh api](https://cli.github.com/manual/gh_api)

### 直前スナップショットと旧 C# の再取得確認

Linux の所有者管理端末で実行する。§1 の `manifest_digest` を同じ管理シェルで定義する。kubectl context を照合後、既存の Deployment と Pod 状態を保存する。旧タグは `12e8b55d12b6ca46b34f493fd4c5c7d0b532b95f`。タグが動いていないことと、実際に稼働した旧 digest の再取得を確認する。既存予約のタグと異なる本番定義が来た場合は作業を止めて計画を取り直す。

```bash
set -euo pipefail
umask 077
k=(kubectl --context "$approved_context" -n default)
services=(progress auth zonemanager gateway)
old_tag=12e8b55d12b6ca46b34f493fd4c5c7d0b532b95f
"${k[@]}" get deployment "${services[@]}" -o json > "$restore/live-deployments.json"
"${k[@]}" get hpa -o json | jq -e '
  [.items[] | .spec.scaleTargetRef.name | select(IN("auth","zonemanager","progress","gateway"))] | length==0'
kubectl kustomize deploy/k8s-cpp-prod --load-restrictor LoadRestrictionsNone > "$restore/cpp.yaml"
kubectl kustomize deploy/k8s --load-restrictor LoadRestrictionsNone > "$restore/base.yaml"
printf '{}\n' > "$restore/old-digests.json"
for service in "${services[@]}"; do
    repo="ghcr.io/maiotachannel/seamless-$service"
    jq -e --arg s "$service" --arg ref "$repo:$old_tag" '
      .items[] | select(.metadata.name==$s) |
      .spec.replicas==1 and ([.spec.template.spec.containers[].image] | index($ref)!=null)
    ' "$restore/live-deployments.json" >/dev/null
    "${k[@]}" get pods -l "app=seamless-$service" -o json > "$restore/$service.old-pods.json"
    old=$(jq -er --arg repo "$repo@" '
      [.items[] | select(.metadata.deletionTimestamp==null) | .status.containerStatuses[]
        | select(.ready) | .imageID | sub("^docker-pullable://";"") | select(startswith($repo))] |
      if length==1 then .[0] | split("@")[1] else error("expected one ready old image") end
    ' "$restore/$service.old-pods.json")
    top=$(manifest_digest "$repo:$old_tag")
    arm=$(docker buildx imagetools inspect --raw "$repo:$old_tag" | jq -r '
      [.manifests[]? | select(.platform.os=="linux" and .platform.architecture=="arm64") | .digest] |
      if length>1 then error("ambiguous arm64") else .[0] // "" end')
    [[ $old == "$top" || $old == "$arm" ]]
    test "$(manifest_digest "$repo@$old")" = "$old"
    docker pull --platform linux/arm64 "$repo@$old"
    jq --arg svc "$service" --arg sha "$old" '.[$svc]=$sha' "$restore/old-digests.json" > "$restore/old-digests.next"
    mv "$restore/old-digests.next" "$restore/old-digests.json"
done
python deploy/k8s-cpp-prod/prepare.py plan --live "$restore/live-deployments.json" \
    --cpp "$restore/cpp.yaml" --base "$restore/base.yaml" \
    --old-digests "$restore/old-digests.json" --out "$restore/plan" | tee "$restore/deployment-audit.txt"
```

現行の replicas が全対象1、HPA が対象外であることを必須とする。再開時は保存した replicas を使う。調査スナップショットで意図した変更は4イメージ、各停止猶予30→60秒、Auth の実行 UID/GID と fsGroup、Progress の strategy、readiness、preStop、root filesystem と CA volume/mount。Auth の `AUTH_TRUSTED_PROXY_CIDRS`、各 Deployment の再起動 annotation・既定値・resources、Gateway の `ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS` と `GATEWAY_MAX_REGISTERED_ZONES` の ConfigMap 参照、Secret の名前/キー、既存 mount と env を現行値から保持する。調査時の4定義に command・args・initContainer の上書きはない。新たな上書きや Progress の CA/lifecycle 競合を検知したら計画生成は停止する。所有者は `deployment-audit.txt` の `change` と `retain` を確認し、`unexpected=0` を全4件で確認する。

```bash
patch_deployment() {
    local service=$1 direction=$2 rv plan
    rv=$("${k[@]}" get deployment "$service" -o jsonpath='{.metadata.resourceVersion}')
    plan="$restore/$service-$direction.patch.json"
    jq --arg rv "$rv" '[{op:"test",path:"/metadata/resourceVersion",value:$rv}]+.' \
       "$restore/plan/$service.$direction.json" > "$plan"
    "${k[@]}" patch deployment "$service" --type=json --patch-file "$plan"
}
stop_deployment() {
    local service=$1 pod
    "${k[@]}" get pods -l "app=seamless-$service" -o name > "$restore/$service.stopping"
    "${k[@]}" scale deployment "$service" --replicas=0
    while IFS= read -r pod; do
        "${k[@]}" wait --for=delete "$pod" --timeout=120s
    done < "$restore/$service.stopping"
    test -z "$("${k[@]}" get pods -l "app=seamless-$service" -o name)"
}
start_deployment() {
    local service=$1 variant=$2 ref sha
    ref=$(jq -er --arg v "$variant" '.[$v]' "$restore/plan/$service.images.json")
    sha=${ref##*@}
    "${k[@]}" scale deployment "$service" --replicas="$(jq -er '.spec.replicas' "$restore/plan/$service.snapshot.json")"
    "${k[@]}" rollout status deployment "$service" --timeout=180s
    "${k[@]}" get pods -l "app=seamless-$service" -o json |
        jq -e --arg ref "$ref" --arg sha "$sha" '
          [.items[] | select(.metadata.deletionTimestamp==null) | .status.containerStatuses[]
            | select(.ready and ((.imageID | sub("^docker-pullable://";"")) == $ref or .imageID == $sha))]
          | length==1' >/dev/null
}
```

## 3. 停止判定と復元点（目安 15～35 分）

承認済みの既存入口で新規接続とアカウント更新を止める。Gateway と Zone を動かしたまま既存ユーザーが通常終了するのを待つ。入口閉鎖後、回復猶予を挟んで2回連続、次をすべて確認する。

| 確認元 | 進行条件 |
|---|---|
| Gateway の `/metrics` | `gateway_client_sessions = 0`、`gateway_pending_progress_saves = 0`、`gateway_deferred_control_sends = 0`。越境進行中の件数を運用ログと配置から照合し0。 |
| 4 Zone の `/metrics` と退役・ACK 記録 | 各 `zoneserver_active_players = 0`。各名前・登録 ID の未 ACK journal 件数が0、退役や replay の未完了なし。カウンタが取れない場合は開始しない。 |
| Canonical V6 | Active 配置、Prepared 配置、未完了 recovery claim、未配送 Progress outbox 各0。 |
| Redis | 本番に設定された既存 prefix で live な client owner が0。Zone 側の通常登録と client/placement owner を区別し、帰属不明、期限切れ保留、フェンス不整合がない。 |

```bash
"${k[@]}" exec -i progress-postgres-0 -- psql -X -v ON_ERROR_STOP=1 -U progress -d progress -At <<'SQL'
SELECT 'active', count(*) FROM trade_proof.player_zone_placement WHERE state='Active';
SELECT 'prepared', count(*) FROM trade_proof.player_zone_placement WHERE state='Prepared';
SELECT 'recovery_claims', count(*) FROM trade_proof.player_lifecycle_recovery_claim;
SELECT 'progress_outbox', count(*) FROM trade_proof.player_progress_outbox WHERE delivered_at IS NULL;
SQL
```

SQL 結果は4行すべて `|0`。Redis は設定済み prefix の `:{gateway-realtime}:ownership:*` のうち型が hash の session owner だけを数える。恒久カウンタ `fencing` と ZSET の `index` は対象外。以下で `redis_prefix` と `redis_db` は既存の prefix と DB 番号。TTL 中の hash が1件でもあれば残存扱いとする。

```bash
"${k[@]}" exec deploy/redis -- sh -ec '
    keys=$(redis-cli -n "$2" --scan --pattern "$1:{gateway-realtime}:ownership:*")
    count=0
    while IFS= read -r key; do
        test -n "$key" || continue
        kind=$(redis-cli -n "$2" --raw TYPE "$key")
        case "$kind" in hash) count=$((count + 1));; string|zset|none) :;; *) exit 1;; esac
    done <<EOF
$keys
EOF
    printf "client_owner_count=%s\n" "$count"
    test "$count" -eq 0
' check "$redis_prefix" "$redis_db"
```

Zone journal は4つの実ルートから quiescent 時点のコピーを取り、コピー側に `python3 ./check-outbox.py "$core_copy" "$east_copy" "$south_copy" "$west_copy"` を実行して計数する。全4ルートの対応、`total_unacknowledged=0`、フレームの整合性を確認する。保存領域の範囲を確定できない場合や不整合時は中止する。

C# Gateway は手元の60秒猶予で2回とも137。提供された現行 Deployment は30秒で、手元の接続数0の再試験でも30.27秒で137だった。C# の主ループの停止条件はコンソール入力または Windows 専用の PrivateRuntimeControl で、Linux コンテナの SIGTERM をループ停止へ渡す実装は対象ソースで確認できなかった。通常停止の時間内完了を前提にしない。上表が全件ゼロかつ入口を閉じたと観測できた場合に限り、通常のスケールによる kubelet の猶予満了を許容する。別途 Pod を force delete しない。137 後は Pi 上の `sudo k3s crictl ps --no-trunc --name gateway` を保存済み Pod の container ID と照合し、対象旧タスク停止、`kubectl get endpointslice -l kubernetes.io/service-name=gateway` の旧宛先消滅、SQL/owner の再検査を揃えてから進む。1件でも残る、観測欠落、古いプロセスが残る場合は中断し、入口を閉じたまま旧構成で回復する。

1. i3 で `sudo systemctl stop seamless-zone@{StarterTown,StarterTownEast,StarterTownSouth,StarterTownWest}.service`。全 inactive、対応プロセスなし、開いている journal lock なしを照合する。i3 で停止済み outbox と Guardian、設定下の永続データを、所有者が確認した実パスで束ねる。

   ```bash
   sudo tar --numeric-owner --acls --xattrs -cpf "$backup_outbox" -C "$outbox_parent" -- "${outbox_relative_paths[@]}"
   sudo tar -tf "$backup_outbox" >/dev/null
   sudo sha256sum "$backup_outbox"
   ```

   隔離先へ展開し、同じ `check-outbox.py` で4ルートの未 ACK 0 を再確認する。

2. Gateway → ZoneManager を順に scale 0。Pod 停止と EndpointSlice からの脱落を確認する。Auth は入口を閉じたまま `auth-data` を読み取りでマウントする専用 Job を使う。Job は現行 Auth と同じノードを要求する。既存 backup CronJob の保持期間処理はコピーしない。

   ```bash
   for service in gateway zonemanager; do stop_deployment "$service"; done
   job_file=deploy/k8s-cpp-prod/auth-restore-point.yaml
   "${k[@]}" create --dry-run=client -f "$job_file" -o json > "$restore/auth-job.json"
   jq -er '.spec.template.spec.containers[0].args[0]' "$restore/auth-job.json" > "$restore/auth-backup.sh"
   bash -n "$restore/auth-backup.sh"
   if grep -En '(^|[;[:space:]])(rm|xargs|find|unlink)([[:space:]]|$)|-delete' "$restore/auth-backup.sh"; then exit 1; fi
   jq -e '.spec.template.spec.volumes |
      map(.persistentVolumeClaim.claimName) | sort == ["auth-data","seamless-backups"]' "$restore/auth-job.json"
   jq -e '.spec.template.spec.containers[0].volumeMounts |
      any(.name=="auth-data" and .readOnly==true)' "$restore/auth-job.json"
   job=$("${k[@]}" create -f "$restore/auth-job.json" -o name)
   "${k[@]}" wait --for=condition=complete "$job" --timeout=5m
   "${k[@]}" logs "$job" | tee "$restore/auth-backup-job.log"
   ```

   ログの `/backup/auth-cutover/snapshot.<一意名>/auth.db` と SHA-256 を控える。 `seamless-backups` PVC の PV と既存の hostPath/local path を確認後、Pi 上で `sudo cat "$backup_pv_root/auth-cutover/$snapshot/auth.db" > "$protected_copy"`。所有者の承認済み経路でクラスタ外へコピーして hash を照合し、`sqlite3 -readonly "$protected_copy" 'PRAGMA integrity_check;'` が `ok`。取得前後に Auth 書き込みがあった場合は再取得する。

3. Auth → Progress を順に停止し、旧 Pod と EndpointSlice を確認する。PostgreSQL と Redis はこの時点で稼働したまま復元点を取る。

   ```bash
   for service in auth progress; do stop_deployment "$service"; done
   "${k[@]}" exec progress-postgres-0 -- pg_dump -U progress -d progress -Fc > "$restore/progress.dump"
   pg_restore --list "$restore/progress.dump" > "$restore/progress.toc"
   "${k[@]}" exec deploy/redis -- sh -ec '
       snap=$(mktemp)
       trap "rm -f -- \"$snap\"" EXIT
       redis-cli --rdb "$snap" >/dev/null
       cat "$snap"
   ' > "$restore/redis.rdb"
   redis-check-rdb "$restore/redis.rdb"
   sha256sum "$restore/progress.dump" "$restore/redis.rdb"
   ```

   PostgreSQL 16 の隔離先で dump を restore し、Canonical V6 の schema fingerprint を照合する。Redis は Pod `/tmp` に RDB 1本分の余裕を要する。復元点の UTC 作業 ID、四種の保存先・ハッシュ、停止後の generation/epoch・owner・journal 照合結果を同じ記録にする。Pi/i3 からクラスタ外にコピーした SQLite・outbox もハッシュを再計算する。復元点か停止判定に失敗した場合、差分適用を始めず、C# を依存順で復帰し延期する。

## 4. C++ の起動と受入（目安 10～20 分と 15～30 分）

```bash
"${k[@]}" apply --server-side -f "$restore/plan/progress.reward-configmap.json"
for service in "${services[@]}"; do patch_deployment "$service" forward; done
for service in "${services[@]}"; do start_deployment "$service" new; done
"${k[@]}" exec deploy/progress -- /app/progress-ready
```

各サービスで Pi が起動した実体の manifest digest を比較する。imageID を manifest へ解決できない場合は Pi 上の既存 `sudo k3s ctr -n k8s.io images ls` と CRI の読み取りで照合し、根拠が取れるまで進まない。pod readiness、既存の `progress-tls` と `progress-ca/ca.crt`、Gateway の `SSL_CERT_FILE` による Progress の保存要求成功まで確認する。別の証明書や CA を投入しない。

i3 上で dry-run、次に適用する。全4件の ExecStart が `/opt/seamless-cpp/zone-launch` であることを確認して起動する。

```bash
bash ./switch-zone-release.sh activate "$release"
sudo bash ./switch-zone-release.sh activate "$release" --apply
sudo systemctl start seamless-zone@{StarterTown,StarterTownEast,StarterTownSouth,StarterTownWest}.service
systemctl is-active seamless-zone@{StarterTown,StarterTownEast,StarterTownSouth,StarterTownWest}.service
curl -fsS http://127.0.0.1:17061/api/zones
```

activate が中断された場合はゾーンを起動せず、障害を解消して `sudo bash ./switch-zone-release.sh rollback --apply` を実行する。実行中断の記録を検知すると前状態へ復旧する。管理外 drop-in を検知した場合は停止して、所有者が由来確認と復元を行う。

検証端末だけ入口を許可し、配布済み Unity クライアントで既存アカウント、進行継続、越境先への到着、越境中と直後の終了・再ログイン、通常ログアウトを確認する。Progress 503、回復・退役・outbox、Pi SD カード、Pod 再起動を確認してから一般入口を開ける。停止枠は事前配置を前提に約40～85分（切り戻し分を別途20～40分）。確定版のローカル計測では C# の停止に約61秒、停止後の C++ の readiness に約8秒かかった。逐次 import と起動はローカルの参考値であり、現地では Pi の imagefs、旧イメージの再取得、復元点の作成と搬出にかかる時間から見積もり直す。受入試験で復旧が成立しない場合はこの時間を延ばして続行せず、入口を閉じて切り戻しの判断へ進む。

### 既知の制限と運用

越境中または直後にクライアントが切断され、その越境を完了する通知が欠落し続けると、両ゾーンが正常でも Gateway が旧セッションと所有権を保持し続ける。同じアカウントの Hello は認証し直しても `SessionRetiring` で拒否され、再入場できない。単発の UDP 欠落には再送が働く。永続 outbox から通知を再現できなくなった場合や、通知が継続的に拒否される場合に、この制限が問題になる。

- 切断後60秒を超えた転送を Gateway は `[WARN] Disconnected transfer still pending` として記録し、`gateway_disconnected_transfer_waits_over_60s` に計上する。ログの `user`、`sourcePlacement`、`destinationPlacement`、`phase`、`elapsedSeconds` と、Progress の配置・回復状態、ZoneManager のゾーン登録世代を時刻付きで保存する。ゲージが1以上の状態が続いた時点で対応を開始する。容量が埋まるまで待たない。
- Loki では、Grafana Explore の `Seamless Loki` または制御パネルの「検索とグラフ」にあるログ画面で `{job="seamless-k8s"} |= "Disconnected transfer still pending"` を検索する。転送が未確認のときは Gateway Pod の標準出力を採取する。ゲージは Prometheus の Targets で Gateway の scrape が正常であることを確認してから、Grafana の Prometheus データソースで参照する。制御パネルで当該系列が未表示の場合も Grafana Explore で直接照会できる。アラート案は `gateway_disconnected_transfer_waits_over_60s >= 1` が連続1分で警報。scrape 停止は別途検知する。設定はここでは適用しない。
- ゲージは Gateway 内で待っている転送の件数。0への復帰だけでは解決と判定しない。ゲージが下がった後も、対象配置の閉鎖、回復の完了、同一アカウントの再入場を確認する。

以下は、**Switch 成功、越境元 `Closed`、越境先 `Active`、Gateway が `ConfirmingRetirement` で待ち、`RetirementApplied` が欠落**した1ケースで実証した保守手順。Prepare・Drain・Switch の応答が不明な場合や Visit が欠落した場合は、上記の証拠を保全して責任者へ判断を仰ぐ。

1. 対象の越境先ゾーンと Gateway の接続断を告知し、配置IDと現登録世代を記録する。ゾーン再起動で対象ゾーンの他プレイヤーの接続も切れる。
2. 永続 outbox を維持したまま、越境先の `seamless-zone@<名前>.service` だけを再起動する。ZoneManager で登録世代が進み、Progress で対象の旧 placement が `Closed`、対象の未完了回復クレームが0、該当する回復完了が記録されたことを確認する。確認できない場合は停止し、採取した証拠を残す。再起動を繰り返さない。
3. 回復完了の確認後に Gateway を再起動する。Gateway の全接続が切れる。再起動後、同一アカウントの再入場と終了後の配置の閉鎖を確認する。失敗した場合は状態を保存し、責任者へ判断を仰ぐ。

この操作では outbox・DB・Redis の永続データを削除、巻き戻ししない。復旧の判断は状態で行い、所要秒数は保証しない。[越境切断の比較・復旧記録](../outputs/cpp-transfer-disconnect-20261201/REPORT.md#最終方針--通知欠落を既知の制限として検知する)

## 5. 通常の C# 切り戻し（目安 20～40 分）

起動・受入のどれかを満たせない場合は入口を閉じたまま、§3 と同じ観測で drain する。C++ Zone → Gateway → Auth/ZoneManager → Progress の順で停止し、旧プロセス・EndpointSlice・outbox lock の消滅を待つ。通常の切り戻しでは状態ストアを継続して使う。

```bash
# i3 の所有者。全ゾーン停止後に実行。
bash ./switch-zone-release.sh rollback
sudo bash ./switch-zone-release.sh rollback --apply
# Pi 管理端末。切り替え途中なら C++ を適用した対象のみ逆パッチ。
for service in gateway auth zonemanager progress; do stop_deployment "$service"; done
for service in "${services[@]}"; do
    current=$("${k[@]}" get deployment "$service" -o json | jq -er --arg s "$service" '
        .spec.template.spec.containers[] | select(.name==$s) | .image')
    cpp=$(jq -er .new "$restore/plan/$service.images.json")
    old=$(jq -er .old "$restore/plan/$service.images.json")
    saved=$(jq -er --arg s "$service" '.spec.template.spec.containers[] | select(.name==$s) | .image' \
        "$restore/plan/$service.snapshot.json")
    if [[ $current == "$cpp" ]]; then
        patch_deployment "$service" rollback
    elif [[ $current == "$saved" && $current != "$old" ]]; then
        # 未変更の対象も保存した旧 digest に固定する。他の項目は現行のまま。
        "${k[@]}" get deployment "$service" -o json > "$restore/$service.unmodified.json"
        jq --arg new "$old" --arg s "$service" --slurpfile saved "$restore/plan/$service.snapshot.json" '
          (.spec.template.spec.containers|map(.name)|index($s)) as $i
          | ("/spec/template/spec/containers/"+($i|tostring)+"/image") as $p
          | [{op:"test",path:"/metadata/resourceVersion",value:.metadata.resourceVersion},
             {op:"test",path:"/spec/replicas",value:0},
             {op:"test",path:"/spec/template",value:$saved[0].spec.template},
             {op:"test",path:"/spec/strategy",value:$saved[0].spec.strategy},
             {op:"replace",path:$p,value:$new}]' "$restore/$service.unmodified.json" > "$restore/$service.pin-old.json"
        "${k[@]}" patch deployment "$service" --type=json --patch-file "$restore/$service.pin-old.json"
    else
        test "$current" = "$old"
    fi
    # API の既定値を含め、保存した現行状態との差が旧イメージの digest 固定だけであることを確認。
    "${k[@]}" get deployment "$service" -o json |
        jq -e --arg s "$service" --arg old "$old" --slurpfile saved "$restore/plan/$service.snapshot.json" '
          .spec.strategy==$saved[0].spec.strategy and
          (.spec.template==($saved[0].spec.template | (.spec.containers[] | select(.name==$s) | .image)=$old))'
done
for service in "${services[@]}"; do start_deployment "$service" old; done
# i3。旧 ExecStart を全4件照合して再開。
sudo systemctl start seamless-zone@{StarterTown,StarterTownEast,StarterTownSouth,StarterTownWest}.service
```

C# Progress の DB 世代と V6 指紋、4 Zone 登録、再ログイン、進行の継続、通常終了を確認してから入口を開ける。破損や互換拒否の場合は §6 へ移り、C# workflow は入口再開後も §2 の所有者判断まで停止する。

### Gateway だけを戻す場合

**Gateway を、ゴーストの世代番号を時刻から始める変更（`bca9e681`）より前の版（それ以前の C++ 版と C# 版の両方）へ戻すときは、i3 の `seamless-zone@*.service` 4台を含むすべての Zone も再起動する。** 再起動しないと、隣のゾーンのプレイヤーや NPC（ゴースト）が見えないままになる。

この変更以降の Gateway は、世代番号を時刻（現在は Redis の時刻）から始める（約 1.8e16）。以前の版は小さい番号から始める。Zone は受け取った最大の世代番号を再起動まで保持し、それより小さい番号を拒否する。時間の経過や Gateway の再起動では直らない。

- 順序: 入口を閉じて drain → 全 Zone を停止 → Gateway を停止して戻す → 全 Zone を起動 → 隣のゾーンのゴーストが見えることを確認 → 入口を開く。
- 新しい Gateway と、以前の C++ 版または C# 版の Gateway を同時に動かさない。同じ理由でゴーストが消える。
- 新しい版へ進めるときは、Zone の再起動は要らない。

## 6. データ破損時の復元

復元点取得後の確定更新の損失を伴い得る。まず入口を閉じ、全アプリ・ジョブの書き込みを停止する。いまのデータと診断情報をクラスタ外の別世代へコピーし、復元対象の UTC 作業 ID と失われる更新を所有者が承認する。ハッシュ、保存元、コピー先の UID/GID・権限、空きが揃うまで元の保存先を操作しない。まず隔離先に戻す。

| 順序 | 復旧先と検査 |
|---|---|
| 1. PostgreSQL | PostgreSQL 16 の隔離クラスタの空 DB へ `pg_restore --exit-on-error --single-transaction -U progress -d "$recovery_db" "$restore/progress.dump"`。V6 指紋、progress revision・session/consumer epoch と recovery/placement を比較し、所有者が承認した同一世代を既存 `progress-postgres-data` 側へ復旧する。サービス起動の generation が以前に観測した上限を下回る、owner と epoch が矛盾する場合は開放を中止する。 |
| 2. Auth SQLite | 停止中の `auth-data`。旧 `auth.db` と付随する `-wal` / `-shm` をセットで退避する。新たな一時名のファイルに `install -m 0600 -o 1654 -g 1654 "$protected_copy" "$auth_pv_root/.auth-cutover-restore.db"`、同一ディレクトリで integrity check / hash / owner を検証し、旧 journal を退避した後に `mv -T "$auth_pv_root/.auth-cutover-restore.db" "$auth_pv_root/auth.db"`。Auth を起動して DB 応答を確認する。 |
| 3. Redis | Redis 7.4 の隔離先で `dump.rdb` を AOF 無効で起動し、既存復元点と key 数・型・TTL・owner/fence の整合を確認する。隔離先で `CONFIG SET appendonly yes`、書き換え完了・`aof_last_bgrewrite_status:ok`、同じ AOF だけで再起動して確認。実 Redis を停止し、退避した既存 AOF ディレクトリと同じ owner、相対パス、設定で検証済み AOF 一式を既存 `redis-data` に復旧する。RDB と旧 AOF は混ぜない。lease の TTL が消えた場合も PostgreSQL/outbox と突き合わせ、フェンスが後退する場合は停止する。 |
| 4. i3 outbox | 全4 Zone と Guardian の対応する実ディレクトリ。一旦空の隔離ディレクトリで `sudo tar --numeric-owner --acls --xattrs -xpf "$backup_outbox" -C "$staging"`。同じ user、zone ID、実パス、journal identity、lease owner/fence、最後の ACK と次 sequence、Guardian の世代を照合してから既存ルートへ復旧する。現在のディレクトリを別名で退避し、出所不明のファイルや lock を削除しない。 |

取得時の世代と最新の PostgreSQL・Redis・journal のフェンス情報に食い違いがあれば単体復元で受付再開しない。その復元点で同じ世代を再現するか、最新状態からの回復を所有者が判断する。入口を閉じたまま PostgreSQL、Redis、Progress、Auth、ZoneManager、Gateway、Zone の順に起動し、V6、readiness、地域登録、クライアントの再ログインと進行、通常退役を検証する。手元の演習は隔離した SQLite・Redis・Zone の再起動を含む。所有者の環境での複数ストア同時復旧は別途所要時間を測る。

## 7. 本番作業の権限と中止条件

GHCR push と private package の read 権限、GitHub workflow 停止、Pi 上の runner と i3 の systemd 操作、Pi/i3 でのファイル／イメージの保全は所有者が実行する。初期の準備試験では本番へ接続していない。確定コミットのテスト、旧 C# の GHCR 再取得、Pi の実 imagefs、outbox 未 ACK 件数の測定、CD 凍結、クラスタ外の検証済み復元点が揃うまで作業枠を開始しない。

## 8. 確定コミットで必須のローカル受け入れ

Zone 障害時の受入条件は、journal を引き継いで同じ論理 Zone を再起動し、障害前のアカウントで再認証・入場・自己 Spawn まで成功することとする。旧 Zone が停止したまま別 Zone へ入る経路は今回の対象外とする。

現時点では本番適用を保留する。以下の `f7c73760` の結果に対し、後続のローカル修正候補で、長い Switch 待ちからの再入場、保存済み未完了 claim の完了、旧 journal を引き継いで同じ Zone を一度再起動した後の再入場を個別に確認した。最後のケースでは障害から自己 Spawn まで56.17秒を要した。旧 Zone を再起動できない場合、登録失効だけでは旧配置を閉じられない。これらの個別試験を、確定版での全体往復試験や別 Zone への自動復旧の実績として扱わない。

[rehearse-cpp-release.ps1](./pi/rehearse-cpp-release.ps1) は Windows のローカル Docker Desktop で、確定 SHA、確定 world pack と既存のローカル合成 fixture を使う。既存の Unity クライアントと C# バックエンド・Zone の試験用成果物、ローカル NuGet キャッシュを用意する。ターミナルには本番用の環境設定を読み込まない。

```powershell
pwsh -NoProfile -File deploy/pi/rehearse-cpp-release.ps1 -ExpectedCommit $approvedSha -WorldPack $pack -OutputDirectory $localEvidence
```

`f7c73760` の上記コマンドに含まれるシナリオは、Active 配置と未完了 claim の同時観測を待つ。確定版のリハーサルでは、この2条件を別々の試行で検証した。この入口の実行結果だけでは §8 の合否を判定できない。再試験でも、停止前後の配置と claim、切り替え後の回復完了、同一アカウントの再入場を試行ごとに記録する。

同じ合成キーとデータを3相で使う。既存の E2E プロトコルクライアントで、C# が受注したクエストを C++ で読み、C++ で別のクエストを受注して C# で読む。クライアントへ配信された状態、V6 のクエスト状態、進行 revision を照合する。配布済み Unity クライアントで通常入退場を確認した上で、越境中・越境直後に意図的に切断し、フェーズ証拠、再ログイン、Closed 配置と未完了 claim 0 を照合する。C# Gateway の強制停止は合成 fixture に限り、Active 配置が残る場合と未完了の回復 claim が残る場合を検証する。137、C++ での旧配置と回復 claim の解消、C# に戻した後の再ログインと退役を記録する。確定版の試験で未完了 claim の解消が確認できなかった。配置または claim が残る本番条件では切り替えを中止し、証拠を保全する。必要なタイミングが観測できない試行は不合格。確定ビルドで実行した証拠をレビューしてから本番に進む。

確定版で Switch の書き込みを一時的に止め、越境中にクライアントを強制終了した。書き込みの待機を直ちに解除した試行では両配置が `Closed` になり、同じアカウントで再入場できた。応答待ちが長い試行では、待機解除後も越境元が `Active`、越境先が `Prepared` のまま残った。Switch 応答が不明なケースとして証拠を保全し、既知の制限に記載した `RetirementApplied` 欠落時の再起動手順は使わない。

ゾーンの異常終了試験では、入場中に Zone を SIGKILL し、同じアカウントの Gateway セッション受付と自キャラクターの Spawn まで計る。旧配置の `Closed`、回復完了、クレーム0件も別々に記録する。再起動ありとなしを比較し、なしでは生存する別ゾーンへの入場を試す。`f7c73760` の手元試験では、Zone を再起動して DB の回復完了と配置の閉鎖を観測した後も、同一アカウントが再入場できなかった。この事象の原因を切り分けて再試験し、受入条件が揃うまで本番適用を保留する。


