[CmdletBinding()]
param([string]$ReportPath,[string]$ReviewedRuntimeSpecPath,[string]$ReviewedRuntimeSpecSha256,
    [string]$OutputDbPath,[string]$OutputComparisonPath,[string]$NoteRuntimeSpecPath,[string]$NoteRuntimeSpecSha256,[switch]$LibraryOnly)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
function Assert-FreshDb([bool]$Value,[string]$Code){if(-not $Value){throw $Code}}
function Get-FreshDbProperty($Value,[string]$Name){if($null -eq $Value){return $null};$p=$Value.PSObject.Properties[$Name];if($null -ne $p){$p.Value}}
function Test-FreshDbInteger($Value){($Value -is [int] -or $Value -is [long]) -and $Value -ge 0}
function Assert-FreshDbStoreProfile($Profile,$Store){
    Assert-FreshDb ($Profile.kind -ceq 'FreshDiagnostic' -and $Store.hostPort -eq 25432 -and $Store.containerPort -ceq '5432/tcp' -and $Store.name -ceq ('startertown-stage6-'+$Profile.id+'-postgres') -and $Store.volume -ceq ($Store.name+'-data') -and $Store.image -cmatch '^postgres@sha256:[a-f0-9]{64}$') 'FreshStoreProfile'
}
function Get-FreshDbHashes($Report){
    $accounts=@(Get-FreshDbProperty $Report 'Accounts');$hashes=@($accounts|ForEach-Object{Get-FreshDbProperty $_ 'UserIdSha256'})
    Assert-FreshDb ($accounts.Count -eq 8 -and $hashes.Count -eq 8 -and @($hashes|Sort-Object -Unique).Count -eq 8) 'HashWhitelist'
    foreach($h in $hashes){Assert-FreshDb ($h -is [string] -and $h -cmatch '\A[A-F0-9]{64}\z') 'HashWhitelist'}
    $hashes
}
function New-FreshDbSql([string[]]$Hashes){
    [void](Get-FreshDbHashes ([pscustomobject]@{Accounts=@($Hashes|ForEach-Object{[pscustomobject]@{UserIdSha256=$_}})}))
    $list=($Hashes|ForEach-Object{"'$_'"}) -join ','
    # Original closure-v6 query: only its validated eight hash literals vary.
    "BEGIN READ ONLY; SELECT jsonb_build_object('accounts',(SELECT jsonb_agg(x) FROM (SELECT upper(encode(sha256(convert_to(r.user_id,'UTF8')),'hex')) as user_hash,r.progress_revision,r.session_epoch,r.current_command_epoch,s.character_class,(SELECT bool_and(z.state='Closed' AND z.final_event_sequence IS NOT NULL) FROM trade_proof.player_zone_placement z WHERE z.user_id=r.user_id) as all_placements_closed,(SELECT count(*) FROM trade_proof.player_zone_placement z WHERE z.user_id=r.user_id AND z.session_epoch=r.session_epoch) as current_placement_count FROM trade_proof.player_root r JOIN trade_proof.player_status s USING(user_id) WHERE upper(encode(sha256(convert_to(r.user_id,'UTF8')),'hex')) IN ($list))x),'command_count',(SELECT count(*) FROM trade_proof.normal_command_result WHERE upper(encode(sha256(convert_to(user_id,'UTF8')),'hex')) IN ($list)),'commands',(SELECT jsonb_agg(x) FROM (SELECT upper(encode(sha256(convert_to(user_id,'UTF8')),'hex')) as user_hash,epoch,sequence,operation,outcome,payload->>'ProgressRevision' as revision FROM trade_proof.normal_command_result WHERE upper(encode(sha256(convert_to(user_id,'UTF8')),'hex')) IN ($list))x)); COMMIT;"
}
function Compare-FreshDbAggregate($Report,$Db){
    $hashes=@(Get-FreshDbHashes $Report);$accounts=@(Get-FreshDbProperty $Report 'Accounts');$rows=@(Get-FreshDbProperty $Db 'accounts');$commands=Get-FreshDbProperty $Db 'commands';$count=Get-FreshDbProperty $Db 'command_count'
    $ledger=(Test-FreshDbInteger $count) -and $count -eq 0 -and ($null -eq $commands -or @($commands).Count -eq 0)
    $reportCommands=Get-FreshDbProperty $Report 'Commands';$reportCommandsPresent=$null -ne $Report.PSObject.Properties['Commands'] -and $null -ne $Report.PSObject.Properties['Commands'].Value
    $save=Get-FreshDbProperty $Report 'SaveEverySeconds';$global=$ledger -and $reportCommandsPresent -and $Report.Commands -is [array] -and $Report.Commands.Count -eq 0 -and (Test-FreshDbInteger $save) -and $save -eq 0
    $global=$global -and (Get-FreshDbProperty $Report 'Status') -ceq 'observation_complete' -and (Test-FreshDbInteger (Get-FreshDbProperty $Report 'MinimumReadyOwners')) -and (Get-FreshDbProperty $Report 'MinimumReadyOwners') -eq 8
    $dbRowsShape=$rows.Count -eq 8
    foreach($row in $rows){$rh=Get-FreshDbProperty $row 'user_hash';if($rh -isnot [string] -or $rh -cnotin $hashes){$dbRowsShape=$false}}
    $checks=@();$publicRows=@()
    for($i=0;$i -lt 8;$i++){
        $a=$accounts[$i];$match=@($rows|Where-Object{(Get-FreshDbProperty $_ 'user_hash') -ceq $hashes[$i]});$present=$match.Count -eq 1;$exact=$false;$closed=$false
        if($present){
            $r=$match[0];foreach($f in @('character_class','progress_revision','current_command_epoch','session_epoch','current_placement_count','all_placements_closed')){if($null -eq (Get-FreshDbProperty $r $f)){$present=$false}}
            $class=Get-FreshDbProperty $a 'FinalReloginClass';$revision=Get-FreshDbProperty $a 'Revision';$epoch=Get-FreshDbProperty $a 'Epoch'
            $present=$present -and (Test-FreshDbInteger $class) -and (Test-FreshDbInteger $revision) -and (Test-FreshDbInteger $epoch)
            foreach($f in @('character_class','progress_revision','current_command_epoch','session_epoch','current_placement_count')){if(-not(Test-FreshDbInteger (Get-FreshDbProperty $r $f))){$present=$false}}
            $exact=$present -and $r.character_class -eq $class -and $r.progress_revision -eq $revision -and $r.current_command_epoch -eq $epoch
            $closed=$present -and $r.all_placements_closed -is [bool] -and $r.all_placements_closed -eq $true -and $r.current_placement_count -eq 1 -and $r.session_epoch -eq 2
            if($present){$publicRows += [ordered]@{index=$i;characterClass=$r.character_class;revision=$r.progress_revision;commandEpoch=$r.current_command_epoch;sessionEpoch=$r.session_epoch;currentPlacementCount=$r.current_placement_count;allPlacementsClosed=$closed}}
        }
        $relogin=(Get-FreshDbProperty $a 'ReloginVerified') -is [bool] -and (Get-FreshDbProperty $a 'ReloginVerified') -eq $true
        $sid=(Get-FreshDbProperty $a 'NewSidVerified') -is [bool] -and (Get-FreshDbProperty $a 'NewSidVerified') -eq $true
        $binding=(Get-FreshDbProperty $a 'NewBindingVerified') -is [bool] -and (Get-FreshDbProperty $a 'NewBindingVerified') -eq $true
        $current=Get-FreshDbProperty $a 'CurrentZone';$requested=Get-FreshDbProperty $a 'RequestedZone';$zone=(Test-FreshDbInteger $current) -and (Test-FreshDbInteger $requested) -and $current -in @(21,22,23,24) -and $current -eq $requested
        $pending=Get-FreshDbProperty $a 'PendingCommand';$noPending=$pending -is [bool] -and $pending -eq $false
        $checks += [ordered]@{Index=$i;DataPresent=$present;UniqueRoot=($match.Count -eq 1);ClassRevisionEpochExact=$exact;Closed=$closed;CommandsExact=$ledger;Relogin=$relogin;NewSid=$sid;NewBinding=$binding;ZoneExact=$zone;NoPending=$noPending}
    }
    $passed=$global -and $dbRowsShape -and @($checks|Where-Object{-not $_.DataPresent -or -not $_.UniqueRoot -or -not $_.ClassRevisionEpochExact -or -not $_.Closed -or -not $_.CommandsExact -or -not $_.Relogin -or -not $_.NewSid -or -not $_.NewBinding -or -not $_.ZoneExact -or -not $_.NoPending}).Count -eq 0
    [pscustomobject]@{Passed=[bool]$passed;Checks=$checks;PublicAccounts=$publicRows;CommandLedgerKnownZero=[bool]$ledger;WholeStage6Accepted=$false}
}
function New-FreshDbRemoteCommand($Spec,[string]$Sql){
    $public=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(($Spec|ConvertTo-Json -Compress)))
    $query=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($Sql))
    $body=@'
$ErrorActionPreference='Stop';$ProgressPreference='SilentlyContinue';[Console]::OutputEncoding=New-Object Text.UTF8Encoding($false)
try{
__PURE_STORE_GUARD__
$s=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__SPEC__'))|ConvertFrom-Json
if((Get-FileHash -LiteralPath $s.ConfigPath).Hash -cne $s.ConfigSha256 -or (Get-FileHash -LiteralPath $s.CollectorPath).Hash -cne $s.CollectorSha256){throw 'Binding'}
. $s.CollectorPath -FrozenCollectorPath $s.FrozenCollectorPath -LibraryOnly
. Import-ReviewedFreshRuntime $s.RuntimeDirectory $s.CandidateInventoryPath $s.CandidateInventorySha256
$c=Read-RuntimeConfig $s.ConfigPath
if($c.bundleId -cne '6DE685901B5371225FF58C4A9DD78B8B2AB65B378F52DE370BD9EF132A784882'){throw 'Bundle'}
Assert-RuntimeBundle $c
$ctx=Read-RuntimeDiagnosticAdmission $c $s.ConfigPath $s.AdmissionPath $s.AdmissionSha256 'Capture' 'BindingOnly'
if($ctx.targetConfigSha256 -cne $s.ConfigSha256 -or $ctx.candidateRuntimeInventorySha256 -cne $s.CandidateInventorySha256 -or $ctx.candidateRuntimeInventoryPath -ine $s.CandidateInventoryPath){throw 'Admission'}
$p=Assert-FreshPortMap $c @(41121,41122,41123,41124)
$store=Get-RuntimeStore $c 'Postgres'
Assert-FreshDbStoreProfile $p $store
$container=Get-RuntimeContainer $c $store.name 5
if($null -eq $container -or -not $container.State.Running){throw 'Store'}
Assert-RuntimeContainer $c $container $store $null 5
$q=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__QUERY__'))
$x=Invoke-RuntimeCommand $c.docker @('exec',$store.name,'psql','-h','/var/run/postgresql','-U','stage5','-d','startertown_stage5','-X','-A','-t','-v','ON_ERROR_STOP=1','-c',$q) @{} 10
$line=@($x -split '\r?\n'|Where-Object {$_ -match '^\{'})
if($line.Count -ne 1 -or $line[0].Length -gt 65536){throw 'Format'}
if((Get-FileHash -LiteralPath $s.ConfigPath).Hash -cne $s.ConfigSha256 -or (Get-FileHash -LiteralPath $s.AdmissionPath).Hash -cne $s.AdmissionSha256){throw 'Changed'}
[pscustomobject]@{readOnly=$true;ownedStore=$true;secretRead=0;configSha256=$s.ConfigSha256;admissionSha256=$s.AdmissionSha256;candidateInventorySha256=$s.CandidateInventorySha256;aggregate=($line[0]|ConvertFrom-Json)}|ConvertTo-Json -Depth 8 -Compress
}catch{exit 1}
'@
    $guard='function Assert-FreshDb { '+(Get-Command Assert-FreshDb).Definition+' }'+[Environment]::NewLine+'function Assert-FreshDbStoreProfile { '+(Get-Command Assert-FreshDbStoreProfile).Definition+' }'
    $body.Replace('__SPEC__',$public).Replace('__QUERY__',$query).Replace('__PURE_STORE_GUARD__',$guard)
}
function ConvertTo-FreshDbEncodedCommand([string]$Body){
    $encoded=[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($Body))
    if($encoded.Length -gt 7600){
        $buffer=New-Object IO.MemoryStream;$zip=New-Object IO.Compression.GZipStream($buffer,[IO.Compression.CompressionMode]::Compress,$true)
        try{$bytes=[Text.Encoding]::UTF8.GetBytes($Body);$zip.Write($bytes,0,$bytes.Length)}finally{$zip.Dispose()}
        $payload=[Convert]::ToBase64String($buffer.ToArray());$buffer.Dispose()
        $stub='$m=New-Object IO.MemoryStream(,[Convert]::FromBase64String('''+$payload+'''));$z=New-Object IO.Compression.GZipStream($m,[IO.Compression.CompressionMode]::Decompress);$r=New-Object IO.StreamReader($z,[Text.Encoding]::UTF8);try{& ([ScriptBlock]::Create($r.ReadToEnd()))}finally{$r.Dispose();$z.Dispose();$m.Dispose()}'
        $encoded=[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($stub))
    }
    Assert-FreshDb ($encoded.Length -le 7600) 'PublicCommandBudget';$encoded
}
function Write-FreshDbNewJson([string]$Path,$Value){
    $bytes=[Text.Encoding]::UTF8.GetBytes(($Value|ConvertTo-Json -Depth 9));$stream=[IO.File]::Open([IO.Path]::GetFullPath($Path),[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::Read)
    try{$stream.Write($bytes,0,$bytes.Length);$stream.Flush()}finally{$stream.Dispose()}
}
function Import-FreshDbLaunchLibrary{
    $path=Join-Path $PSScriptRoot 'Invoke-FreshDiagnosticLoad.ps1'
    Assert-FreshDb ((Get-FileHash -LiteralPath $path).Hash -ceq 'EE0F3F2071F2DAB00D4BB81A3AC1259E29AA7DF01AE14B5AEDA864D45C6BC475') 'LoadLibraryPinMismatch'
    . $path -LibraryOnly
    # Export only the pinned pure library definitions into this script scope.
    foreach($name in @('Read-FreshLaunchSpec','Get-FreshLaunchBytes','Get-FreshLaunchHash','Assert-FreshLaunch','Stop-FreshOwnedChild','Wait-FreshLaunchDeadline','Wait-FreshStreamDeadline')){Set-Item -Path ('Function:script:'+$name) -Value (Get-Item ('Function:'+$name)).ScriptBlock}
}
function Assert-FreshDbReferencedBinding([string]$Path,[string]$NoteSha,[string]$MainSha){
 Assert-FreshDb ($Path -cmatch '\AC:\\Users\\h2005\\SeamlessMMO-stage6-operations-55cefaab6c3a47ee9a549102c3321e65\\runtime-spec-[a-f0-9]{32}\.json\z' -and $NoteSha -cmatch '\A[A-F0-9]{64}\z' -and $MainSha -cmatch '\A[A-F0-9]{64}\z' -and $NoteSha -ceq $MainSha) 'ReferencedSpecBinding'
}
function ConvertTo-FreshDbReferencedEncoded([string]$Body){
 $encoded=[Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($Body));Assert-FreshDb (('powershell -NoProfile -NonInteractive -EncodedCommand '+$encoded).Length -le 7800) 'ReferencedCommandBudget';$encoded
}
function New-FreshDbReferencedRemoteCommand([string]$Path,[string]$Hash,[string[]]$Hashes){
 Assert-FreshDbReferencedBinding $Path $Hash $Hash
 [void](Get-FreshDbHashes ([pscustomobject]@{Accounts=@($Hashes|ForEach-Object{[pscustomobject]@{UserIdSha256=$_}})}))
 $body=@'
$ErrorActionPreference='Stop';$ProgressPreference='SilentlyContinue';[Console]::OutputEncoding=New-Object Text.UTF8Encoding($false)
try{
function AssertDbReferencedPrivate($p){$i=gi -Lit $p -Force;while($i){if($i.Attributes-band1024){throw 1};$i=if($i-is[IO.FileInfo]){$i.Directory}else{$i.Parent}};foreach($q in @($p,[IO.Path]::GetDirectoryName($p))){$a=Get-Acl -Lit $q;$o=$a.Owner;if($o-notmatch'^S-1-'){$o=(New-Object Security.Principal.NTAccount($o)).Translate([Security.Principal.SecurityIdentifier]).Value};if($o-cne$u-or-not$a.AreAccessRulesProtected-or@($a.Access).Count-ne2){throw 1};$ids=@();foreach($r in $a.Access){if($r.IsInherited-or$r.AccessControlType-ne'Allow'-or$r.FileSystemRights-ne2032127){throw 1};$ids+=$r.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value};if((($ids|sort)-join'|')-cne((@($u,'S-1-5-18')|sort)-join'|')){throw 1}}}
function ReadDbReferencedBytes($stream,$h){if($stream.Length-lt1-or$stream.Length-gt1048576){throw 1};$b=([IO.BinaryReader]::new($stream)).ReadBytes([int]$stream.Length);if($b.Length-ne$stream.Length-or$stream.ReadByte()-ne-1){throw 1};$sha=[Security.Cryptography.SHA256]::Create();try{$z=([BitConverter]::ToString($sha.ComputeHash($b))).Replace('-','')}finally{$sha.Dispose()};if($z-cne$h){throw 1};,$b}
if($env:COMPUTERNAME-cne'NOTE-SERVER'){throw 1};$u=[Security.Principal.WindowsIdentity]::GetCurrent().User.Value;$w='C:\Users\h2005\SeamlessMMO-rpub-5ae88b6ec9a049b68a801a1fd1d03530\Compare-FreshDiagnosticDatabase.ps1';$p='__PATH__';AssertDbReferencedPrivate $w;AssertDbReferencedPrivate $p;$lib=[IO.File]::Open($w,3,1,1);$specStream=[IO.File]::Open($p,3,1,1)
try{[void](ReadDbReferencedBytes $lib '99AEA9925947C8B69EF952121BFFAC75B1452ED8BF8EB842596C81DA2848B74C');$b=ReadDbReferencedBytes $specStream '__SHA__';. $w -LibraryOnly;$s=[Text.UTF8Encoding]::new($false,$true).GetString($b)|ConvertFrom-Json;$hashes=@(__HASHES__);$sql=New-FreshDbSql $hashes;$command=New-FreshDbRemoteCommand $s $sql;& ([ScriptBlock]::Create($command))}finally{$specStream.Dispose();$lib.Dispose()}
}catch{exit 1}
'@
 $body.Replace('__PATH__',$Path).Replace('__SHA__',$Hash).Replace('__HASHES__',(($Hashes|ForEach-Object{"'$_'"})-join','))
}

if($LibraryOnly){return}
Assert-FreshDb ($PSVersionTable.PSVersion.Major -ge 7) 'MainPowerShell7Required'
Import-FreshDbLaunchLibrary
$spec=Read-FreshLaunchSpec $ReviewedRuntimeSpecPath $ReviewedRuntimeSpecSha256
Assert-FreshDbReferencedBinding $NoteRuntimeSpecPath $NoteRuntimeSpecSha256 $ReviewedRuntimeSpecSha256
try{$reportBytes=Get-FreshLaunchBytes $ReportPath 16777216;$reportHash=Get-FreshLaunchHash $reportBytes;$report=[Text.Encoding]::UTF8.GetString($reportBytes)|ConvertFrom-Json}catch{throw 'ReportReadRejected'}
$hashes=@(Get-FreshDbHashes $report);$sql=New-FreshDbSql $hashes
Assert-FreshDb ([IO.Path]::GetFullPath($OutputDbPath) -ine [IO.Path]::GetFullPath($OutputComparisonPath) -and -not(Test-Path -LiteralPath $OutputDbPath) -and -not(Test-Path -LiteralPath $OutputComparisonPath)) 'OutputsMustBeNew'
$ssh=$null;$started=$false;$reply=$null
try{
    $encoded=ConvertTo-FreshDbReferencedEncoded (New-FreshDbReferencedRemoteCommand $NoteRuntimeSpecPath $NoteRuntimeSpecSha256 $hashes)
    $info=[Diagnostics.ProcessStartInfo]::new();$info.FileName="$env:WINDIR/System32/OpenSSH/ssh.exe";$info.UseShellExecute=$false;$info.CreateNoWindow=$true;$info.RedirectStandardOutput=$true;$info.RedirectStandardError=$true
    foreach($a in @('-i',"$env:USERPROFILE/.ssh/id_ed25519_startertown_note",'-o','IdentitiesOnly=yes','-o','BatchMode=yes','-o','StrictHostKeyChecking=yes','h2005@192.168.0.12','powershell','-NoProfile','-NonInteractive','-EncodedCommand',$encoded)){[void]$info.ArgumentList.Add($a)}
    $ssh=[Diagnostics.Process]::new();$ssh.StartInfo=$info;[void]$ssh.Start();$watch=[Diagnostics.Stopwatch]::StartNew();$started=$true;$start=$ssh.StartTime.ToUniversalTime();$stdout=$ssh.StandardOutput.ReadToEndAsync();$stderr=$ssh.StandardError.ReadToEndAsync()
    Wait-FreshLaunchDeadline $ssh $watch 30 'DbReadTimeout';Wait-FreshStreamDeadline $stdout $watch 30 'DbStreamTimeout';Wait-FreshStreamDeadline $stderr $watch 30 'DbStreamTimeout'
    $text=$stdout.GetAwaiter().GetResult();[void]$stderr.GetAwaiter().GetResult();Assert-FreshDb ($ssh.ExitCode -eq 0 -and $text.Length -le 65536) 'FreshDbReadRejected';$reply=$text|ConvertFrom-Json
    Assert-FreshDb ($reply.readOnly -is [bool] -and $reply.readOnly -eq $true -and $reply.ownedStore -is [bool] -and $reply.ownedStore -eq $true -and $reply.secretRead -eq 0 -and $reply.configSha256 -ceq $spec.ConfigSha256 -and $reply.admissionSha256 -ceq $spec.AdmissionSha256 -and $reply.candidateInventorySha256 -ceq $spec.CandidateInventorySha256) 'FreshDbReplyBinding'
}catch{throw 'FreshDbReadRejected'}finally{
    try{if($started){[void](Stop-FreshOwnedChild $ssh $start $ssh.StartInfo.FileName)}}finally{if($null -ne $ssh){$ssh.Dispose()}}
}
Assert-FreshDb ((Get-FreshLaunchHash (Get-FreshLaunchBytes $ReportPath 16777216)) -ceq $reportHash) 'ReportChanged'
$comparison=Compare-FreshDbAggregate $report $reply.aggregate
$common=[ordered]@{utc=[DateTime]::UtcNow.ToString('o');reportSha256=$reportHash;reviewedSpecSha256=$ReviewedRuntimeSpecSha256;configSha256=$spec.ConfigSha256;admissionSha256=$spec.AdmissionSha256;ReadOnlyOwnedDb=$true;SecretRead=0;WholeStage6Accepted=$false}
Write-FreshDbNewJson $OutputDbPath ([ordered]@{Evidence=$common;Accounts=$comparison.PublicAccounts;CommandLedgerKnownZero=$comparison.CommandLedgerKnownZero})
Write-FreshDbNewJson $OutputComparisonPath ([ordered]@{Evidence=$common;Passed=$comparison.Passed;Checks=$comparison.Checks})
[ordered]@{DbExactMatch=$comparison.Passed;Accounts=8;WholeStage6Accepted=$false}|ConvertTo-Json -Compress|Write-Output
if(-not $comparison.Passed){throw 'FocusedDbMismatch'}
