#!/usr/bin/env bash
# GitHub Actions self-hosted runner を Pi(arm64) にセットアップする（CD 実行用）。
# ラベル "pi" を付与するので、ワークフローの deploy ジョブ(runs-on: [self-hosted, pi]) がここで走る。
#
# 使い方（Pi 上で実行）:
#   ./setup-github-runner.sh <REGISTRATION_TOKEN>
# 登録トークンの取得（gh 認証済みの端末で。短期有効なので直前に取得すること）:
#   gh api -X POST repos/MAIOTAchannel/SeamlessMMO/actions/runners/registration-token --jq .token
set -euo pipefail

REPO_URL="https://github.com/MAIOTAchannel/SeamlessMMO"
TOKEN="${1:?registration token を第1引数で渡してください}"
RUNNER_DIR="$HOME/actions-runner"
LABELS="pi"

mkdir -p "$RUNNER_DIR" && cd "$RUNNER_DIR"
if [ ! -f ./config.sh ]; then
  VER=$(curl -fsSL https://api.github.com/repos/actions/runner/releases/latest | grep -oP '"tag_name": "v\K[^"]+')
  echo "runner v${VER} (linux-arm64) を取得中..."
  curl -fsSL -o runner.tar.gz "https://github.com/actions/runner/releases/download/v${VER}/actions-runner-linux-arm64-${VER}.tar.gz"
  tar xzf runner.tar.gz && rm runner.tar.gz
fi

./config.sh --url "$REPO_URL" --token "$TOKEN" --name "pi-k3s" --labels "$LABELS" --unattended --replace

cat <<'EOF'

== runner 登録完了 ==
常駐サービス化には sudo が必要です。続けて Pi 上で実行してください:
  cd ~/actions-runner
  sudo ./svc.sh install $(whoami)
  sudo ./svc.sh start
  sudo ./svc.sh status
EOF
