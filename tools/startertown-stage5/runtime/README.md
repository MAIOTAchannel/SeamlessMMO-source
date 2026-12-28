# NOTE-SERVER Stage5 runtime controls

## 明示選択するログイン前起動候補（S4U）

ユーザー選択済みのログイン前復旧用に、同じowner SID・LimitedのS4U child tasksと単一BootTriggerの監督taskを用意する。configにlaunchPolicyが無い既存構成はInteractive/CurrentUserのまま。新構成は`logonType=S4U`と`secretScope=LocalMachine`の組だけを認め、自動fallbackは行わない。Source pinsは親がレビュー後に更新する。移行の前に利用者0、既存全child/host/task停止を実機確認する。

```powershell
# 親担当がレビュー済み配備/pins更新、正常Stop後に実行する。bootstrapは再実行しない。
.\Setup-NotebookRuntime.ps1 -UnattendedAction Prepare
.\Setup-NotebookRuntime.ps1 -UnattendedAction Register -PrivateNetworkReady
# 同SIDの非interactive動作確認。Registerは自動startしない。
.\Control-NotebookRuntime.ps1 -Action StartSupervisor
.\Control-NotebookRuntime.ps1 -Action Status
# 次回OS起動を抑止する。監督がactiveなら完了を待つ。既存childは通常Stopで止める。
.\Setup-NotebookRuntime.ps1 -UnattendedAction Disable
.\Control-NotebookRuntime.ps1 -Action Stop
# 全task/host/child不在と同一値の旧CurrentUser backupが確認できた場合のみ復帰する。
.\Setup-NotebookRuntime.ps1 -UnattendedAction RestoreManual
```

Prepareはlauncher/supervisor locks、全release/TLS、全記録PID不在、deployment task idleを条件とする。private/recovery-GUIDに旧configとCurrentUser暗号文をコピーし、owner/SYSTEMのみ・継承無効・明示FullControlのACLを検証する。既存11値を別のcredentials.machine.dpapiへ暗号化し、Machine側の復号と全property/value完全一致を確認してからconfigを切り替える。DB、PFX、秘密値を生成し直さない。旧credentials.dpapiとbackupは保持する。途中失敗では旧configが選択したCurrentUserを保持し、残ったMachine暗号文を次のPrepareで上書きしない。RestoreManualは登録前にも使用可能。正常rollback後の再PrepareもMachine暗号文が残るため、親の復旧レビューを要する。

Registerはfull deployment/bundle/config/SID/startup ID/action/logon/settings/一個のBootTriggerを照合し、同名別仕様のtaskを上書きしない。Disableは同じ定義を照合して無効化をreadback確認し、activeな監督の停止は行わない。パスワード保存、AutoLogin、logon/time trigger、schedulerの再試行を追加しない。

Supervisorは自身の実SID/exe/commandlineとtask定義を確認し、独占lock下でpins/Machine秘密/TLSを照合する。Docker daemonが未到達なら`docker desktop start --detach --timeout 60`を最大2回呼び、各回90秒＋各probe10秒まで待つ（全Docker段階は約370秒上限）。Docker全体の停止やWSL設定変更は行わない。既存owned PG/Redisを再使用し、正式schema6・Auth→ZM→Progress→Gateway→四Zoneの既存readinessを確認する。最後にも8task/host/child・TLS/schema・四generationを照合する。同じOSのpartial bootや不明PIDをkillせず、失敗証拠と状態を保持する。旧OS recordはchild/hostの両UTC開始時刻がLastBootUpTimeより古く、owner/deployment/bundleが一致した場合のみoperations/staleへ退避する。

監督はreadyまたはfailureで終了する。OS boot時の復旧用で、永続watchdogではない。ComponentHostのcrash再試行2回・2/4秒backoffは保持するが、hostの消失やbudget超過後を永続的に再起動しない。`beforeOsLogonVerified=false`、`stage5Accepted=false`、`productionAccepted=false`、`saveConfirmed=false`を保つ。

S4Uは非interactiveでpasswordを保存せず、network/encrypted-fileアクセスに制約がある。[Microsoft TASK_LOGON_TYPE](https://learn.microsoft.com/en-us/windows/win32/api/taskschd/ne-taskschd-task_logon_type)。Machine DPAPI暗号文は読めるローカルprocessから復号可能なため、owner/SYSTEM ACLを境界とする。[Microsoft DataProtectionScope](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.dataprotectionscope?view=windowsdesktop-10.0)。Dockerのdetachは起動完了を待たない。[Docker desktop start](https://docs.docker.com/reference/cli/docker/desktop/start/)。S4U probeで既存daemonへ接続できた事実はcold start成功を証明しない。親のS4U実起動→正常停止→OS再起動後ログイン無しでDocker/TLS/schema6/8process/四generationを確認するまで、ログイン前復旧の実機受入は未完了。Auth/PG/outboxのbackup/隔離restore・保存/fencing/重複報酬なしも別受入である。

このフォルダはPowerShell 5.1用の配備・起動・停止・状態確認を実装する。ノートへの配備・実行は別工程であり、この成果物をStage5受入証拠とは扱わない。

## 固定する対象

- state: `C:\Users\h2005\SeamlessMMO-stage5\state`。Auth SQLite、四outbox、DPAPI credentials、TLS private PFX、プロセス所有権、操作結果、伏せ字化ログをreleaseと分離する。
- ServerRoot: Setup引数で選択する。既定はbuild14のServer。レビュー済みbuild15を選ぶ場合は`-ServerRoot C:\Users\h2005\SeamlessMMO-stage5\build15\Server`と対応する新manifest SHA256を渡す。旧releaseは削除しない。
- BackendRoot: backend-current/backend。四Dedicatedとbackendの全ファイルinventory/hashをreview済みmanifestに束縛する。任意の新DLLをreleaseへ足すと検査は失敗する。bootstrap helperは別フォルダへ置く。
- A16/P4/Z4、pending256、payload262144、age300s、journal1048576bytes。AはGatewayと全Zone一致。8接続30分のための提案上限であり、測定済みCCUではない。
- container: `startertown-stage5-postgres` / `postgres:16-alpine` / `startertown-stage5-pg16` / 127.0.0.1:15432。Redisは`startertown-stage5-redis` / `redis:7.4-alpine` / `startertown-stage5-redis74` / 127.0.0.1:16379、AOF yes・save無効・maxmemory256mb・noeviction。専用DBは`startertown_stage5`、roleは`stage5`でformal bootstrapのstartertown_ prefix条件に一致する。volumeは削除しない。
- Auth TLS7070、ZM TCP7060、Progress loopback7080/9185、Gateway UDP9050/9051・metrics9184、Zone UDP10021〜24・metrics11021〜24。起動前にTCP/UDP別で競合を拒否する。

## ノート上の実行順

review済みruntimeフォルダと二つのmanifestをreleaseとは別の場所へ転送する。以下は実行例であり、manifest SHA256は親が照合した値へ置換する。実行ポリシーを変更する処理は含まない。

```powershell
.\Setup-NotebookRuntime.ps1 `
  -ServerManifest C:\Users\h2005\SeamlessMMO-stage5\manifests\server-files.json `
  -ServerManifestSha256 '<reviewed SHA256>' `
  -BackendManifest C:\Users\h2005\SeamlessMMO-stage5\manifests\backend-files.json `
  -BackendManifestSha256 '<reviewed SHA256>'
```

SetupはNOTE-SERVERに限定し、同じローカルユーザーのSIDへstate ACLを固定する。初回のみ乱数秘密を生成し、CurrentUser DPAPIで暗号化して保管する。再Setupは既存秘密・PFX・container・volumeを照合して保持する。途中失敗でconfig無しの非空stateが残った場合は自動再生成を拒否する。orphan volumeを新passwordのcontainerへ接続しない。既存containerのlabel/image/restart、全mount、全portbinding、PG identity/password、Redisコマンド、volume labelが違えば停止する。既存PG role passwordを勝手に変更しない。

AuthはCurrentUser MyへSAN `Note-server` / `192.168.0.12`を持つ自己署名証明書を作成し、鍵ファイルとPFXへowner/SYSTEMだけのACLを設定する。`state/public/auth.cer`だけがクライアントへの配布対象。PFX、DPAPI、CNG private keyを転送しない。CERのhash/thumbprintを独立に照合してからNOTE-SERVERとMAINのWindows信頼ストアへ接続する作業は親担当の範囲。StartはWindowsの既定chain/hostname検証＋固定thumbprintでAuthの実TLS handshakeを要求する。信頼回避callback、proxy宣言だけのTLS、certificate validation無効化は使用しない。

次に別のformal empty-world bootstrap helperで専用PGを準備する。接続のchildenv注入には以下の関数を利用できる。値を出力しない。

```powershell
. .\Runtime.ps1
$runtimeConfig = Read-RuntimeConfig 'C:\Users\h2005\SeamlessMMO-stage5\state\runtime.json'
$runtimeSecrets = Get-RuntimeSecret $runtimeConfig
# helper arguments / plan review are the separate bootstrap procedure's contract.
$bootstrapEnvironment = @{ PROGRESS_POSTGRES_CONNECTION_STRING = (Get-RuntimeConnection $runtimeConfig $runtimeSecrets) }
# Invoke-RuntimeCommand $runtimeConfig.dotnet @('exec', '<external helper dll>', '<reviewed command>') $bootstrapEnvironment
```

routine Startはmigration **status --expect-version 6**のみ実行し、`SchemaReady`とexit0を要求する。apply、synthetic Ready SQL、試験用cutover、schema gate緩和を含まない。Progressの認証付き`/health`がruntime readyでなければGateway/Zoneを起動しない。

LANだけの入口とprivate backend/metricsの隔離を親が実ホストで確認してから起動する。`-PrivateNetworkReady`はその確認済み事実の入力であり、firewallを変更する機能ではない。Auth/ZM/Unity metricsのwildcard bindをloopbackと誤記しない。

```powershell
.\Control-NotebookRuntime.ps1 -Action Start -PrivateNetworkReady
.\Control-NotebookRuntime.ps1 -Action Status
.\Control-NotebookRuntime.ps1 -Action Stop
```

Startはlauncher exclusive lock、全release hashes、固定TLS、store依存、formal schema6、Auth/ZM/Progress、Gateway、四Zoneの順に確認する。永続component hostはPID・開始時刻・exe・commandline・SID・bundle IDを記録し、プロセスcrashだけを最大2回、2/4秒backoffで再試行する。再試行前もhash/schema/Redis/必要依存を再確認する。健康状態が悪いだけのプロセスを自動killしない。後段起動に失敗したpartial bootは記録して保持し、Status/Stopで正確な所有者を確認する。

親の実ノート証拠で、SSHからhidden Start-Processしたhost/childはSSH job終了後に消失した。既定の手動モードはTask Schedulerのtaskで各ComponentHostを起動する。現在ログイン中の同じNOTEユーザーSID、InteractiveToken（cmdletのInteractive=3）、Limited=0、hidden、trigger無し、IgnoreNew=2、ExecutionTimeLimit PT0S、scheduler restart0を要求する。component hostの既存2回再試行だけを維持する。task名はdeployment専用prefix・bundle短hash・boot GUID・componentを含み、descriptionはfull deployment/bundle/SID/config/bootに束縛する。action、working directory、principal、全上記settingsが違う同名taskを上書き・削除・起動しない。手動モードはForce登録、password保存、boot/logon triggerを使わない。task仕様はprotected state/tasksへ保存し、Start/Statusはtaskのactive状態、hostの実commandlineとtask actionの一致、child/hostのexact所有権を確認する。

既存runtime.jsonのlauncher source pinはこの変更で一致しなくなる。親が旧版を保管し、独立レビュー済みのruntimeFilesへ明示的に更新してから再開する。routine操作はpinを勝手に書き換えない。bootごとに8個のtask定義を残し、旧SSH host recordをscheduler操作対象にしない。手動モードは現在のinteractive loginが必要で、OS無人起動/ユーザーログオフ後の生存は含まない。以下のS4Uモードは明示選択する別契約である。

Statusはunobserved/unavailable/unverifiedを区別する。四Zoneの名前・ID・port・IP・登録GUID・TTLを照合し、確認済みRedis registry hashだけからpositive generationとheartbeat sequenceを読む。StartはGatewayの登録受入ログを同じ登録GUIDへ照合する。`ready`は起動時インフラ条件で、`stage5Accepted=false`、`saveConfirmed=false`を保持する。継続的なGateway再接続、保存成功、負荷性能、復旧受入を推測しない。

## 停止と限界

Stopはまずhost再試行を抑止し、PID等を確認できる四Zoneのexact登録GUIDへ確認済みZM drain APIを呼ぶ。依存サービスを保持して終了を最大90秒待ち、Zone→Gateway→ZM→Progress→Authの順で終了要求を行う。fixed build14のsceneにはZoneDrainController接続を静的確認できなかったため、ZM drainだけでPlayer終了とは主張しない。review済みbuild15でcontrollerを接続した場合も、outbox期限後のquitを保存完了の証明としない。

backendの正常停止は別担当のPrivateRuntimeControlを組み込んだレビュー済みbackend版を必要とする。ComponentHostがchildenvへ`SEAMLESS_RUNTIME_CONTROL_PIPE/TOKEN/ID`を注入する。tokenはDPAPI保護済み既存Server secret、pipe/idはcomponent・deployment・bootへ束縛し、recordにはpipe/idだけを残す。PS5.1対応C#clientはGetNamedPipeServerProcessIdでexactowned PIDを確認してからtokenを送り、camelCase protocolVersion1/Stop/controlId/processId/processStartUtc/tokenのnewline UTF8 JSONを4096bytes・全体5秒に制限する。replyのaccepted、saveConfirmed=false、exactPID/idを確認し、最大30秒の実exit観測と分ける。pipe不一致・期限・終了不成立なら`uncertain`として依存を保持する。normal acceptanceだけで保存確認をtrueにしない。

必要な場合に限り、操作担当が`Stop -ForceOwned`を明示できる。専用recordに一致するSID/bundle/PID/start/exe/commandlineを再照合し、native process handleを保持して対象を強制終了する。別PIDや同名Zoneの列挙killはしない。保存確認はfalse、強制対象をuncertaintyへ記録する。全owned processが終了し、recordの生存PID/host identityも不確かでない場合だけowned storesをdocker stopする。volume/Auth/outbox/releaseを削除しない。保存成功やStage5合格を返さない。

Stop-ScheduledTaskは全記録childが終了し、task definitionとboot stop markerが一致し、対応host PID/start/exe/commandline/SID/bundleの所有権が確認できる場合だけ許可する。task metadataやhostが不確かな場合はschedulerの強制停止を行わない。readyな既存task定義は保持し、無関係taskへ触れない。

ログはpersistent hostがpipeをdrainし、11個のcredential値とconnection stringを伏せ字化してprivate stateへ書く。各component/attempt/stdout・stderrは10MiBまで書き、超過後もpipeを読む。最大3attemptなので1bootの上限目安は480MiB（行境界の超過はあり得る）。boot間のretention/通知/backupは未実装。Unityは`-logFile -`で同じ伏せ字化pipeへ送る。秘密はargv/config/操作JSONへ保存しない。Docker管理権限からcontainer envを読めるため、Docker管理アクセスも保護対象である。

この担当はTask Schedulerの登録/start/stop、pipe接続、SSH/ノート操作を行っていない。この版のSSH切断後同じPID/starttime生存とtask状態、正常停止reply＋実exitは親の実ホスト検証に残す。ユーザーログオフ後の生存、OS unattended startupの実機受入、Dockerの無ログインreboot可用性、Auth/PGバックアップと隔離restore、outbox復旧・fencing・重複報酬なし、ログ保持、certificate renewal、bundle/schema/catalog互換切戻しも未完了。これらを実ホストでレビュー・検証する前にStage5常駐準備完了とはしない。

## ローカル検証

MachineStore 候補 v6 は Auth に `AUTH_TLS_CERT_STORE_THUMBPRINT` の公開40hexだけを渡し、PFX path/password/key path は渡さない。ProcessIO の既存 AUTH_ scrub を保持する。既存設定は File mode、明示 `tls.certificateMode='MachineStore'` と fixed `storeManifestPath=state/private/auth-machine-certificate.json` / SHA256 pin がある場合だけ store mode。storeとFile manifest fieldsの混在、未知 mode を拒否する。PFX保管/11秘密値/既存 ephemeral PFX SAN・expiry 検査は維持し、Store modeでは毎 Auth restart 前にも machine証明書を読取り専用で再照合する。

MachineStore は事前に親が独立レビューした一回 provision を完了していることが前提。Runtime は登録/import/鍵 ACL 変更/fallbackを行わない。LocalMachine/My OpenExistingOnly+ReadOnly の exact thumb1件と、RSA3072、CNG machine/persisted/nonexportable/Microsoft Software KSP、証明書・SPKI・private sign一致、EKU、keyFile/全祖先no-reparse、file SHA256、owner/SYSTEMだけのexplicit protected2ACEとproviderSD OWNER|DACLを照合する。manifest は19fields exact、deployment/SID/state/provision GUIDD/UTC o/hashが固定。fromBundleId は provision origin の監査値で、新releaseBundleへの再利用を許す。実際のstore/keyを元に manifest 全identity値を再計算する。manifest bytes とpublic cfg SHA pinの一致が必要。

候補の全file inventory は8件。config.runtimeFiles は既存6source（Test-RuntimePureを含む）+MachineCertificateIdentity.csの7件、READMEだけpin外。旧v5を上書きせず、新v6folder/manifestへ親のreview済みinstallerで切り替える。新bundleはBackend manifestだけ更新、Server15/DB schema6/11secret/TLS証明書identityは保持。startup.enabled/privateNetworkReady=falseから親が正常停止・quiescence・旧Boot disabled・backup/rollbackを確認して移行する。

MAIN直接Auth13件（File実TLS/hostname拒否/stop後certDispose、store設定/strict拒否/注入reader破棄）、PS5/PS7各38pure checksを通過。JSONの一時ファイルをReplace/Move前にowner/SYSTEM protected2ACEへ保護し、finalowner/ACL readback成功後だけbackupを削除する。readback失敗後のbackupは保持し、更新済みbytesを未更新と誤報告しない。実inherited-parent/Admin-owner synthetic JSON作成/更新で最終owner/ACL/bytes一致を検証した。store-native TLSとログイン前のcoldOS再復旧は未実証で、Stage5/Production accepted=false。失敗 ephemeral 候補はactive test suiteから除外し証拠snapshotに保存した。global store writes/本番secret/SSH/DB/Unity編集はこの担当では0。

`Test-RuntimePure.ps1`はsynthetic identity/secret/manifestだけを使い、Docker/appを起動せず、現在のruntime設定・実credential・ノートへアクセスしない。PS5.1 parser/C#compile、quote/redaction、TLS/env boundary、容量一致、誤owner/bundle、container drift、registry generation/heartbeat、file/hash drift、lock、atomic JSONを検証する。MAINのPS5.1では既存policyがfile executionを拒否したため、`LoadAsText`によるpure helper評価とfile executionを区別してJSONへ記録する。このテストモードをノートのruntimeコマンドへ使わない。

Runtime v7 は Microsoft Software KSP の実測 provider ACE mask 0xD01F01FF (signed -803274241) を完全一致の既知 alias としてのみ認める。固定 provider・machine/persisted/nonexportable・RSA3072 と keyFile owner/SYSTEM explicit protected 2 ACE FullControl が先に検証済みであることを必須とする。他 provider、近似値、追加権限、extra ACE、owner/inheritance の差異は拒否し、raw provider SDDL は変換・変更せず照合する。
