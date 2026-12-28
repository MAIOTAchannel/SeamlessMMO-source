# 制御パネル Pod 用イメージ（R2 で作成する新 server.js を前提とする）
# ビルドコンテキストはリポジトリルート（例: docker build -f deploy/k8s-panel/Dockerfile .）
FROM node:22-bookworm-slim

ARG TARGETARCH
ARG KUBECTL_VERSION=v1.32.2

RUN apt-get update \
  && apt-get install -y --no-install-recommends ca-certificates curl openssh-client \
  && rm -rf /var/lib/apt/lists/* \
  && ARCH="${TARGETARCH:-arm64}" \
  && curl -fsSL "https://dl.k8s.io/release/${KUBECTL_VERSION}/bin/linux/${ARCH}/kubectl" -o /usr/local/bin/kubectl \
  && curl -fsSL "https://dl.k8s.io/release/${KUBECTL_VERSION}/bin/linux/${ARCH}/kubectl.sha256" -o /tmp/kubectl.sha256 \
  && echo "$(cat /tmp/kubectl.sha256)  /usr/local/bin/kubectl" | sha256sum -c - \
  && rm -f /tmp/kubectl.sha256 \
  && chmod 0755 /usr/local/bin/kubectl

WORKDIR /app

COPY tools/control-panel/*.js ./
COPY tools/control-panel/public ./public

USER 1000:1000
EXPOSE 8081

CMD ["node", "server.js"]
