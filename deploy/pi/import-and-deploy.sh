#!/usr/bin/env bash
# Raspberry Pi の k3s 上で実行するデプロイスクリプト。
#   1) 転送済みの arm64 イメージ tar を k3s(containerd) へ取り込む
#   2) auth/gateway 共有トークンの Secret を（無ければ）生成
#   3) backend 3 サーバーのマニフェストを適用
#   4) 監視（Uptime Kuma + kube-prometheus-stack）を導入
#
# 前提: このスクリプトと images/*.tar、リポジトリの deploy/ を Pi 上に置いていること。
#       k3s / kubectl が動作し、helm が入っていること（未導入なら下記 install-helm を実行）。
# 使い方:
#   chmod +x import-and-deploy.sh
#   ./import-and-deploy.sh            # フル（イメージ取込→適用→監視）
#   ./import-and-deploy.sh --no-monitoring
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
IMAGES_DIR="${IMAGES_DIR:-$SCRIPT_DIR/images}"
WITH_MONITORING=1
[[ "${1:-}" == "--no-monitoring" ]] && WITH_MONITORING=0

echo "==> 1) イメージを k3s(containerd) へ取り込み（namespace: k8s.io）"
for tar in "$IMAGES_DIR"/seamless-*-arm64.tar; do
  echo "    import $tar"
  sudo k3s ctr images import "$tar"
done
sudo k3s ctr images ls | grep -E 'seamless-(auth|gateway|zonemanager)' || true

echo "==> 2) Secret を用意（既存なら維持）"
if ! kubectl get secret auth-secret >/dev/null 2>&1; then
  SECRET_VALUE="$(head -c 32 /dev/urandom | od -An -tx1 | tr -d ' \n')"
  kubectl create secret generic auth-secret --from-literal=AUTH_TOKEN_SECRET="$SECRET_VALUE"
  echo "    auth-secret を新規生成した（ランダム32バイト）"
else
  echo "    既存の auth-secret を使用"
fi

# gateway.yaml と fleet-zoneserver.yaml が参照する Secret。
# これが無いと Gateway Pod は CreateContainerConfigError で起動できず、
# 下の rollout status がタイムアウトするまで原因が分からない。
# 以前このスクリプトは auth-secret しか作らず、新規クラスタでは必ず失敗していた。
if ! kubectl get secret gateway-secret >/dev/null 2>&1; then
  GATEWAY_SERVER_SECRET="$(head -c 32 /dev/urandom | od -An -tx1 | tr -d ' \n')"
  GATEWAY_CONNECTION_KEY="$(head -c 16 /dev/urandom | od -An -tx1 | tr -d ' \n')"
  kubectl create secret generic gateway-secret \
    --from-literal=GATEWAY_SERVER_SECRET="$GATEWAY_SERVER_SECRET" \
    --from-literal=GATEWAY_CONNECTION_KEY="$GATEWAY_CONNECTION_KEY"
  unset GATEWAY_SERVER_SECRET GATEWAY_CONNECTION_KEY
  echo "    gateway-secret を新規生成した（ランダム）"
  echo "    ※ GATEWAY_CONNECTION_KEY はクライアントのビルドにも同じ値が要る。"
  echo "       これはプロトコル定数であって秘密ではない（認証は auth token が行う）。"
  echo "       利用者に入力させる値ではなく、クライアントのビルド設定へ埋めること。"
  echo "       値の取り出し: kubectl get secret gateway-secret -o jsonpath='{.data.GATEWAY_CONNECTION_KEY}' | base64 -d"
  echo "       詳細は deploy/k8s/secrets.example.yaml。"
else
  echo "    既存の gateway-secret を使用"
fi

echo "==> 3) backend マニフェストを適用"
# 適用前に Secret の存在を確かめる。無いまま apply すると Pod が起動せず、
# rollout status のタイムアウト（120秒）まで待たされたうえ原因も表示されない。
for required_secret in auth-secret gateway-secret; do
  if ! kubectl get secret "$required_secret" >/dev/null 2>&1; then
    echo "[ERROR] Secret $required_secret がありません。作成手順は deploy/k8s/secrets.example.yaml。" >&2
    exit 1
  fi
done

kubectl apply -f "$REPO_ROOT/deploy/k8s/zonemanager.yaml"
kubectl apply -f "$REPO_ROOT/deploy/k8s/auth.yaml"
kubectl apply -f "$REPO_ROOT/deploy/k8s/gateway.yaml"

# 通信境界と DB の定期バックアップ。CD（.github/workflows/backend-cicd.yml）では適用しているのに
# こちらから漏れていたため、手動構築した環境だけ両方とも無い状態になっていた。
kubectl apply -f "$REPO_ROOT/deploy/k8s/networkpolicies.yaml"
kubectl apply -f "$REPO_ROOT/deploy/k8s/backup-cronjob.yaml"

kubectl rollout status deploy/zonemanager --timeout=120s
kubectl rollout status deploy/auth        --timeout=120s
kubectl rollout status deploy/gateway     --timeout=120s

if [[ "$WITH_MONITORING" == "1" ]]; then
  echo "==> 4a) Uptime Kuma（アプリ死活）"
  kubectl apply -f "$REPO_ROOT/deploy/k8s/monitoring/uptime-kuma.yaml"

  echo "==> 4b) kube-prometheus-stack（Prometheus + Grafana / リソース監視）"
  if ! command -v helm >/dev/null 2>&1; then
    echo "    helm が無い。'curl -fsSL https://raw.githubusercontent.com/helm/helm/main/scripts/get-helm-3 | bash' で導入してから再実行してください。" >&2
    exit 1
  fi
  helm repo add prometheus-community https://prometheus-community.github.io/helm-charts >/dev/null 2>&1 || true
  helm repo update >/dev/null
  # Pi 向けに軽量化（Alertmanager 停止・保持期間短縮・Grafana を NodePort 公開・k3s kubelet TLS 許容・リソース最適化）。
  helm upgrade --install kube-prom prometheus-community/kube-prometheus-stack \
    --namespace monitoring --create-namespace \
    --set alertmanager.enabled=false \
    --set prometheus.prometheusSpec.retention=3d \
    --set prometheus.prometheusSpec.resources.requests.memory=256Mi \
    --set prometheus.prometheusSpec.ruleSelectorNilUsesHelmValues=false \
    --set prometheus.prometheusSpec.serviceMonitorSelectorNilUsesHelmValues=false \
    --set prometheus.prometheusSpec.podMonitorSelectorNilUsesHelmValues=false \
    --set kubelet.serviceMonitor.cAdvisor=true \
    --set kubelet.serviceMonitor.insecureSkipVerify=true \
    --set grafana.service.type=NodePort \
    --set grafana.service.nodePort=30030 \
    --set grafana.defaultDashboardsTimezone=browser \
    --wait --timeout 10m
    # 注: Grafana は NodePort 30030 で公開する。LoadBalancer(80) は k3s 同梱の traefik が
    #     host port 80 を専有しており衝突して <pending> になるため、固定 NodePort を使う。

  echo "==> 4c) ServiceMonitor / PodMonitor / アラートルール / Grafana ダッシュボード"
  kubectl apply -f "$REPO_ROOT/deploy/k8s/servicemonitors.yaml"
  kubectl apply -f "$REPO_ROOT/deploy/k8s/monitoring/prometheus-rules.yaml"
  kubectl apply -f "$REPO_ROOT/deploy/k8s/monitoring/grafana-dashboard.yaml"
fi

echo
echo "==== 完了。アクセス先（Node IP は 'kubectl get nodes -o wide' で確認）===="
kubectl get svc -A | grep -E 'auth|gateway|zonemanager|uptime-kuma|grafana' || true
cat <<'EOF'

- クライアント: AuthServer=<NodeIP>:7070（ログイン） / Gateway=<NodeIP>:9050/UDP（接続）
- Uptime Kuma : http://<NodeIP>:3001  （初回に管理者作成 → 下記モニターを登録）
    Auth        HTTP  http://auth.default.svc.cluster.local:7070/api/auth/stats
    ZoneManager HTTP  http://zonemanager.default.svc.cluster.local:7060/api/zones
- Grafana     : http://<NodeIP>:30030  （admin パスワードは下記コマンドで取得）
    kubectl -n monitoring get secret kube-prom-grafana -o jsonpath='{.data.admin-password}' | base64 -d; echo
EOF
