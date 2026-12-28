# Stage6 Remote Canonical external observation

受信失敗時の `PacketFailure` は最初の一件だけを記録する。outer datagram / inner frame、channel、parser位置・残byte数、既存の受信登録に一致するpacket名、または未知8byte prefixのSHA256、固定reason/exception分類だけを含む。raw prefix、body、例外message、資格情報は記録しない。型登録・wire検証・失敗時の拒否は維持し、この診断はpacketが正常である証明には使わない。

Discoveryは通常Zoneの `AdventureOperationPermitPacket` 無効化通知を受ける。Accepted/ACK後だけ、IsAdventureMode=false・permit空・epoch/expiry0・AcceptedのSID/ZoneId/TransferGeneration完全一致を要求する。managerは小文字の正準D/N形式だけを受け、非ゼロGUID値で親native identity manifestのZoneManagerIdと完全一致させる。Accepted managerが非空ならそれとも同じGUID値で一致させる。現Gatewayのremote Acceptedはmanagerを省略するため、その空値だけmanifestで補う。通知のmanager空値・不一致、冒険有効化、未知packetを許容しない。HP/座標/owner/scene/cleanupの受入条件は同じ。

既設GatewayへMAINから8試験クライアントを接続する.NET10ツール。自己所有のbackend/SQLite/proxy Zoneを起動しない。Stage5正常終了・TLS・配備hash・四Zone manifestと独立レビューが成立した後に、親担当が実接続を実行する。8接続30分は合意済み初回条件、性能上限や正式SLOではない。

## 利用API

以下の**プロセス環境変数**を親担当が注入する。秘密値をコマンドライン、チャット、log、manifestへ書かない。

| 変数 | 値 |
|---|---|
| STAGE6_AUTH_URL | 証明書がMAINのOSで信頼されるHTTPS Auth gRPC origin |
| STAGE6_AUTH_TRANSPORT | `grpc-web` は正規 Auth の HTTP/1.1 gRPC-Web。`native` または未設定は従来 HTTP/2 gRPC |
| STAGE6_GATEWAY_HOST | 正規GatewayのIPまたはDNS名 |
| STAGE6_GATEWAY_PORT | 正規Gateway UDP port |
| STAGE6_CONNECTION_KEY | Gateway connection key、stdoutへ出さない |

GrpcChannelは通常のOS証明書検証を使用し、trust bypassを持たない。正規 Auth が HTTP/1.1 + gRPC-Web の配備では `STAGE6_AUTH_TRANSPORT=grpc-web` を明示する。binary GrpcWebHandler を HTTP/1.1 exact で使い、native への自動 fallback はしない。従来 HTTP/2 endpoint は `native` または未設定（空値も同じ）を使用する。値は大小文字を区別し、未知値・空白付き値を固定 `InvalidAuthTransport` で拒否する。Botは専用新規usernameと各自の暗号乱数passwordをメモリで生成し、Register/Loginする。username/password/token/UserIdを保存しない。再ログインは同じアカウントへ新Loginし、新SIDと新binding、同revision/classのfull snapshotとowner生成を確認する。試験アカウントは隔離DBに残り、このツールは削除・既存ユーザー変更・DB初期化を行わない。

秘密を含まないmanifestは4entriesのJSON array。[manifest.schema.json](manifest.schema.json)参照。必須fieldはId、Name、MetricsUri、ProcessId、ProcessStartUtc、BuildSha256、BootLifecycleId、ZoneManagerId、RuntimeGeneration。mappingは21 StarterTown / 22 StarterTownWest / 23 StarterTownEast / 24 StarterTownSouth。metrics URIは相異なる/metricsで、credentials/queryを許さない。PID/ZoneManager GUID/bootも相異なる実配備値を指定する。

manifestはStage5のowned PID/process start/hash/Gateway registration証跡から親担当が作る。外部clientが直接照合できるのはZone ID・boot bindingで、PID/build/generationはmanifest由来の証跡。metrics自体にidentityはなく、endpoint到達だけでlive process identityを認証したと扱わない。

```powershell
dotnet build tools/startertown-stage6/remote-load/RemoteLoad.csproj -c Release
dotnet tools/startertown-stage6/remote-load/bin/Release/net10.0/StarterTown.RemoteLoad.dll --self-test
dotnet tools/startertown-stage6/remote-load/bin/Release/net10.0/StarterTown.RemoteLoad.dll --wire-fixture
```

親担当による実行候補（この準備作業では実行していない）:

```powershell
dotnet tools/startertown-stage6/remote-load/bin/Release/net10.0/StarterTown.RemoteLoad.dll --run --manifest <verified-nonsecret-manifest.json> --duration-seconds 1800 --input-hz 10 --save-every-seconds 0 --output <new-output-directory>
```

保存頻度は未合意なので既定0。正規保存focused検証には`--save-every-seconds 2`等を明示し、観測秒数より短くする。通常負荷で採用する頻度は測定前に親担当が固定する。対応操作は有効な現在classから0/1へのSetCharacterClassだけ。採取・戦闘負荷とは異なる。`--duration-seconds`は5–1800、input Hzは1–30。5秒窓は5秒metrics周期との位相次第で窓内sample不足となり非zero終了するため、focused attachには15秒以上を使用する。

## 成立条件と出力

8人のv2 accepted＋完全state batch＋current boot binding ACK＋framed owner、および四Zoneのactive_players各2を確認した後でのみ純観測窓を開始する。初期Auth、参加、純窓、final command drain、切断、全Zone active_players0、新Login、新SID full snapshot/owner、各Zone再度2人、最終切断と全Zone0を別phaseで記録する。

全員をspawn周辺2mの四角へ3秒ごとに誘導する。Unreliable MoveInputとReliableOrdered interest（50m/30players）を製品source packetで送る。owner MoveUpdateのsequence進行・位置変化・snapshot継続を要求し、送信数だけでは成立にしない。snapshot間隔のmean/max/countは到着間隔でありinput RTT・全Unity frame分位ではない。15秒snapshot無応答、3秒metrics HTTP timeout、12秒metrics観測gap、参加60秒、final pending drain25秒はツールの停止境界であり正式性能SLOではない。

SetClassは製品ClientProgressCommandStateでexact bytes/epoch/sequence/expected revisionを一件だけ凍結する。matching status batch、Recorded Ok、revision進行を受けた保存terminalだけをcompletedと記録する。Busy/Unavailable等はpendingを保持し、記録結果へ勝手に変換しない。最終drain後も未確定ならexit1。terminal elapsedはclient送信からdurable terminal受信までの時間で、Npgsql SQL時間・DB readbackの証明ではない。

`samples.jsonl`に四metrics raw・取得時刻/開始時刻・elapsed・窓内かどうか、Bot counters、MAIN generator CPU core equivalent/private/working set/managed heapをstream保存する。metrics responseは1MiB、queueは8samples、body packet countは各4096、terminal/hint historyは各account4096に制限する。collectorは5秒周期、HTTP取得時間はこの周期に加わる。全metrics counterの減少・消滅をrecordし、restartをzero成功へ変換しない。

`report.json`に全phase時間、四manifest、sample/reset件数、各account結果、terminalのexact key/revision/結果/elapsedを残す。報告はobservation_complete/incompleteで、PerformancePassClaimed=falseとStage6Complete=falseを常に明記する。exit0はこの限定baselineの観測完了だけ、exit1は未成立、exit2は無効設定・未対応引数。既存output directoryは拒否する。Ctrl+Cはcancelしてreportへ記録し、所有するBot socketだけを閉じる。

製品NetworkEntityManagerは退役entity番号を再利用する。再ログインで数値IDが同じでも、新SID・新binding・先行active_players0・full snapshotで新接続として識別する。ID差は観測値だけとして保存する。active_players0は旧placementの内部retirement receiptやstale packet拒否の証明ではない。

## 未測定scope

Stage6全受入れは未完了。五隣接辺routeとexact source retirement、採取/戦闘/AI対象到達/死亡/報酬、DB断と同key replay・永続DB読戻し、遠隔OS/各PID資源/温度/電源/ディスク、Unity描画/補間/device性能、正式SLOは残る。変化したbinding/owner、未対応packet、欠測、tick停止、n0、拒否、pending残留は成功へ読み替えない。

controlled fixtureはloopback UDPとHTTP、偽Auth interfaceだけでwire/state/collectorを確認する。normal8人＋保存＋新SID/new binding＋合法entity番号再利用の成功、legacy拒否、HTTP欠測、header受信後のbody timeout、counter reset、移動未到達、Unavailable pending残留の7ケースを検証する。製品Gateway/実Unity/.NET backend/TLS/Authの試験ではない。実サーバー接続を行う前に親担当が全差分を独立レビューする。

## 退役待ち比較（v6）

通常`--run`とDiscoveryは拒否を失敗にする。各accountの`AdmissionRejections`は正規にdeserializeできたReasonだけをordinal完全一致で`SessionRetiring`/`OtherRejected`へ分類し、件数・固定phase・初回/最終のmonotonic elapsedを保存する。自由Reason、token、auth SID、Hello本文は出力しない。SessionRejectedだけchecked fresh-object deserializeを使い、壊れた再利用packetから前回Reasonを持ち越さない。

値なしの`--closure-focused`は**30秒/save0/input10**の明示比較だけに使用する。fresh再ログインの最初のAccepted/ownerより前で、exact`SessionRetiring`だけ1秒間隔で最大60秒待つ。元fresh token（内部auth SIDを含むopaque値）/user/target manifest/peer reference/接続attempt/Hello bytesを固定し、Loginを繰り返さない。Runnerの既存60秒deadlineを変更・再設定せず、Connectからの上限も超えない。別reason、malformed、peer切断、identity変更、期限、矛盾するAcceptedは失敗。new binding/owner/snapshot/revision/class/四Zone0の判定は従来どおり。これはtool比較用で、通常Unityの再送仕様やSLOではない。SetClass/Gatherのretry方針は変更していない。

`--retirement-hello-fixture`はloopbackでphysical player0を先行、terminal境界を制御して同Helloを拒否→再送→Acceptedへ進めるadapter試験。製品Applied/PG/Unityの証明ではない。実Gatewayの同peer/fresh auth Register block→exactApplied/local終端→同Hello admissionの既存直接ケースはvalidationで別に束縛する。短い比較が通っても、保存済み30分runの全体失敗や未観測の旧Gatewayメモリ状態を成功・原因確定へ換算しない。
