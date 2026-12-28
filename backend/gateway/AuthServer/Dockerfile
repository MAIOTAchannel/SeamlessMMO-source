# AuthServer コンテナイメージ
# ビルドコンテキストはリポジトリルート:
#   docker build -t seamless-auth -f backend/gateway/AuthServer/Dockerfile .
# ビルド段はビルダー（ホスト）アーキで実行する。arm64 などクロスビルド時に SDK を
# QEMU エミュレートすると dotnet がクラッシュするため。発行物はフレームワーク依存の
# 移植可能 IL なので、ランタイム段（ターゲットアーキ）でそのまま動作する。
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# 依存解決をレイヤーキャッシュできるよう、csproj と proto を先にコピーして restore する。
COPY backend/Protos/ backend/Protos/
COPY backend/Shared/ backend/Shared/
COPY backend/gateway/AuthServer/AuthServer.csproj backend/gateway/AuthServer/
RUN dotnet restore backend/gateway/AuthServer/AuthServer.csproj

COPY backend/gateway/AuthServer/ backend/gateway/AuthServer/
RUN dotnet publish backend/gateway/AuthServer/AuthServer.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app .

# gRPC-Web（HTTP/1.1）の待ち受けポートは AuthServer.cs で 7070 固定。
# SQLite の DB とトークン署名鍵は環境変数で上書きする（実運用では AUTH_TOKEN_SECRET を必ず変更）。
# D7 (docs/home-hosting-h3-azure-relay-plan_20261029.md Section 6): 
# X-Forwarded-For adoption is enabled via AUTH_TRUSTED_PROXY_CIDRS. It is not a secret,
# but is provided by the deployment side (k8s overlay / edge-relay-a3-apply workflow), not here.
ENV AUTH_DB_PATH=/data/auth.db \
    AUTH_TOKEN_SECRET=SomeAuthTokenSecret

# 非 root（$APP_UID）で DB ファイルを作成できるよう、書き込み可能なデータディレクトリを用意する。
RUN mkdir -p /data && chown $APP_UID /data
VOLUME ["/data"]

EXPOSE 7070
USER $APP_UID
ENTRYPOINT ["dotnet", "AuthServer.dll"]
