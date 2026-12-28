# Seamless BOT client

Windows / .NET 10。ローカルの C# Gateway と Unity ゾーンサーバーで入場、移動、戦闘、越境、再接続を試験しています。越境中の切断ではサーバーに配置が残る事例があり、停止後に待機する対策を入れています。C++ サーバーへの接続は未検証です。

```
dotnet build tools/bot-client -c Release
dotnet run --project tools/bot-client -c Release -- list-scenarios
dotnet run --project tools/bot-client -c Release -- self-test
dotnet run --project tools/bot-client -c Release -- run --scenario scatter --bots 4 --duration 60
```

プリセットは `scatter`, `commute`, `fight-with-me`, `town-mix`, `churn`。行動は `idle`, `wander`, `commute`, `follow`, `fight`, `hunt`, `churn`。実行中は `status`, `set <group> <behavior> [key=value ...]`, `add <group> <n>`, `remove <group> <n>`, `quit` を入力します。Ctrl+C でも終了できます。

シナリオ JSON の例:

```json
{"groups":[
  {"name":"walkers","count":4,"behavior":"wander","params":{"radius":15,"stayInZone":true},"zone":21,"rampPerSecond":1},
  {"name":"west","count":2,"behavior":"commute","params":{"ax":-240,"az":0,"bx":-270,"bz":0},"zone":21,"rampPerSecond":1}
]}
```

`--scenario` は上記の名前または JSON のパス。`--bots` は全グループに均等配分した合計人数、`--duration` は秒。稼働中と退役処理中の合計上限は既定 50 で、増やす場合は `--max-bots` を指定します。新規登録の試行数も一回の実行につき同じ上限です。`--output` 指定時のみ終了時に `result.json` を出力します。終了処理を始める時点で未入場の BOT がいれば終了コードは 1 になり、結果 JSON に人数と理由が入ります。remove 済み、予定された churn の周回中（切断の準備から、再ログインして入場し直すまで）、期限内のゾーン遷移は除きます。churn の周回中でも、認証・接続・期限のどれかに失敗した BOT は除外されず、未入場として数えます。churn の周回数は、再入場が完了した時点で 1 周と数えます。途中の失敗から入場状態に回復していれば、終了コードはその失敗だけでは 1 になりません。

`--profile local` または省略時は Auth `http://localhost:7070`、native gRPC、Gateway `localhost:9050`。JSON ファイルを `--profile` に指定すると、`authUrl`, `authTransport` (`native` または `grpc-web`), `gatewayHost`, `gatewayPort`, `maxReconnectAttempts` を変更できます。非ループバック宛は `--allow-remote` がないと拒否します。接続キーは環境変数 `BOT_CONNECTION_KEY` を使用し、未設定時は両宛先がローカルの場合だけ開発用の既定値を使います。

ローカル一式の READY はゾーンの登録を示します。ゾーンのシーン読み込みが済むまで待ってから BOT を起動してください（検証環境では READY 後 20 秒程度）。

アカウントは接続先ごとの `%LOCALAPPDATA%/SeamlessBotClient/<接続先ハッシュ>/accounts.json` に保存し、パスワードは Windows DPAPI で保護します。同じ保存先を複数プロセスで同時に使わないでください。登録応答が失われた場合は別のユーザー名を生成して再登録します。Register または Login のそれぞれの連続失敗が 3 回になると停止します。Register 成功では Login の失敗数を消しません。検証時は `BOT_ACCOUNT_ROOT` にリポジトリ外の絶対パスを指定できます。`maxReconnectAttempts` は連続失敗の再接続上限で、入場が完了するとリセットされます。

リーダー名はスポーン情報から分からないため、最寄りの同一プロセスの BOT 以外のプレイヤーを選びます。`fight` は選んだリーダーが見える間は固定し、見失うと選び直します。リーダーがいない場合は待機し、`params` に `"solo":true` を指定した場合だけ単独で戦います。`fight-with-me` の既定値は `solo=false` です。遷移前の BOT の entity ID も 10 秒間 BOT として扱います。この間に同じ ID が他のプレイヤーに再利用された場合、そのプレイヤーをリーダーに選べません。移動は簡易的な障害物回避のみで、越境地点に到達できない場合があります。未知パケットは件数を数えてハッシュごとに初回だけ診断し、そのデータグラムまたはゾーンフレームの残りを捨てます。攻撃・回避以外のスキルや採取は未対応です。遷移時間は移動目標を選んでから binding が切り替わるまでの時間です。意図的な切断前には移動停止を一定時間送ります。強制終了時は正常な退役を保証できません。

拒否理由は既知の種類ごとに集計し、それ以外は `Other` にまとめます。

`self-test` はネットワークを使わず行動、構成、安全策、パケットと入場状態の一部を検査します。サーバーとの互換性、移動、退役の成功を保証するものではありません。
