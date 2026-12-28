[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$OutputPath,[switch]$LoadAsText,[string]$LibraryDirectory=$PSScriptRoot,[string]$WriterFixtureRoot,[string]$WriterRuntimeLibrary)
if($LoadAsText){
    # Synthetic-only MAIN verification, following Test-RuntimePure's existing pattern.
    # Does not change ExecutionPolicy or establish notebook file execution readiness.
    $libraryText=[IO.File]::ReadAllText((Join-Path $LibraryDirectory 'MachineCertificate.Common.ps1')).Replace('$PSScriptRoot',("'"+$LibraryDirectory.Replace("'","''")+"'"))
    . ([scriptblock]::Create($libraryText))
}else{. (Join-Path $LibraryDirectory 'MachineCertificate.Common.ps1')}
Initialize-MachineAuthTypes
$results=New-Object Collections.Generic.List[object]
function Check($Name,[scriptblock]$Body){try{& $Body;$results.Add(@{name=$Name;passed=$true})}catch{$results.Add(@{name=$Name;passed=$false})}}
function Reject([scriptblock]$Body){$rejected=$false;try{& $Body}catch{$rejected=$true};Require-MachineAuth $rejected 'ExpectedRejection'}
$sid=$script:MachineAuthPins.sid
function Descriptor($Sddl){New-Object Security.AccessControl.RawSecurityDescriptor($Sddl)}
$good='O:'+$sid+'D:P(A;;FA;;;'+$sid+')(A;;FA;;;SY)'
Check 'owner and SYSTEM exact protected ACL' {Assert-MachineAuthDescriptor (Descriptor $good) $sid}
Check 'additional principal rejected' {Reject {Assert-MachineAuthDescriptor (Descriptor ($good+'(A;;FR;;;BU)')) $sid}}
Check 'wrong owner rejected' {Reject {Assert-MachineAuthDescriptor (Descriptor ('O:SYD:P(A;;FA;;;'+$sid+')(A;;FA;;;SY)')) $sid}}
Check 'unprotected ACL rejected' {Reject {Assert-MachineAuthDescriptor (Descriptor $good.Replace('D:P','D:')) $sid}}
Check 'deny ACL rejected' {Reject {Assert-MachineAuthDescriptor (Descriptor $good.Replace('(A;;FA;;;SY)','(D;;FA;;;SY)')) $sid}}
Check 'read-only key ACL rejected' {Reject {Assert-MachineAuthDescriptor (Descriptor $good.Replace('FA','FR')) $sid}}
Check 'observed exact provider alias accepted' {Assert-MachineAuthDescriptor (Descriptor $good.Replace('FA','0xd01f01ff')) $sid}
Check 'generic ALL original accepted' {Assert-MachineAuthDescriptor (Descriptor $good.Replace('FA','GA')) $sid}
Check 'provider alias with SACL bit rejected' {Reject {Assert-MachineAuthDescriptor (Descriptor $good.Replace('FA','0xd11f01ff')) $sid}}
Check 'provider alias with MAXIMUM_ALLOWED bit rejected' {Reject {Assert-MachineAuthDescriptor (Descriptor $good.Replace('FA','0xd21f01ff')) $sid}}
Check 'provider alias with extra generic EXECUTE rejected' {Reject {Assert-MachineAuthDescriptor (Descriptor $good.Replace('FA','0xf01f01ff')) $sid}}
Check 'provider alias with reserved bit rejected' {Reject {Assert-MachineAuthDescriptor (Descriptor $good.Replace('FA','0xd41f01ff')) $sid}}
Check 'provider alias missing file right rejected' {Reject {Assert-MachineAuthDescriptor (Descriptor $good.Replace('FA','0xd01f01fe')) $sid}}
Check 'duplicate owner rejected' {Reject {Assert-MachineAuthDescriptor (Descriptor $good.Replace(';;;SY',';;;'+$sid)) $sid}}
Check 'inherited ACL rejected' {Reject {Assert-MachineAuthDescriptor (Descriptor $good.Replace('(A;;FA','(A;ID;FA')) $sid}}
Check 'known synthetic canonical RSA SPKI' {
    $p=New-Object Security.Cryptography.RSAParameters;$p.Modulus=[byte[]]@(0,128,1);$p.Exponent=[byte[]]@(1,0,1)
    # 30 1D algorithm rsaEncryption+NULL; BIT STRING 00 / RSAPublicKey INTEGERs.
    $der=[byte[]]@(0x30,0x1D,0x30,0x0D,0x06,0x09,0x2A,0x86,0x48,0x86,0xF7,0x0D,0x01,0x01,0x01,0x05,0x00,0x03,0x0C,0x00,0x30,0x09,0x02,0x03,0x00,0x80,0x01,0x02,0x03,0x01,0x00,0x01)
    # The full payload is 30 bytes, so outer length is 0x1e; nested sequence is 10.
    $der[1]=0x1e;$der[18]=0x0d;$der[21]=0x0a
    Require-MachineAuth ([Stage5MachineCertificate.PublicRsaIdentity]::SpkiSha256($p) -ceq [Stage5MachineCertificate.PublicRsaIdentity]::Sha256($der)) 'SpkiEncoding'
}
Check 'missing public RSA integer rejected' {Reject {[void][Stage5MachineCertificate.PublicRsaIdentity]::SpkiSha256((New-Object Security.Cryptography.RSAParameters))}}
$config=[pscustomobject]@{deploymentId='startertown-note-stage5';stateRoot='C:\Users\h2005\SeamlessMMO-stage5\state'}
$identity=[ordered]@{thumbprint=$script:MachineAuthPins.thumb;certificateSha256=$script:MachineAuthPins.cer;spkiSha256=('A'*64);provider=$script:MachineAuthPins.provider;keyName='synthetic-key';uniqueName='synthetic-unique';keyFile='C:\ProgramData\Microsoft\Crypto\Keys\synthetic-unique';keyFileSha256=('B'*64);keyFileSddl=$good;providerSddl=$good}
function Manifest {
    $m=[ordered]@{schemaVersion=1;deploymentId=$config.deploymentId;ownerSid=$sid;stateRoot=$config.stateRoot;provisionId='11111111-1111-1111-1111-111111111111';createdUtc='2026-01-01T00:00:00.0000000Z';storeLocation='LocalMachine';storeName='My'}
    foreach($n in $identity.Keys){$m[$n]=$identity[$n]};$m.fromBundleId=$script:MachineAuthPins.bundle
    [pscustomobject]$m
}
Check 'exact nineteen-field manifest accepted' {Assert-MachineAuthManifest (Manifest) $config $identity}
Check 'extra secret field rejected' {$m=Manifest;$m|Add-Member token 'synthetic';Reject {Assert-MachineAuthManifest $m $config $identity}}
Check 'changed key binding rejected' {$m=Manifest;$m.uniqueName='other';Reject {Assert-MachineAuthManifest $m $config $identity}}
Check 'wrong deployment rejected' {$m=Manifest;$m.deploymentId='other';Reject {Assert-MachineAuthManifest $m $config $identity}}
Check 'wrong owner rejected in manifest' {$m=Manifest;$m.ownerSid='S-1-5-18';Reject {Assert-MachineAuthManifest $m $config $identity}}
Check 'invalid generation rejected' {$m=Manifest;$m.provisionId=[Guid]::Empty.ToString('D');Reject {Assert-MachineAuthManifest $m $config $identity}}
Check 'future creation rejected' {$m=Manifest;$m.createdUtc='2999-01-01T00:00:00.0000000Z';Reject {Assert-MachineAuthManifest $m $config $identity}}
Check 'wrong store rejected' {$m=Manifest;$m.storeLocation='CurrentUser';Reject {Assert-MachineAuthManifest $m $config $identity}}
Check 'changed origin rejected' {$m=Manifest;$m.fromBundleId=('0'*64);Reject {Assert-MachineAuthManifest $m $config $identity}}
function HistoryValue($Stage,[bool]$Attempt,[bool]$WithKey,[bool]$Disabled){
    $h=[ordered]@{schemaVersion=1;deploymentId='startertown-note-stage5';ownerSid=$sid;provisionId='7fbdb3c6-51c0-4e52-bc61-38cd2ffeb5f9';createdUtc='2026-01-01T00:00:00.0000000Z';thumbprint=$script:MachineAuthPins.thumb;certificateSha256=$script:MachineAuthPins.cer;stage=$Stage;importAttempted=$Attempt;success=$false;automaticCleanup=$false}
    if($WithKey){foreach($n in @('keyFile','provider','keyName','uniqueName')){$h[$n]=$identity[$n]}}
    if($Disabled){$h.disabled=$true};[pscustomobject]$h
}
$historyBefore=HistoryValue 'BeforeImport' $false $false $false
$historyAttempt=HistoryValue 'ImportAttempted' $true $false $false
$historyImported=HistoryValue 'ImportedIdentity' $true $true $false
$historyCurrent=HistoryValue 'ProtectOwnedKey' $true $true $true
Check 'exact fixed partial history accepted' {Assert-MachineAuthRecoveryHistory $historyCurrent $historyBefore $historyAttempt $historyImported}
Check 'wrong recovery GUID rejected' {$h=HistoryValue 'ProtectOwnedKey' $true $true $true;$h.provisionId=[Guid]::NewGuid().ToString('D');Reject {Assert-MachineAuthRecoveryHistory $h $historyBefore $historyAttempt $historyImported}}
Check 'mismatched recorded key rejected' {$h=HistoryValue 'ProtectOwnedKey' $true $true $true;$h.uniqueName='other';Reject {Assert-MachineAuthRecoveryHistory $h $historyBefore $historyAttempt $historyImported}}
Check 'already success recovery rejected' {$h=HistoryValue 'ProtectOwnedKey' $true $true $true;$h.success=$true;Reject {Assert-MachineAuthRecoveryHistory $h $historyBefore $historyAttempt $historyImported}}
Check 'different recovery stage rejected' {$h=HistoryValue 'ProtectOwnedKey' $true $true $true;$h.stage='Complete';Reject {Assert-MachineAuthRecoveryHistory $h $historyBefore $historyAttempt $historyImported}}
Check 'extra historical beforelists not invented' {$h=HistoryValue 'BeforeImport' $false $false $false;$h|Add-Member beforeKeyFiles @();Reject {Assert-MachineAuthRecoveryHistory $historyCurrent $h $historyAttempt $historyImported}}
Check 'wrong before import flag rejected' {$h=HistoryValue 'BeforeImport' $true $false $false;Reject {Assert-MachineAuthRecoveryHistory $historyCurrent $h $historyAttempt $historyImported}}
Check 'recovery unknown provider rejected' {$h=HistoryValue 'ImportedIdentity' $true $true $false;$h.provider='foreign';Reject {Assert-MachineAuthRecoveryHistory $historyCurrent $historyBefore $historyAttempt $h}}
Check 'recovery disabled false rejected' {$h=HistoryValue 'ProtectOwnedKey' $true $true $true;$h.disabled=$false;Reject {Assert-MachineAuthRecoveryHistory $h $historyBefore $historyAttempt $historyImported}}
Check 'recovery cleanup true rejected' {$h=HistoryValue 'ProtectOwnedKey' $true $true $true;$h.automaticCleanup=$true;Reject {Assert-MachineAuthRecoveryHistory $h $historyBefore $historyAttempt $historyImported}}
Check 'recovery mismatched creation time rejected' {$h=HistoryValue 'ImportedIdentity' $true $true $false;$h.createdUtc='2026-01-02T00:00:00.0000000Z';Reject {Assert-MachineAuthRecoveryHistory $historyCurrent $historyBefore $historyAttempt $h}}
# Synthetic task/PID seams: no Scheduler/CIM/process query is invoked.
function Assert-RuntimeQuiescent($Config,$Path){Require-MachineAuth (-not $script:syntheticLivePid) 'SyntheticLivePid'}
function New-RuntimeStartupSpec($Config,$Path,$Directory){[pscustomobject]@{name='synthetic-owned-startup'}}
function Get-RuntimeTask($Spec){$script:syntheticTask}
function Assert-RuntimeTask($Task,$Spec,[switch]$AllowDisabled){Require-MachineAuth ($Task.exact -and $AllowDisabled) 'SyntheticTaskMismatch'}
function Test-RuntimeTaskActive($Task){$Task.active}
$script:syntheticLivePid=$false
$script:syntheticTask=[pscustomobject]@{exact=$true;active=$false;Settings=[pscustomobject]@{Enabled=$false}}
$context=[pscustomobject]@{config=[pscustomobject]@{startup=[pscustomobject]@{enabled=$false}};configPath='C:\synthetic\runtime.json';runtimePath='C:\synthetic\Runtime.ps1'}
Check 'disabled exact owned task and absent PID accepted' {Assert-MachineAuthQuiescent $context}
Check 'enabled config startup rejected' {$context.config.startup.enabled=$true;try{Reject {Assert-MachineAuthQuiescent $context}}finally{$context.config.startup.enabled=$false}}
Check 'enabled actual task rejected' {$script:syntheticTask.Settings.Enabled=$true;try{Reject {Assert-MachineAuthQuiescent $context}}finally{$script:syntheticTask.Settings.Enabled=$false}}
Check 'task metadata mismatch rejected' {$script:syntheticTask.exact=$false;try{Reject {Assert-MachineAuthQuiescent $context}}finally{$script:syntheticTask.exact=$true}}
Check 'live recorded PID rejected' {$script:syntheticLivePid=$true;try{Reject {Assert-MachineAuthQuiescent $context}}finally{$script:syntheticLivePid=$false}}
Check 'active owned task rejected' {$script:syntheticTask.active=$true;try{Reject {Assert-MachineAuthQuiescent $context}}finally{$script:syntheticTask.active=$false}}
Check 'known literal failure code safe' {try{throw 'WrongOwner'}catch{$safe=Get-MachineAuthSafeFailure $_;Require-MachineAuth ($safe.reasonCode -ceq 'WrongOwner' -and $safe.scriptLine -is [int]) 'SafeCode'}}
Check 'unexpected secret-bearing exception withheld' {try{throw 'synthetic-secret-do-not-output'}catch{$safe=Get-MachineAuthSafeFailure $_;Require-MachineAuth ($safe.reasonCode -ceq 'UnexpectedException' -and ($safe|ConvertTo-Json -Compress) -notmatch 'synthetic-secret') 'SafeUnexpected'}}
Check 'failure shape exactly three allowed fields' {try{throw 'WrongOwner'}catch{$safe=Get-MachineAuthSafeFailure $_;Require-MachineAuth (($safe.Keys|Sort-Object)-join '|' -ceq 'exceptionType|reasonCode|scriptLine') 'SafeShape'}}
if(-not [string]::IsNullOrEmpty($WriterFixtureRoot)){
    # Opt-in MAIN-only real filesystem fixture. It never loads a config or touches NOTE.
    Require-MachineAuth ($env:OS -eq 'Windows_NT' -and $env:COMPUTERNAME -ine 'NOTE-SERVER') 'FixtureMustBeMain'
    Require-MachineAuth (-not (Test-Path -LiteralPath $WriterFixtureRoot)) 'FixtureAlreadyExists'
    Require-MachineAuth ((Get-FileHash -LiteralPath $WriterRuntimeLibrary).Hash -ceq $script:MachineAuthPins.runtime) 'FixtureRuntimePin'
    $runtimeDirectory=[IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($WriterRuntimeLibrary))
    $runtimeText=[IO.File]::ReadAllText($WriterRuntimeLibrary).Replace('$PSScriptRoot',("'"+$runtimeDirectory.Replace("'","''")+"'"))
    . ([scriptblock]::Create($runtimeText))
    [void][IO.Directory]::CreateDirectory($WriterFixtureRoot);Protect-RuntimePath $WriterFixtureRoot;Assert-RuntimePrivateAcl $WriterFixtureRoot
    $fixtureId=[Guid]::NewGuid().ToString('D')
    $fixturePath=Join-Path $WriterFixtureRoot ('auth-machine-provision-'+$fixtureId+'.json')
    $fixtureValue=[ordered]@{schemaVersion=1;deploymentId='startertown-note-stage5';ownerSid=(Get-RuntimeSid);provisionId=$fixtureId;stage='BeforeImport';success=$false}
    Write-MachineAuthNewJson $fixturePath $fixtureValue
    Check 'real protected CreateNew journal' {Assert-RuntimePrivateAcl $fixturePath;Require-MachineAuth ((Read-RuntimeJson $fixturePath).stage -ceq 'BeforeImport') 'FixtureCreate'}
    Check 'real atomic update preserves owner ACL and exact bytes' {
        $fixtureValue.stage='ImportAttempted';Write-MachineAuthJournalJson $fixturePath $fixtureValue
        Assert-RuntimePrivateAcl $fixturePath
        $expected=[Text.Encoding]::UTF8.GetBytes(($fixtureValue|ConvertTo-Json -Depth 12))
        Require-MachineAuth ([Stage5MachineCertificate.PublicRsaIdentity]::Sha256([IO.File]::ReadAllBytes($fixturePath)) -ceq [Stage5MachineCertificate.PublicRsaIdentity]::Sha256($expected)) 'FixtureBytes'
        $backups=@(Get-ChildItem -LiteralPath $WriterFixtureRoot -Filter '*.backup')
        Require-MachineAuth ($backups.Count -eq 1 -and (Read-RuntimeJson $backups[0].FullName).stage -ceq 'BeforeImport') 'FixtureBackup'
        Assert-RuntimePrivateAcl $backups[0].FullName
    }
    Check 'second real atomic update retains prior protected backup' {$fixtureValue.stage='Complete';Write-MachineAuthJournalJson $fixturePath $fixtureValue;Assert-RuntimePrivateAcl $fixturePath;Require-MachineAuth (@(Get-ChildItem -LiteralPath $WriterFixtureRoot -Filter '*.backup').Count -eq 2) 'FixtureSecondBackup'}
    Check 'locked target failure keeps original bytes and failure temp' {
        $before=(Get-FileHash -LiteralPath $fixturePath).Hash
        $hold=[IO.File]::Open($fixturePath,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
        try{$fixtureValue.stage='MustNotCommit';Reject {Write-MachineAuthJournalJson $fixturePath $fixtureValue}}finally{$hold.Dispose()}
        Require-MachineAuth ((Get-FileHash -LiteralPath $fixturePath).Hash -ceq $before -and @(Get-ChildItem -LiteralPath $WriterFixtureRoot -Filter '*.tmp').Count -eq 1) 'FixtureFailurePreservation'
        foreach($file in Get-ChildItem -LiteralPath $WriterFixtureRoot -File){Assert-RuntimePrivateAcl $file.FullName}
    }
    Check 'existing identity mutation refused' {$fixtureValue.ownerSid='S-1-5-18';Reject {Write-MachineAuthJournalJson $fixturePath $fixtureValue}}
    Check 'CreateNew cannot overwrite journal' {Reject {Write-MachineAuthNewJson $fixturePath $fixtureValue}}
}
Require-MachineAuth (-not (Test-Path -LiteralPath $OutputPath)) 'PureOutputAlreadyExists'
$report=@{schemaVersion=1;passed=(@($results|Where-Object passed -eq $false).Count -eq 0);count=$results.Count;checks=$results.ToArray();storeAccessed=$false;keyCreated=$false;secretRead=$false;remoteExecuted=$false}
[IO.File]::WriteAllText($OutputPath,($report|ConvertTo-Json -Depth 6),[Text.UTF8Encoding]::new($false))
if(-not $report.passed){exit 1}
