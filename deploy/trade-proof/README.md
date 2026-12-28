# 取引実証の起動

この構成は就職作品用の独立した取引実証です。2 Gateway → 1 Progress Server → 1 PostgreSQL の経路で、別 Gateway に接続した2人が通貨とアイテムを交換します。通常の Zone・戦闘・経験値・旧インベントリ保存はこのモードで動かしません。通常モードへの取引統合や3万同時接続の達成を意味しません。

設計: [取引契約](../../docs/trade-contract_20260910.md)、[容量設計](../../docs/persistence-capacity-design_20260910.md)。実装・検証の記録は [実装報告](../../docs/trade-proof-implementation_20260910.md) を参照してください。

## 自動試験

前提は .NET SDK 10 と起動済み Docker Desktop（Linux containers）です。リポジトリルートで実行します。

```powershell
dotnet test backend/gateway/ProgressServer.Tests/ProgressServer.Tests.csproj -c Release
dotnet test backend/gateway/E2ETests/E2ETests.csproj -c Release --filter FullyQualifiedName~TradeProofE2ETests
dotnet test backend/gateway/GatewayServer.Tests/GatewayServer.Tests.csproj -c Release
```

PostgreSQL は Testcontainers が試験ごとに用意します。既存のゲーム用DBへ接続せず、試験終了時に試験用コンテナを片付けます。

## Unity の操作実証

1. 専用 worktree の `unity` を Unity 6000.3.16f1 で開き、既存の `BuildCli.BuildClient` またはビルド画面から Windows クライアント（MmoClient.exe）をビルドします。通常のクライアントシーンを使用します。
2. PowerShell 7 で次を実行します。クライアント2個、Auth、Progress、Gateway2個と一時PostgreSQLを起動します。

```powershell
pwsh -File deploy/trade-proof/Start-TradeProof.ps1 -ClientExecutable 'C:\path\to\Client.exe'
```

3. 2つの画面で別々のアカウントを新規登録してログインします。F8で取引画面を開きます。初回登録時のみ各人に100 Gold・`potion_small` 5個を付与します。再接続では再付与しません。
4. Aの画面で相手Bの **User ID** を入力して「空取引を作成」を押します。表示名ではなくF8画面の認証済みIDを使用します。作成時は空の提示です。
5. Aは本人資産の Stack ID と数量2を提示入力へ入れ「提示を更新」。BはGold 30を入れて「提示を更新」。双方の正本提示を確認して各自「承諾」を押します。提示変更後は両者の承諾がリセットされます。
6. Completed後の正本はAが130 Gold・3個、Bが70 Gold・7個です。双方合計は200 Gold・10個のままです。未確定や通信障害時に成功表示や資産の先行加算はしません。

通信切断やセッション失効時はF8画面の「本人として再接続して結果を復元」を使います。tokenも失効している場合は本人のログイン名とパスワードを入力し「本人として再認証」を押します。未解決の操作キーは保持して結果照会し、別アカウントへは再送しません。パスワード入力欄は送信後に消去します。

スクリプトのEnterで今回起動したプロセスを停止し、一時PostgreSQLとそのデータを削除します。実証用データは毎回新規で、既存DBは利用しません。Authの一時DBはOSのtemp配下に残ります。ポート競合時は `-PostgresPort` / `-ProgressPort` / `-AuthPort` / `-GatewayPortA` / `-GatewayPortB` を指定してください。`-SmokeTest` はクライアントを付けずに起動・終了確認を行います。

## 個別起動の設定

再起動を手動観察する場合は以下の環境変数をそれぞれのプロセスへ与えます。秘密値は自分の環境で生成し、リポジトリへ保存しません。

| プロセス | 必須設定 |
|---|---|
| ProgressServer | `PROGRESS_POSTGRES_CONNECTION_STRING`、`PROGRESS_SERVICE_SECRET`、`ASPNETCORE_URLS=http://127.0.0.1:7080` |
| Gateway A / B | `PROGRESS_SERVICE_ADDRESS=http://127.0.0.1:7080`、`PROGRESS_SERVICE_SECRET`、`GATEWAY_UDP_PORT=9050` / `9060`、`AUTH_TOKEN_SECRET`、`GATEWAY_SERVER_SECRET`、`GATEWAY_CONNECTION_KEY`、`GATEWAY_ENVIRONMENT=Development` |
| AuthServer | `AUTH_TOKEN_SECRET`（Gatewayと同じ）、`AUTH_PORT=7070`、専用`AUTH_DB_PATH`、`AUTH_ENVIRONMENT=Development` |
| Unity | `-tradeProof -gateway 127.0.0.1:9050 -authServer http://127.0.0.1:7070` と環境変数`GATEWAY_CONNECTION_KEY`。Bは9060。Editorでは`SEAMLESS_TRADE_PROOF=1`でも有効化可能 |

Gatewayはこの設定で旧保存ワーカーを初期化せず、Progressへ本人IDとサーバー発行sessionEpochを渡します。サービスのHTTP接続先はloopbackのみ許容し、別ホストにはHTTPSが必要です。共有secretによるAPIはクライアントへ公開せず、クライアントはGateway経由で操作します。

Progressは専用`trade_proof`スキーマを作成します。旧ゲーム保存からの移行ツールは含みません。既存データをこの実証へ流用せず、専用DBで実行してください。1つのProgress再起動時に起動世代を更新するため、同じDBへ複数Progressを常時稼働させる構成ではありません。
## 実Unityクライアントの自動実証

`BuildCli.BuildClient` でビルドしたクライアントを指定すると、使い捨ての2アカウントを登録し、異なるGateway経由でAのポーション2個とBの30 Goldを交換できます。

```powershell
./deploy/trade-proof/Start-TradeProof.ps1 -ClientExecutable ./unity/Builds/Client/MmoClient.exe -AutomatedDemo
```

両クライアントがProgressの応答を受け、Aが130 Gold・3個、Bが70 Gold・7個となった場合だけ、各プロセスが`PASS`を記録します。認証後に正本の取引・資産画面を自動表示します。結果とPlayerログは起動時に示す一時ディレクトリに残ります。Enterで終了し、DBは破棄されます。`-SmokeTest`も付けると、検証後に自動終了します。

自動操作は`-tradeProof`と`-tradeProofDemo`を明示したプロセスに限ります。パスワードはプロセス内で生成して通常のAuth登録APIへ渡します。パスワード・tokenをコマンドラインや結果ファイルへ保存しません。生成したユーザー名とUser IDはログに残り、相手の識別用にUser IDだけを一時ファイルで共有します。このデモは実際のUnityネットワーク経路を検証しますが、利用者の手操作や通常ゲームの保存移管を検証するものではありません。
