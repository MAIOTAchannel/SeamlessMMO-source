# StarterTown 第5段階 — ノートPCの常駐準備

2026-10-02更新。第4段階は独立レビューで受入済み。ノートPCへ配備し、ログイン前のOS再起動復旧を実機確認した。第5段階全体と本番稼働の受入は、ゲーム保存・隔離復元・切戻し等の残件があるため未完了。以下の日時付き記録は、その時点の状態を保存した履歴。

## 対象と配置

ユーザー申告の稼働候補は Windows 11、Ryzen 7 4700U、RAM 16GB、SSD 512GB、現在の空き381GB。既存成果物はWindows x64専用であり、ノート上の実環境と依存ランタイムを先に確認する。MAINで取得した環境情報をノートの情報として扱わない。

基本案はノートに4台のDedicated ZoneServer、Gateway、Auth、ZoneManager、Progressと永続DB・Redisを置き、MAINをクライアントに使う。ノートにUnity Editor、Library、描画クライアントを常駐させる構成は要求しない。DB・Redisの実際の配置は、導入済み機能を確認して決定する。

固定対象は `outputs/town4-resume14` と対応するbackend/catalog。承認済みUnity成果物1870ファイルの実サイズは3,108,482,560 bytes（約2.895GiB）。これはClientを含む現在版一式だけのサイズであり、backend、DB、WAL、ログ、バックアップ、切戻し版、VM用領域を含まない。空き381GBだけから保存期間や同時接続性能を保証しない。

## 実施順序と受入条件

| 順序 | 作業 | 完了条件 |
|---|---|---|
| 5a 実機確認 | ノートの操作経路、x64、メモリ余裕、保存先、.NET 10/ASP.NET Core 10、既存DB・Redis機能、LAN・電源条件を記録 | ノートで採取したinventoryを識別できる。未導入と未確認を区別する |
| 5b 固定配備 | hash付きbundle、4Zone ID21–24、設定・catalog、保存先、秘密、TLSを固定 | ソースと成果物の対応が一致。サービス間とクライアントのTLS検証が成立。秘密はrepoやログへ出ない |
| 5c 常駐・監視 | 合意したOS起動方式、依存順序、重複起動防止、正常停止、監視、ログ保持を接続 | 4Zone登録と通常接続が確認でき、異常・未計測を成功やゼロとして扱わない |
| 5d 保存・復旧 | 永続DB/Redis/Auth/outbox、正常再起動、ホスト再起動、バックアップの隔離復元、版の切戻しを確認 | 同じ保存先・秘密で復旧。進行・現在所有権が整合し、重複報酬なし。バックアップを現行進行へ無条件上書きしない |
| 5e 独立レビュー | 実ホスト証拠、設定、容量、監視、復旧・切戻し記録を照合 | 常駐準備の受入条件を満たすときだけ第5段階完了とする |

登録Zone上限Zは4台との整合が必要。placement上限AはGatewayと全Zoneを一致させ、現在Gateway peer上限Pは再接続の重複も含める。既存panel/k8sの上限や、第4段階のA4/P4/Z4は性能測定結果ではない。A・P・outboxの上限を理由付きで設定し、実機メモリを測ってから採用する。

RAM16GBではOS・DB基盤を含めた起動時と通常接続時のworking set、private bytes、残メモリを記録する。長時間の温度・持続性能・合意人数での負荷保証は第6段階。一般公開切替は第7段階であり、この準備から公開許可を推定しない。

## 既存構成の注意点

既存の開発パネルやE2Eスクリプトを常駐構成として直接使わない。起動ごとの秘密再生成、既存PostgreSQL volumeとrole passwordの不整合、使い捨てRedis、試験専用フラグ・大量trace・cleanupによる削除があるため、常駐用に必要な部分だけを分離する。既存ComposeのLinux TestSceneは、承認済み4台のWindows ZoneServerの配備を代替しない。

Authのproxy TLS宣言は、実際のTLS終端を用意して検証してから設定する。証明書検証の無効化で接続成功にしない。DB接続文字列はProgressに限定し、秘密・証明書・DB・四Zone outboxは成果物と別の永続領域に置く。

制御パネルはローカルプロセスのWindowsサービス・タスク自動起動を検出しないため、OS復旧は実際の再起動証跡で確認する。既存panel管理コンテナとCompose管理を混同しない。

## 現在の成果物と未完了

- `tools/startertown-stage5/Get-NotebookReadiness.ps1`: ローカル固定ディスク、OS・CPU・RAM、導入済みランタイム、CLI存在を読む。設定変更、インストール、秘密読取、Docker daemon・リモート接続を行わない。
- `outputs/startertown-zone-stage5-20261001/MAIN-readonly-inventory.json`: MAIN上でPowerShell 7の動作を確認した記録。ノート実機の検証ではない。
- MAINのWindows PowerShell 5.1ではファイル実行がexecution policyで拒否され、スクリプト本体は未実行。ポリシーは変更していない。ノートでは利用可能なPowerShellと既存の実行方針を確認する。
- `outputs/startertown-zone-stage5-20261001/notebook-runtime-gap-review.md/json`: 既存機能と常駐配備の不足のソース根拠付き調査。

## SSH接続後の更新

ユーザーによるOpenSSH起動、MAIN限定の受信許可、ノートのホスト鍵指紋一致確認、MAIN専用公開鍵登録を経て、MAINから鍵認証でNOTE-SERVERへ接続成功。秘密鍵・パスワードはノートやrepoへ複製していない。

`NOTE-SERVER-file-inventory.json`は承認済みreadiness scriptをSCPし、実機上でSHA256一致を確認して採取した有効な記録。Windows 11 Home x64/build26200、4700U/8core、RAM16GiB（利用可能約8.02GiB）、SSD空き380.81GiB、.NET/ASP.NET10.0.12、PowerShell5.1を確認。既存CurrentUser RemoteSignedで実行でき、実行ポリシーは変更していない。Docker29.7.2稼働と既存buildkitコンテナも確認し、変更していない。Node/PowerShell7 CLIは未検出。

先行した長いEncodedCommandはコマンド長上限で失敗。stdin実行はpipeline errorと文字化けがあったため、先行`NOTE-SERVER-readonly-inventory.json`を合格記録に使わない。`notebook-inventory-attempts.json`に区別した。

ノートへ四Zoneのbuild14成果物を転送・展開し、1488ファイルを承認済みbuild stampと照合済み。`notebook-build14-transfer.json`に記録した。サービスは未起動。永続volume/TLS/OS起動設定、四Zone実メモリ・熱・再起動復旧はまだ確認していない。第4段階の成功をこれらの成功へ読み替えない。

## 正式DB初期化・初回起動後の更新

上記build14転送時点より後、新build15の四sceneへ既存ZoneDrainControllerを各1個追加した。位置・姿勢・スケール不変、4scene backup、3120source hash、1487server artifact hash、四Dedicated build成功/errors0を独立レビュー済み。クライアント14は再ビルドせず、runtime/Clientソース変更なしの証拠で再利用する。初回CS0266 build失敗はerrors型int修正で解消し、失敗log/provenanceは履歴として保持した。build15はDevelopment構成であり、公開production版完成とは扱わない。

ノートの別releaseへbuild15の1487files、最新backend134files、bootstrap helper51filesを転送し全hash/inventory一致。stateと永続volumeはrelease外に分離し、秘密は同一ユーザーのDPAPI暗号化・owner/SYSTEM ACLに限定。既存buildkitコンテナは保持。専用PG16/Redis7.4だけを新規作成し、loopback15432/16379、再生成せず同じ秘密を使う。

正式empty-world helper生成から既存migration CLI freeze/applyの12手順をノートの固定pathで実行し、SchemaReady V6、player/guild cutover両Ready、player0/guild0をDB読戻しで確認した。synthetic Ready SQLは使用していない。根拠は `notebook-formal-bootstrap.json` と `notebook-bootstrap-db-readback.json`。この初回手順を再実行・plan再生成しない。

Auth公開CERだけをhash/thumbprint照合してMAIN CurrentUser Rootへ登録。ノートCurrentUser RootへのSSH非対話importはUI不可で失敗したため、ノートLocalMachine Rootへ同じ公開CER1枚を登録した。PFX/秘密鍵/DPAPIは転送していない。MAIN以外の7070/9050入口と内部portを専用firewall ruleで遮断し、Development四exeのUnity PlayerConnection TCPもProgram単位で非loopbackを遮断した。実効疎通は別に検証が必要。

初回起動は8process、四ZoneManager登録とheartbeatを観測したが、ランチャーのGUID判定が製品N形式32文字を拒否しready timeout。N/D形式の非空Guidを厳密照合する共通関数へ修正し、Stop側も一致させた。PS5.1 JSON配列の入れ子問題も解消し、13項目をPS5.1/PS7で検証、ノートfile実行でも13項目合格した。独立レビュー後、旧runtimeを保持した別directoryへ切替え、config pinだけをbackup付きで更新した。

SSH操作終了後のStatusでは全8owned processが消失し、常駐生存を確認できなかった。DB・Redisは継続、state・credentials・outbox・releaseは保持。直接Start-Process方式を成功扱いにせず、SSH jobから独立したTaskScheduler起動を準備する。現在ready=false、第5段階未完了。正常停止・保存・OS再起動・隔離restore・切戻し・メモリ/熱/負荷は未検証。最新状態は `current-status.json` と `notebook-deployment-attempts.json` に分離した。

## TaskScheduler実機確認（2026-10-01）

独立レビュー済みbackend正常停止pipeとruntime-scheduler-v3を別releaseへ配備した。初回設定更新ではPS5.1のmanifest配列がvalue/Count wrapperとして保存され、起動前のbundle検査で停止した。taskは未作成。134件の順序・path・SHA256、wrapper/entryの全propertyが承認済みmanifestと完全一致する限定条件で、configをbackupしbackendFiles一項目だけ配列へ修復した。秘密再生成・schema apply・bootstrap replayはない。根拠はnotebook-backend-array-repair.json、限定修復独立レビュー。

その後の起動でAuth/ZoneManager/Progress/Gateway/四Dedicatedの8owned process、各host/task所有権、TLS既定chain・hostname・pin、four-exact-live、positive generation/heartbeat、Gateway登録GUID一致を確認した。SSH終了後の別接続でも同じ8PID/starttimeが継続しready=true、利用者0。根拠はnotebook-scheduler-start.jsonとnotebook-scheduler-ssh-survival.json。InteractiveToken手動taskによる生存確認であり、OSログイン前復旧の証明ではない。

ユーザーはWindowsログイン前からの自動復旧を選択した。専用S4U Limitedタスクのsynthetic Machine DPAPI復号と既存Docker daemon接続は成功したが、本番秘密のscope移行、Docker coldstart、OS再起動前ログインの検証は未実施。最初のprobeはprincipal名/SID照合で起動前に拒否、修正後のprobeだけ成功証拠として扱う。本番パスワード保存・AutoLoginはしていない。Stage5完了・ProductionReadyは引き続きfalse。

利用者0の正常停止はforceUsed=false/uncertainty空で終了した。別SSH読戻しでも8childと8hostのPID全て不在、専用PG/Redis停止・設定一致、volume保持を確認した。saveConfirmed=falseを維持し、ゲーム保存成功とは扱わない。根拠はnotebook-scheduler-normal-stop.json / notebook-scheduler-stopped-readback.json。読戻しの先行scriptは存在しないconfig.secretPath参照で失敗したため合格記録に使わず、固定state/private/credentials.dpapi参照で修正して読取り再実行した。同じconfig/秘密/stateによる再起動を続ける。

同じconfig/state/秘密/volumeを使った手動再起動も8owned process/四登録/世代/heartbeat/TLS/Progress readyで成功、利用者0を確認した（notebook-scheduler-restart.json）。正常停止時と再起動時はlauncher bootが異なり、PIDを再利用した他componentもあるため、PID単独では所有権を判定していない。before-login構成は別工程で実装・レビュー中である。

MAINからの実TLSも標準chain/hostname検証＋固定pinでTLS1.3成功（notebook-main-auth-tls.json）。稼働中にMAIN→SSH22/Auth7070到達と内部TCP7060/7080/9184/9185/11021–24/15432/16379不達を確認（notebook-live-tcp-ingress.json）。UDP9050ゲーム通信の成功はまだ含まない。利用者0時の8process private bytes合計1.85GiB、全体空き物理メモリ5.87GiBを採取（notebook-idle-memory-after-restart.json）。負荷・温度・性能保証とは区別する。

## ログイン前復旧候補・負荷前照合（2026-10-01）

明示Prepareで11秘密値を変えずCurrentUser DPAPIからLocalMachine DPAPIへ別file再暗号化し、owner/SYSTEM ACLと旧config/暗号文backupを維持する候補を実装した。S4U Limitedの専用BootTrigger、有限Docker起動待機、同OS partial runtime拒否、前OSのchild/host双方開始時刻によるstale判定、Disable/RestoreManualを含む。PS5.1/7各28focused検証・構文0、実remotev3全文7hashをbeforeと照合した直接diff独立レビューもapprove。まだ本番秘密移行・task登録・cold bootは実行していない。監督はready後exitし常時watchdogではない。根拠runtime-launcher-validation/unattended-implementation-summary.json / unattended-independent-review.md。

Stage6の四実PID/start/exe/args/SID/host/task/metrics listener、管理HTTP listener、artifact manifest、Gateway登録GUID/4connections、Redis同generationの4heartbeat進行を実機で検査してbefore入力を取得した。最初の2取得は稼働中Pump writerとFile.ReadLinesの共有方式で拒否（failure証跡保持）。ReadWrite共有の読取streamに限定修正し、既存条件は維持、synthetic再現と独立レビュー後のv3captureで成功した。BootLifecycleIdはまだunknownで推測していない。

MAINのDiscovery起動は、一時的なゲーム接続キーenv注入を含むcommandが自動承認で「blocked by policy」と拒否され、秘密取得・clientプロセス起動は未実行。ユーザーへ接続キー扱いを確認中。負荷・死亡・保存・座標・所有権の受入を緩めて成功にはしない。識別情報のfreshness120秒条件に従い、実接続前に必要なら再取得する。

### 2026-10-02: ログイン前起動構成への切替とOS再起動試験

設定ファイルの旧所有者Administrators/継承ACLを厳格検査が拒否したため、内容と元SDDLを保護backupし、設定ファイルのみowner SID/SYSTEM ACLへ修復した。config bytesはCBB247...で不変。v5切替は6source pinsだけを更新し、11既存認証値・release・DBを保持、正式schema status6を確認した。Prepareは同じ既存値をLocalMachine DPAPIへ移行し、RegisterはS4U Limited BootTrigger supervisorを登録した。

実S4U supervisorはLastTaskResult0で終了。8distinct child/host/task全owned、TLS chain/hostname/pin、Progress ready、4exact registration/generation4が通った。独立レビューはこの限定証跡をapprove。ログイン前OS起動の証明は別途必要。

S4U正常StopはforceUsed=false/uncertainty空/volumesRetained=true、saveConfirmed=false。OS rebootを要求し、SSH再接続待ち。OSのshutdown /t20は明示/fなしでもアプリ終了を強制し得るため、reboot-request証跡へその挙動を追記した。ゲームruntimeは事前に正常停止済み。全Stage5/本番/保存保証は未受入。

OS再起動の実測: LastBootUtc 2026-10-01T22:04:59.5Zへ変更。BootTriggerは22:05:07Zに実行、ComputerSystem.UserNameはnull、Docker Desktop/backendはSession0でDocker29.7.2到達成功。Authは3回PKCS12 load時CryptographicExceptionで終了、22:09:01Z supervisor failed。後続7process未起動。before-logon 8process復旧はfailであり未受入。旧状態/認証/DB保持。RuntimeのEphemeralKeySet証明書検査は通る一方、Auth LoadPkcs12FromFileは既定key storageであり、限定修正の必要性を調査中。

Auth既定import障害へのEphemeralKeySet最小候補は、MAIN実Kestrel/SslStreamで8009030Eになったため配備しない。候補bytes/testsを保存して製品Auth39AF元bytesへ復元し、独立レビュー済み。NOTE .NET10.0.12/Windows26200の合成単独probe v2でもprivate actual loader/import/sign成功の後TLS8009030E/cleanuptrueを確認。53payload hash、制限temp ownership cleanupをレビュー済み、既存store/privatekey/config/dbアクセス・書込み0。

次の採用設計は、既存PFX leaf exact1/RSA3072/同thumb/CERhashを保持し、一回だけnonexportable Machine/Myへ登録する方式。明示store thumbで永続CNG keyをread-only再利用し、専用SID/SYSTEM限定ACL・provider/file identity・owned immutable manifestを照合する。Auth options/loader/runtimev6と専用provision helperを分離実装中。独立設計approveは実鍵操作や8process復旧を証明しない。現NOTE配備はv5/backend-normalstopのままでruntime0、Docker/storeのみ保持。Machine/Myの対象leafはreadonly preflight時0、まだprovision0。

### 2026-10-02 08:05 JST: MachineStore候補と所有者preflight

Auth MachineStore / Runtime v6候補はAuth直接13件、PS5.1/PS7各38件、parser 0を通過。backend候補は旧134中のbuild/test JSON16個を除いた118ファイル。独立レビューと実機配備は未完了。

ノートの証明書登録初回は、state/privateのAdministrators所有者・継承、およびruntime.jsonのAdministrators所有者を厳格チェックが拒否した。Import前でjournal/manifest/対象LocalMachine/My証明書は0。PFXも同じ限定ACL問題を確認。許可ACEはユーザーとSYSTEMだけで、別principalの許可は確認されていない。既存Machine DPAPIは正当owner/protected2ACE。旧Boot taskは無効のまま、owned runtimeは0。

固定3対象(privateディレクトリ/runtime.json/auth.pfx)だけに、元SDDLとbytesをNOTEの保護backupへ保存する限定修復をレビュー中。汎用JSON writerの所有者維持修正はv6候補、provision journal専用writerはhelper v2候補。v5/旧releaseは保持し、未知状態への再import/自動削除はしない。現在OSセッションはログインユーザーありの状態へ変化しており、修正後のcold bootで再度ログイン前の8プロセス・TLS・DB状態を確認する必要がある。Stage5/本番/30分負荷/保存保証は未合格。

### 2026-10-02 08:14 JST: 実権限修復・部分登録・新release準備

限定3対象のownership修復は実成功（元bytes不変、NOTE保護backup保持）。新Runtime6全8ファイルとbackend archiveの転送hash照合、新backend118ファイルの安全展開/readbackが成功した。現在configは旧v5/E39のまま、旧startup無効/runtime0。

helperv2最初の呼出しは必須公開manifest SHA引数不足で実操作前に拒否。次の適正呼出しは既存証明書1件をLocalMachine/Myへ非exportable machine keyとしてImportし、ProtectOwnedKeyでprovider ACL rights表現の不一致を検出した。journal provisionId=7fbdb3c6-51c0-4e52-bc61-38cd2ffeb5f9 success=false、manifestなし、対象証明書1件を保持。再import/削除/自動再試行なし。

read-only diagnosisでは専用keyfileはownerユーザー/protected/ユーザーとSYSTEMの明示FullControl2ACE。NCrypt flags5のprovider SDも同owner/protected/同2Allow Noneだが、rights値はsigned -803274241 (0xD01F01FF)。現在候補のstrict2032127/268435456 gateが拒否した。固定provider/keyfile contract内の等価表現かを一次資料・独立レビューで検討中。汎用bitmaskでの緩和、未知key/ownerの採用は行わない。実TLS/ログイン前8サービス/保存保証/負荷試験は未合格。

08:30 JST: helper v3の独立レビュー後、固定された途中登録の完了を1回だけ実行して成功。元の登録IDを維持し、証明書・秘密鍵の再登録/削除/権限変更は0。管理manifest SHAはCBD20FD7B33B572C2CBA36770DBC9A51B3FAFFEB380ADCDE8799C615D8E3FE00。別の読み取り専用検査でもDER/SPKI/署名/鍵とfile・providerの所有権/19項目を照合して成功した。Runtime v7は全8ファイルの転送・ハッシュ照合済み。現configはv5/E39、runtime0/旧Boot無効であり、実TLS・ログイン前8サービス復旧は未合格。完了ツールはmanifest存在時の再実行を拒否する。

### 2026-10-02 09:02 JST: v7実稼働・通常復帰・cold boot試験開始

Installer v2の切り替えが成功し、旧Auth失敗記録を限定archive、backend118/runtime8(source pins7)/新bundle59B5へ移行した。11認証値、Server15、schema6、bootstrap plansを保持した。旧Bootは無効のまま保存。

最初のRegisterは旧startup-task.jsonの継承DACLをFile.Replaceが保持し、厳格readbackで停止。新Bootを直ちにDisableし、元bytes/SDDLを保護backupへ保存した後、固定sidecarのDACLだけを独立承認済みC1618A8 scriptで修復。owner/bytes/config/tasks不変で成功し、再Registerは完了した。汎用writerは既存弱ACLを自動修復せずbackup保持・failclosedを維持する。初回v7 Register前にはlegacy sidecar metadata ACL移行が必要。

S4U Limited経由の8child/8host/8taskがattempt0でready。Authのnative既定chain/hostname/pin TLS、Progress ready、4正規Zone、世代5と進むheartbeat・Gateway一致を厳格collectorで確認した。MAINからTLS1.3 default/noCallback/pin一致、SSH/AuthのみTCP到達、private10port遮断を確認。Boot lifecycle nonce未知/SSH-forward未確認であり、collector単独をStage6 load合格へ昇格しない。

通常Stop dcdb…はforce=false/uncertainty=[]/全owned停止/PGRedis停止/volumes保持。停止中のschema statusはDB停止のため不可（試験呼出し失敗を保持し、復帰後へ延期）。同じ状態から通常再起動し8ready・4世代6・cert1/manifest同一・schema6、supervisor結果0を確認した。09:00 JST頃に再度正常停止（7a945… force=false）し、09:01:37に /r /t 0（/fなし、timeoutによるimplicit forceなし）でOS再起動を要求した。現在cold OS/ログイン前復旧の判定待ち。

実保存write、8接続30分、backup restore/rollback、Stage5/本番完了は未合格。

### 2026-10-02 09:13 JST: ログイン前のOS再起動復旧を実機確認

OS起動時刻は00:01:56.5 UTC、BootTaskは00:02:03 UTCに自動実行し結果0。新boot86f1…の8child/8host/8taskはattempt0でready、四Zoneの世代は7へ更新した。strict collectorでServer1487/backend118全hash、実PID/start/exe/コマンド/所有者/タスク/listener、四Manager GUID、進むheartbeat、Gatewayの四登録受入を照合した。DB schema6、証明書1件、manifest CBD20…と鍵の同一性を再確認した。

Security4624監査はOS起動後から00:13:03 UTCまで110件を取得し、非serviceのinteractive logon(type2/7/10/11)は0。DWM/UMFDは既知SIDのserviceとして区別した。ComputerSystem.UserNameは空、サーバー8child/8hostはSession0。PG/Redisは専用container/volume/所有label/loopback/restart policyを厳密照合しRunning、DockerもSession0で観測した。MAINの既定chain/hostname/pin TLS1.3と所定内部TCP10port不達を再確認した。独立レビューの最終判定は別証跡へ保存する。

初期補助表示のbootChanged=falseはDateTimeのLocal/UTC比較による誤判定。元JSONを保持し、DateTimeOffsetでUTCへ正規化した別証跡でbootChanged=trueを確認した。Security XMLの空Dataで最初の読み取りが失敗し、InnerTextを用いた再読取りで成功した。どちらも読み取りのみで起動/権限/秘密/証明書の変更は0。

主要証跡は notebook-unattended-v7-cold-final-security-audit.json、v7-cold-start-identity-evidence.json、notebook-unattended-v7-cold-store-identity.json、notebook-machine-store-cold-main-tls-isolation.json。8接続30分、Boot lifecycle nonce discovery、実保存・隔離restore/rollback、Stage5/本番全体は未合格。負荷試験用接続キーをNOTEからMAINの子プロセス環境へ一時渡す操作は自動承認で「blocked by policy」と拒否され、未実行。ユーザーへ送った選択質問への回答待ちであり、再試行していない。

09:14 JST: runtime-v7-cold-boot-independent-review.md/jsonはapprove。今回のログイン前8サービスcold OS復旧の限定範囲でUnattendedBootVerified/TargetHostRestartRecoveryVerifiedをtrueへ更新した。Stage5全体/本番/保存/負荷/隔離復元/切戻しはfalseのまま。ノートへのログイン待機は解除。負荷試験は接続キー一時転送の回答待ち。
2026-10-02 16:13 JST：新bundle654/backend117をdata/cert/秘密保持で配備し、通常起動8owned ready、native前後Discovery4全体成功を確認。8接続focusedは30秒minimum8owners・初回canonical保存8件DBclass1/rev1/epoch1一致だが、次seq2全員pending→25秒drain失敗のため未合格。試験器のsamekey再送不足を限定修正中。旧bundle59B5/Runtime7のcold OS限定proofは履歴として保持、新bundleのログイン前OS復旧を確認したとはしない。キーのMAIN一時転送は後続の明示許可を受けメモリ→子環境だけで実施済み。過去の回答待ち/ポリシー拒否は履歴であり現在のblockerではない。
