# Stage6 Remote load adapter 設計

対象は既設のRemote Canonical Gatewayへ接続するMAIN側net10測定器。製品起動、SSH、credentials読取、Docker、障害注入は持たない。8接続30分は初回観測条件であり、SLO・Stage6完了を意味しない。

GatewayControlPackets、Unity Entity/Movement/Combat/AdminWorldSceneBinding、およびClientProgressCommandStateの実ソースをリンクする。ZoneTransferの同型はGatewayControlPacketsに含まれるため二重コンパイルしない。GatewayHost actual UDP試験で使われるSessionHello2→full batch→SessionAccepted→Zone binding ACK→framed owner Spawnの順を再現し、legacy protocolは拒否する。ClientJoin2/Zone ready/commitはGatewayとZone間の専用契約であり、外部クライアントは偽造しない。外部から観測できるaccepted/binding/ownerのみを記録し、placement retirementの内部証明は後段サーバー照合へ残す。

AuthはHTTPS gRPCとOS通常trustを使用。接続先・UDP connection keyは環境変数のみ。試験専用新規アカウントと暗号乱数passwordを実行中メモリに持ち、username/password/token/UserIdを出力しない。再ログインは同じ試験アカウントへLoginし、新SIDのfull snapshot/epoch/revisionを確認する。tokenはサーバーへの送信以外に解析・記録しない。

四Zone ID21–24/name/metrics URI/PID/process start/build hash/boot identityを秘密を含まないmanifestで固定し、受信bindingのbootと照合する。metrics自身にはidentityが無いのでmanifestはStage5検証済み配備証跡との対応が別途必要。プロセスidentityのlive認証をmetrics endpointだけで証明しない。n0、欠測、counter reset、snapshot停止、予期しない切断はbaseline incompleteとして非zero終了。

8 accepted ownersと四Zone各2のactive_playersが成立してから純観測窓を開始する。小さい四角の往復入力をowner初期位置の周りに送り、ownerの最新sequence付きMoveUpdateと位置変化を要求する。任意の境界巡回ではなく限定baselineであり、五隣接辺/採取/敵AI到達/戦闘/死亡/DB断は未実装として残す。送信数だけで性能合格を付けない。

保存を明示指定した場合だけ、現在status Classから0/1を切り替える正規SetCharacterClass commandを用いる。実ソースimmutable stateでepoch/sequence/revision/serialized bytesを凍結し、matching batch + terminalを要求する。Busy/Unavailableはpending保持・deadlineで失敗。成功はRecorded Ok + revision増加 + exact command batchで計上し、DB readback/報酬二重付与の証明とは区別する。再ログイン後class/revisionの一致を要求する。保存頻度はユーザー未合意のため既定0。

各metrics取得はtimeout/1MiB上限、5秒間隔、raw時系列をstream JSONLへ保存。測定器自身のCPU/private/working setも時系列に保存する。遠隔OS RAM/温度/電源/diskおよびPIDごとのCPUは未計測。frame last/lifetime maxと累計ticksは分位に変換しない。最終verdictはobservation complete/incompleteだけ、performance passは生成しない。初期参加、純窓、final pending drain、切断、新SID再ログインを別時間にする。

検証は新ツールのみのbuildと制御されたローカルwire/state/parser fixtureに限定。実四Zone初回focusedと8/30はparentの独立reviewとStage5成立後。
