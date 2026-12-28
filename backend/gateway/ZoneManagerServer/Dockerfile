# ZoneManagerServer コンテナイメージ
# ビルドコンテキストはリポジトリルート:
#   docker build -t seamless-zonemanager -f backend/gateway/ZoneManagerServer/Dockerfile .
# ビルド段はビルダー（ホスト）アーキで実行する。arm64 などクロスビルド時に SDK を
# QEMU エミュレートすると dotnet がクラッシュするため。発行物はフレームワーク依存の
# 移植可能 IL なので、ランタイム段（ターゲットアーキ）でそのまま動作する。
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# 依存解決をレイヤーキャッシュできるよう、csproj と proto を先にコピーして restore する。
COPY backend/Protos/ backend/Protos/
# ZoneManagerServer.csproj が ../../Shared/PrivateRuntimeControl.cs をリンクしている。
COPY backend/Shared/ backend/Shared/
COPY backend/gateway/ZoneManagerServer/ZoneManagerServer.csproj backend/gateway/ZoneManagerServer/
RUN dotnet restore backend/gateway/ZoneManagerServer/ZoneManagerServer.csproj

COPY backend/gateway/ZoneManagerServer/ backend/gateway/ZoneManagerServer/
RUN dotnet publish backend/gateway/ZoneManagerServer/ZoneManagerServer.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app .

# gRPC-Web（HTTP/1.1）の待ち受けポート（docker-compose / K8s から上書き可能）。
ENV ZONEMANAGER_GRPC_PORT=7060

EXPOSE 7060
USER $APP_UID
ENTRYPOINT ["dotnet", "ZoneManagerServer.dll"]
