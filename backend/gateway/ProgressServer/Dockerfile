# ProgressServer コンテナイメージ。ビルドコンテキストはリポジトリルート。
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY NuGet.Config ./
COPY artifacts/nuget/Seamless.LiteNetLib.Bounded.2.1.4-bounded-event-network.3.nupkg artifacts/nuget/
COPY backend/Shared/ backend/Shared/
COPY backend/gateway/ProgressDomain/ProgressDomain.csproj backend/gateway/ProgressDomain/
COPY backend/gateway/ProgressServer/ProgressServer.csproj backend/gateway/ProgressServer/
COPY unity/Assets/_Shared/Scripts/Networking/ZoneTransferSkillHandoffProtocol.cs unity/Assets/_Shared/Scripts/Networking/
COPY unity/Assets/_Shared/Scripts/Networking/ZoneTransferOrchestrationProtocol.cs unity/Assets/_Shared/Scripts/Networking/
COPY unity/Assets/_Shared/Scripts/StarterTownGameplayCatalog.cs unity/Assets/_Shared/Scripts/
COPY unity/Assets/_Server/Scripts/Progress/ZoneLifecycleAuthorityRecord.cs unity/Assets/_Server/Scripts/Progress/
RUN dotnet restore backend/gateway/ProgressServer/ProgressServer.csproj

COPY backend/gateway/ProgressDomain/ backend/gateway/ProgressDomain/
COPY backend/gateway/ProgressServer/ backend/gateway/ProgressServer/
# ProgressDomain が Gateway の共有 catalog / snapshot source を link compile するため、build stage
# だけに Gateway source を置く。runtime image には /app の publish 出力しか渡さない。
COPY backend/gateway/GatewayServer/ backend/gateway/GatewayServer/
RUN dotnet publish backend/gateway/ProgressServer/ProgressServer.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app .

# TLS は deployment が read-only で渡す外部証明書を使う。証明書や接続文字列を image に含めない。
EXPOSE 7080/tcp 9185/tcp
USER $APP_UID
ENTRYPOINT ["dotnet", "ProgressServer.dll"]
