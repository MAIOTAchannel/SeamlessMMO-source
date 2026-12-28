# Unity ゾーンサーバー（Linux Dedicated Server ビルド）コンテナイメージ
#
# 前提: Unity で Linux Dedicated Server をビルド済みであること。
#   Unity CLI 例:
#     Unity.exe -batchmode -quit -projectPath unity -executeMethod BuildCli.BuildLinuxServer
#   出力: unity/Builds/LinuxServer/<シーン名>/ZoneServer.x86_64
#
# ビルドコンテキストは unity/Builds/LinuxServer を指定する:
#   docker build -t seamless-zoneserver \
#     -f deploy/docker/zoneserver.Dockerfile \
#     --build-arg SCENE=TestScene \
#     unity/Builds/LinuxServer
FROM ubuntu:24.04

RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates \
    && rm -rf /var/lib/apt/lists/*

# イメージに含めるシーン（= ゾーン）のビルド出力フォルダ名。
ARG SCENE=TestScene

WORKDIR /app
COPY --chown=1000:1000 ${SCENE}/ ./
RUN chmod +x /app/ZoneServer.x86_64

# ubuntu:24.04 に既定で存在する非 root ユーザー（uid 1000, ubuntu）で実行する。
USER 1000

# ZoneManager の接続先（docker-compose / K8s から上書き可能）。
# ゾーン名・待ち受けポートは起動引数 -zoneName / -zonePort で指定する。
ENV ZONEMANAGER_ADDRESS=http://zonemanager:7060

EXPOSE 10000/udp
# プロセス内 Prometheus listener（-zonePort + 1000）。PodMonitor がこのポートを引く。
EXPOSE 11000/tcp
ENTRYPOINT ["/app/ZoneServer.x86_64", "-batchmode", "-nographics"]
# -zoneIntId は既定値のままだと複数インスタンスで衝突する（同名ゾーンでも別値にすること）。
# 単体起動の既定として 1 を明示し、Fleet では args で上書きする。
CMD ["-zoneName", "Zone_Default", "-zonePort", "10000", "-zoneIntId", "1"]
