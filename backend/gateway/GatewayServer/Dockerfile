# GatewayServer コンテナイメージ
# ビルドコンテキストはリポジトリルートを指定すること:
#   docker build -t seamless-gateway -f backend/gateway/GatewayServer/Dockerfile .
# ビルド段はビルダー（ホスト）アーキで実行する。arm64 などクロスビルド時に SDK を
# QEMU エミュレートすると dotnet がクラッシュするため。発行物はフレームワーク依存の
# 移植可能 IL なので、ランタイム段（ターゲットアーキ）でそのまま動作する。
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# 依存解決をレイヤーキャッシュできるよう、csproj と proto を先にコピーして restore する。
COPY NuGet.Config ./
COPY artifacts/nuget/Seamless.LiteNetLib.Bounded.2.1.4-bounded-event-network.3.nupkg artifacts/nuget/
COPY backend/Protos/ backend/Protos/
COPY backend/Shared/ backend/Shared/
COPY backend/gateway/ProgressDomain/ProgressDomain.csproj backend/gateway/ProgressDomain/
COPY backend/gateway/GatewayServer/GatewayServer.csproj backend/gateway/GatewayServer/
COPY unity/Assets/_Shared/Scripts/Networking/BoundedEventChannelPolicy.cs unity/Assets/_Shared/Scripts/Networking/
COPY unity/Assets/_Shared/Scripts/Networking/ZoneTransferSkillHandoffProtocol.cs unity/Assets/_Shared/Scripts/Networking/
COPY unity/Assets/_Shared/Scripts/Networking/ZoneTransferOrchestrationProtocol.cs unity/Assets/_Shared/Scripts/Networking/
COPY unity/Assets/_Shared/Scripts/Networking/LifecycleRecoveryWireProtocol.cs unity/Assets/_Shared/Scripts/Networking/
COPY unity/Assets/_Shared/Scripts/Networking/ZoneCoordinateFrame.cs unity/Assets/_Shared/Scripts/Networking/
COPY unity/Assets/_Shared/Scripts/Admin/AdminContracts.cs unity/Assets/_Shared/Scripts/Admin/
COPY unity/Assets/_Shared/Scripts/Admin/AdminPackets.cs unity/Assets/_Shared/Scripts/Admin/
COPY unity/Assets/_Shared/Scripts/Packets/MovementPackets.cs unity/Assets/_Shared/Scripts/Packets/
COPY unity/Assets/_Shared/Scripts/Packets/CombatPackets.cs unity/Assets/_Shared/Scripts/Packets/
COPY unity/Assets/_Shared/Scripts/Packets/EntityPackets.cs unity/Assets/_Shared/Scripts/Packets/
COPY unity/Assets/_Shared/Scripts/Packets/StarterTownServicePackets.cs unity/Assets/_Shared/Scripts/Packets/
COPY unity/Assets/_Shared/Scripts/StarterTownGameplayCatalog.cs unity/Assets/_Shared/Scripts/
COPY unity/Assets/_Server/Scripts/Progress/ZoneLifecycleAuthorityRecord.cs unity/Assets/_Server/Scripts/Progress/
RUN dotnet restore backend/gateway/GatewayServer/GatewayServer.csproj

COPY backend/gateway/ProgressDomain/ backend/gateway/ProgressDomain/
COPY backend/gateway/GatewayServer/ backend/gateway/GatewayServer/
RUN dotnet publish backend/gateway/GatewayServer/GatewayServer.csproj -c Release -o /app --no-restore

# KestrelMetricServer(/metrics) が ASP.NET Core 共有フレームワークを要求するため aspnet ベースにする。
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app .

# admin world の既定パスだけを非 root 実行ユーザーへ渡す。image layer 上のデータは Pod 再作成で消えるため、
# 管理ワールドを永続化して使う段階ではこのパスへ永続 volume を mount する。
RUN mkdir -p /var/lib/seamless/admin-worlds \
    && chown "$APP_UID:$APP_UID" /var/lib/seamless/admin-worlds

# ZoneManager の接続先・待ち受け UDP ポート・Prometheus メトリクスポート（K8s から上書き可能）。
# 進行データは remote Progress service だけが保持する。Gateway に DB / SQLite の既定値を置かない。
ENV SEAMLESS_ADMIN_WORLD_STORE=/var/lib/seamless/admin-worlds \
    ZONEMANAGER_ADDRESS=http://zonemanager:7060 \
    GATEWAY_UDP_PORT=9050 \
    GATEWAY_ZONE_UDP_PORT=9051 \
    GATEWAY_METRICS_PORT=9184

# 9050 はクライアント用（公開する）。9051 はゾーンサーバーとの通信専用で、外部へは出さない。
EXPOSE 9050/udp
EXPOSE 9051/udp
EXPOSE 9184/tcp
USER $APP_UID
ENTRYPOINT ["dotnet", "GatewayServer.dll"]
