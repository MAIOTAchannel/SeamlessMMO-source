# NOTE Auth machine certificate provisioning candidate

親の採用・別担当の独立review・helper-files.jsonのSHA確認後だけ実行する。実装時にはstore/鍵/秘密/SSHを一度も操作していない。これはTLS成功やログイン前復旧を証明するものではない。

## 契約

- 固定NOTE-SERVER、h2005 SID、NOTE root、Runtime v5 585735…、旧bundle E39…、CER AA70…、thumb6336…、RSA3072。引数から別host/cert/store/providerを選べない。
- helper inventoryを親が別経路でpinし、全6sourceを照合してからCommon/Runtimeをロードする。Runtime自身の7file inventory、release inventory、S4U/Machine DPAPI、全ownedtask/record PID停止、supervisor/launcher排他lock、TLS、既存正式schemaV6 statusを再利用する。Statusは既存DBへの読み取りのみであり、DBを作成・移行しない。
- 旧boot-supervisorのconfig startup.enabled=falseと実task disabledを要求し、AllowDisabledで全metadata/principal/action/trigger/settingsを既存検証する。全record PID不存在・全ownedtask idleは別途保持する。helperはtaskを停止・disableしない。
- 保護DPAPIの11値を検査する。Certificate passwordはNotebookのメモリ内でSecureStringへ渡すだけ。argv、stdout、journal、manifest、credential hashに出力しない。秘密が.NET stringに残る限界は既存Get-RuntimeSecretと同じで、参照をfinallyで破棄する。
- PFXをEphemeral collectionへimportしてexact1leaf/追加chain0、DER・SPKI・RSA3072・署名一致を確認。既存同thumbまたはprovision manifest/journalがあれば拒否。唯一の本importは標準Import-PfxCertificate LocalMachine/My、Exportableなし。
- 既存keyfileの再利用、CSP、外国provider、exportable/ephemeral/user key、追加store delta、reparse/escaping pathを拒否。新しく生成されたexact keyfileにownerSID/SYSTEMだけのprotected FullControlを設定し、file ACLとCNG Security Descr OWNER|DACLを読取り検証する。provider SD自動書換fallbackはしない。providerが期待SDを返さなければdisabled保持する。
- 同CER公鍵署名・handle破棄後の再open・exactidentity一致後にだけstate/private/auth-machine-certificate.jsonをCreateNewで保存する。19field schema1、GUID D、UTC ISO o、uppercase hash、Owner|Access SDDL。manifest SHAを親がprotected runtime configへpinする（このhelperはconfigを編集しない）。fromBundleIdは登録時bundleの監査値であり、証明書所有manifestはrelease-independent。
- Inspectorはstore read-only、secret非読取り・import/ACL更新/削除無し。現candidateは初期Runtimev5/旧bundleの固定preflight専用。新Runtimev6での毎起動再利用は別担当の製品Runtime/Auth実装が同manifestを照合する。Inspectorを無断pin変更して使わない。

## 親が採用後に実行するコマンド（実行未確認）

同ownerのelevated Windows PowerShell 5.1。事前に全deploymentを正常停止しtask/PID不存在を確認する。ExecutionPolicyを変更しない。

```powershell
$runtime = 'C:\Users\h2005\SeamlessMMO-stage5\tools\runtime-unattended-v5'
# helper-files.json SHAは承認済みtransfer inventoryから取得したpublic値を使用。
& .\Provision-NotebookMachineAuthCertificate.ps1 -RuntimeDirectory $runtime -HelperManifestSha256 '<reviewed helper-files.json SHA256>'
# 正常戻りのmanifest SHAを親が別途protected configへ採用。
& .\Inspect-NotebookMachineAuthCertificate.ps1 -RuntimeDirectory $runtime -HelperManifestSha256 '<reviewed helper-files.json SHA256>' -ManifestSha256 '<returned manifest SHA256>'
```

failureはraw例外を出さない。private/auth-machine-provision-{GUID}.jsonのstageとidentityを所有者だけがinspectionする。import/ACL失敗後に残った対象を自動削除しない。journal/manifest存在時の再実行は拒否する。既存同thumbは所有関係が未知なら登録し直さず停止する。

v2ではjournal更新だけ専用Write-MachineAuthJournalJsonを使う。既存Runtimev5 writerを変更・overrideしない。既存journalの所有ACLとprovision identityを確認し、同directoryへCreateNewしたtempをownerSID/SYSTEM protectedにしてからbytesを書き、読戻し後にatomic Replaceする。finalのbytesとfinal/backupのACLを再確認する。backup・失敗tempは自動削除せず保護されたまま保持する。final ACL不一致時も自動repair/fallbackは行わない。各updateは唯一のowned journalを対象にし、manifest等を上書きできない。

v3では固定MS Software KSP/machine/persisted/nonexportable・exact同keyfileのprotected ownerSID/SYSTEM2FullControlを先に検査した場合にだけ、provider ACEの旧exact2032127/268435456へ観測exact-803274241（0xD01F01FF）を加える。GENERIC_ALL包含・任意正規化・未知bitsは許可しない。owner/principal/flags/count制約は不変。raw providerSddlを保存する。

## 今回だけのpartial完了候補（未実行）

Complete-NotebookMachineAuthCertificate.ps1は元GUID7fbdb3c6-51c0-4e52-bc61-38cd2ffeb5f9とcurrent journal98CDF…、元v2folder/inventory3A7D…全6source、親が別read-onlyで取得したbackup3SHAを固定pinする。private journal fullidentity/provider/keyName/UniqueName/pathと現在同鍵を照合し、履歴exact3stage/fields/booleans/同createdUtc、manifest無し、追加journal/tmp無しを検証する。BeforeImportにbeforeThumbs/beforeKeyFiles listsが無い限界を保持する。元source到達順序と親の実行＋backup来歴を結合した限定owned回復であり、公開targetCount1だけでは成功にしない。

全元preflight/schema6/TLS/leaf1/disabledtask/quiescent/doublelockを再検査し、現exactcert・同CER署名・file/providerACL・記録keyidentity・LocalMachine/My別certのsharedkey無し・freshreopen identity一致後に、元provisionId/createdUtc/fromBundleIdの19fieldmanifestをCreateNewする。別auditをCreateNewし、最後に元journalをatomic Completeへ更新する。auditのplannedAfterJournalSha256は予定値であり、最終journalの同SHAと成功stdoutが揃った場合だけ完了と扱う。途中失敗は既存対象を保持し、再実行を拒否する。Import-PfxCertificate/storewrite/key生成/Delete/providerACL/keyfileACL変更の経路は無い（既存PFX Ephemeralのメモリ検査のみ）。存在するmanifestを削除してretryしない。

```powershell
& .\Complete-NotebookMachineAuthCertificate.ps1 -RuntimeDirectory $runtime -HelperManifestSha256 '<reviewed v3 helper-files.json SHA256>'
```

この候補を親が独立review後に新v3folderへ配備する。v2folderはimmutable保存し、再importしない。成功manifestでも実Schannel TLS/S4U/coldbootは未証明。

shared-key検査はLocalMachine/Myの全private-certに限定する。読み取れないprivate associationはcatchでfailclosedとなる。別OS storeに同provider/name/UniqueNameのalias参照が存在しないという全OS証明はしない。今回は元new-keyfile到達gateとpin済みjournal/source履歴、親が把握するimport後のnative操作・store追加が無い来歴を合わせる限定回復である。別storealias・未知操作の疑いがあればapplyせず、全store遍歴や既存対象cleanupを追加しない。独立reviewがこの限定所有根拠の可否を判断する。

失敗stderrは固定literal allowlistのreasonCode（該当しなければUnexpectedException）、例外型名、整数scriptLineの3項目だけ。rawmessage/stack/path/record/環境/秘密は出さない。catch内のdisabled journal更新も失敗した場合はreasonCode=JournalUpdateUnknownで通知し、記録の状態を推測しない。未知状態をsuccessへ昇格しない。

## 明示rollbackとbackup

State、既存PFX/CER、DPAPI、publicidentity manifest、登録recipeと旧release/config/pinsを保護backupする。非exportable private keyのexportは行わない。新manifest/keyを旧releaseへ自動追従させない。

親が全ownedprocess/task停止後、journal＋import前後差分＋現在thumb/publickey/provider/KeyName/UniqueName/path/hash/ACLを照合する。本操作が新規作成したentry/keyのみ明示削除候補にする。同keyを他certが参照する、identity不明、partial importで作成者を証明できない場合は保持してdisabledのまま調査する。store cert削除がprivate key削除を保証すると推測しない。他cert/key/CurrentUser/PFX/DPAPI/親directory ACLを触らない。helperにはdelete機能を設けない。

## 検証範囲

Test-MachineCertificatePure.ps1は合成SDDL/publicRSA/manifestだけを使う。store/鍵/秘密/DB/remoteへアクセスしない。独立review後にNOTE .NET10.0.12実Schannel TLS、S4U Limited無ログイン、OS reboot復旧、再起動時key件数不変を親が検証する。成功manifestだけではTLS・coldboot・production readinessを宣言しない。

MAIN PS5.1は既存ExecutionPolicyがファイル実行を禁止するため、純粋テストのみ既存Test-RuntimePureと同様のLoadAsTextで評価する。ExecutionPolicyは変更しない。PS5.1結果はNotebookでのscript file実行の証明ではない。PS7は通常file実行で検証する。過去のfixture出力失敗・command quoting失敗はvalidation履歴に記録し、最新結果と区別する。

v2のoptional WriterFixtureRoot/WriterRuntimeLibraryはMAIN専用の新規合成directoryにだけ書込む。保管済みRuntimev5全文SHAを照合し、その保護ACL関数を再利用する。実config・秘密・store・DBへアクセスしない。34checksには実file ACL/update/backup/locked-target失敗と固定diagnostic秘匿を含む。NOTEではこのfixture modeを拒否する。

CNG Security Descrのflagsは[Microsoft NCryptGetProperty](https://learn.microsoft.com/en-us/windows/win32/api/ncrypt/nf-ncrypt-ncryptgetproperty)のOWNER_SECURITY_INFORMATION|DACL_SECURITY_INFORMATIONに対応する。標準[Import-PfxCertificate](https://learn.microsoft.com/en-us/powershell/module/pki/import-pfxcertificate?view=windowsserver2025-ps)の非Exportable経路を利用する。
