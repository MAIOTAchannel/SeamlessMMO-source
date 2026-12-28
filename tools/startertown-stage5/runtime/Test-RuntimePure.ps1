[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$RuntimeDirectory,[Parameter(Mandatory=$true)][string]$OutputDirectory,[switch]$LoadAsText)
if($LoadAsText){
    # MAIN has a file execution restriction. This only evaluates reviewed pure helper text;
    # does not change execution policy and does not prove notebook file execution.
    $libraryText=[IO.File]::ReadAllText((Join-Path $RuntimeDirectory 'Runtime.ps1')).Replace('$PSScriptRoot','$RuntimeDirectory')
    . ([scriptblock]::Create($libraryText))
}else{. (Join-Path $RuntimeDirectory 'Runtime.ps1')}
Initialize-RuntimeTypes
[void][IO.Directory]::CreateDirectory($OutputDirectory)
$results=New-Object Collections.Generic.List[object]
function Check($Name,[scriptblock]$Test){try{& $Test;$results.Add(@{name=$Name;passed=$true})}catch{$results.Add(@{name=$Name;passed=$false;error=$_.Exception.Message;location=$_.ScriptStackTrace})}}
function Require($Condition,$Message){if(-not $Condition){throw $Message}}
function Reject([scriptblock]$Action){$rejected=$false;try{& $Action}catch{$rejected=$true};Require $rejected 'Expected rejection did not occur.'}
$config=[pscustomobject]@{deploymentId='startertown-note-stage5';stateRoot='C:\runtime-test-state';serverRoot='C:\runtime-test-server';backendRoot='C:\runtime-test-backend';dotnet='C:\dotnet.exe';registryPrefix='test-prefix';gatewayId='test-gateway';zones=@(@{name='StarterTown';folder='StarterTownCore';id=21;port=10021;metrics=11021},@{name='StarterTownWest';folder='StarterTownWest';id=22;port=10022;metrics=11022},@{name='StarterTownEast';folder='StarterTownEast';id=23;port=10023;metrics=11023},@{name='StarterTownSouth';folder='StarterTownSouth';id=24;port=10024;metrics=11024})}
$secrets=[pscustomobject]@{AuthToken='unit-auth';Server='unit-server';Connection='unit-connection';Progress='unit-progress';LeaseActive='unit-active';LeaseRecovery='unit-recovery';LeaseValidator='unit-validator';Handoff='unit-handoff';Postgres='unit-postgres';Certificate='unit-certificate'}
Check 'native argument quoting preserves trailing slashes and quotes' {
    Require ([Stage5Runtime.ProcessIO]::Quote('') -eq '""') 'Empty argv mismatch.'
    Require ([Stage5Runtime.ProcessIO]::Quote('C:\test space\') -eq '"C:\test space\\"') 'Trailing slash mismatch.'
    Require ([Stage5Runtime.ProcessIO]::Quote('a"b') -eq '"a\"b"') 'Embedded quote mismatch.'
}
Check 'secret values are removed before log writes' {Require ([Stage5Runtime.ProcessIO]::Redact('password=unit-postgres token=unit-auth',@('unit-postgres','unit-auth')) -eq 'password=[REDACTED] token=[REDACTED]') 'Redaction failed.'}
Check 'Auth uses direct PFX TLS and durable DB without proxy declaration' {$spec=Get-RuntimeSpec $config $secrets 'Auth';Require ($spec.environment.AUTH_REQUIRE_HTTPS -eq 'true' -and $spec.environment.AUTH_TLS_CERT_PATH.EndsWith('auth.pfx') -and $spec.environment.AUTH_DB_PATH.EndsWith('auth.db') -and -not $spec.environment.ContainsKey('AUTH_TLS_TERMINATED_BY_PROXY')) 'Auth contract mismatch.'}
Check 'MachineStore Auth receives public thumb only and inherited Auth environment is scrubbed' {
    $machine=$config|ConvertTo-Json -Depth 10|ConvertFrom-Json
    $machine|Add-Member tls ([pscustomobject]@{certificateMode='MachineStore';thumbprint=('A'*40);storeManifestPath=(Join-Path $config.stateRoot 'private/auth-machine-certificate.json');storeManifestSha256=('B'*64)})
    $spec=Get-RuntimeSpec $machine $secrets 'Auth'
    Require ($spec.environment.AUTH_TLS_CERT_STORE_THUMBPRINT -ceq ('A'*40) -and -not $spec.environment.ContainsKey('AUTH_TLS_CERT_PATH') -and -not $spec.environment.ContainsKey('AUTH_TLS_KEY_PATH') -and -not $spec.environment.ContainsKey('AUTH_TLS_CERT_PASSWORD') -and -not $spec.environment.ContainsKey('AUTH_TLS_TERMINATED_BY_PROXY') -and $spec.environment.AUTH_REQUIRE_HTTPS -eq 'true') 'Store/File boundary mismatch.'
    # Verify the existing process-start contract without executing any child process.
    $io=[IO.File]::ReadAllText((Join-Path $RuntimeDirectory 'ProcessIO.cs'))
    Require ($io.Contains('"AUTH_"') -and $io.Contains('info.EnvironmentVariables.Remove(key)')) 'Inherited Auth environment is not scrubbed.'
    $machine.tls.certificateMode='Unknown';Reject {Get-RuntimeSpec $machine $secrets 'Auth'}
    $machine.tls.certificateMode='File';Reject {Get-RuntimeSpec $machine $secrets 'Auth'}
    $machine.tls.certificateMode='MachineStore';$machine.tls.storeManifestPath='C:\outside\manifest.json';Reject {Get-RuntimeSpec $machine $secrets 'Auth'}
    $machine.tls.storeManifestPath=(Join-Path $config.stateRoot 'private/auth-machine-certificate.json');$machine.tls.PSObject.Properties.Remove('certificateMode');Reject {Get-RuntimeSpec $machine $secrets 'Auth'}
}
Check 'Machine certificate manifest rejects missing extra drift and wrong generation while permitting new release bundle' {
    $identity=@{thumbprint=('A'*40);certificateSha256=('B'*64);spkiSha256=('C'*64);provider='Microsoft Software Key Storage Provider';keyName='unit-key';uniqueName='unit-unique';keyFile='C:\ProgramData\Microsoft\Crypto\Keys\unit-unique';keyFileSha256=('D'*64);keyFileSddl='unit-file-sddl';providerSddl='unit-provider-sddl'}
    $cfg=[pscustomobject]@{ownerSid='S-1-5-21-1-2-3-1001';deploymentId=$config.deploymentId;stateRoot=$config.stateRoot;bundleId=('F'*64);tls=[pscustomobject]@{thumbprint=('A'*40)}}
    $manifest=[pscustomobject](@{schemaVersion=1;ownerSid=$cfg.ownerSid;deploymentId=$cfg.deploymentId;stateRoot=$cfg.stateRoot;provisionId=[Guid]::NewGuid().ToString('D');createdUtc=[DateTime]::UtcNow.AddSeconds(-5).ToString('o');storeLocation='LocalMachine';storeName='My';fromBundleId=('E'*64)}+$identity)
    Assert-RuntimeCertificateManifest $manifest $cfg $identity
    $copy=$manifest|ConvertTo-Json|ConvertFrom-Json;$copy.PSObject.Properties.Remove('provider');Reject {Assert-RuntimeCertificateManifest $copy $cfg $identity}
    $copy=$manifest|ConvertTo-Json|ConvertFrom-Json;$copy|Add-Member unexpected 'value';Reject {Assert-RuntimeCertificateManifest $copy $cfg $identity}
    foreach($field in @('ownerSid','storeLocation','spkiSha256','keyFile','providerSddl','thumbprint','createdUtc','provisionId')) {
        $copy=$manifest|ConvertTo-Json|ConvertFrom-Json;$copy.$field='wrong';Reject {Assert-RuntimeCertificateManifest $copy $cfg $identity}
    }
}
Check 'Machine certificate descriptor rejects extra identity exportable-style permission and inheritance' {
    $sid='S-1-5-21-1-2-3-1001';$valid=New-Object Security.AccessControl.RawSecurityDescriptor("O:${sid}D:P(A;;FA;;;${sid})(A;;FA;;;SY)")
    Assert-RuntimeCertificateDescriptor $valid $sid
    foreach($sddl in @("O:${sid}D:P(A;;FA;;;${sid})(A;;FA;;;SY)(A;;FA;;;BA)","O:${sid}D:(A;;FA;;;${sid})(A;;FA;;;SY)","O:${sid}D:P(A;;FR;;;${sid})(A;;FA;;;SY)")){Reject {Assert-RuntimeCertificateDescriptor (New-Object Security.AccessControl.RawSecurityDescriptor($sddl)) $sid}}
}
Check 'exact Microsoft KSP alias requires verified machine key file and rejects nearby masks' {
    $sid='S-1-5-21-1-2-3-1001';$provider='Microsoft Software Key Storage Provider'
    $alias=New-Object Security.AccessControl.RawSecurityDescriptor("O:${sid}D:P(A;;0xd01f01ff;;;${sid})(A;;0xd01f01ff;;;SY)")
    $before=$alias.GetSddlForm([Security.AccessControl.AccessControlSections]'Owner,Access')
    Assert-RuntimeCertificateDescriptor $alias $sid $provider -MachineKeyFileVerified
    Require ($alias.GetSddlForm([Security.AccessControl.AccessControlSections]'Owner,Access') -ceq $before) 'Raw provider SDDL changed.'
    Reject {Assert-RuntimeCertificateDescriptor $alias $sid $provider}
    Reject {Assert-RuntimeCertificateDescriptor $alias $sid 'Other Provider' -MachineKeyFileVerified}
    foreach($mask in @('0xd01f01fe','0xd03f01ff','0x10000001','0xf01f01ff')) {
        $bad=New-Object Security.AccessControl.RawSecurityDescriptor("O:${sid}D:P(A;;${mask};;;${sid})(A;;0xd01f01ff;;;SY)")
        Reject {Assert-RuntimeCertificateDescriptor $bad $sid $provider -MachineKeyFileVerified}
    }
    foreach($sddl in @("O:${sid}D:P(A;;0xd01f01ff;;;${sid})(A;;0xd01f01ff;;;SY)(A;;FA;;;BA)","O:${sid}D:(A;;0xd01f01ff;;;${sid})(A;;0xd01f01ff;;;SY)","O:BAD:P(A;;0xd01f01ff;;;${sid})(A;;0xd01f01ff;;;SY)")) {
        Reject {Assert-RuntimeCertificateDescriptor (New-Object Security.AccessControl.RawSecurityDescriptor($sddl)) $sid $provider -MachineKeyFileVerified}
    }
}
Check 'public SPKI identity compiles on Framework and agrees with native DER where available' {
    # Store-independent public identity fixture.
    if (-not ('Stage5Runtime.MachineCertificateIdentity' -as [type])) { Add-Type -Path (Join-Path $RuntimeDirectory 'MachineCertificateIdentity.cs') }
    $rsa=New-Object Security.Cryptography.RSACng(3072)
    try {
        $hash=[Stage5Runtime.MachineCertificateIdentity]::SpkiSha256($rsa)
        Require ($rsa.Key.IsEphemeral -and $hash -cmatch '^[A-F0-9]{64}$') 'Public SPKI identity invalid.'
        if ($null -ne $rsa.PSObject.Methods['ExportSubjectPublicKeyInfo']) {Require ($hash -ceq [Stage5Runtime.MachineCertificateIdentity]::Sha256($rsa.ExportSubjectPublicKeyInfo())) 'SPKI differs from native DER.'}
    } finally {$rsa.Dispose()}
}
Check 'Progress alone receives database connection; Gateway uses permitted loopback HTTP' {$p=Get-RuntimeSpec $config $secrets 'Progress';$g=Get-RuntimeSpec $config $secrets 'Gateway';Require ($p.environment.PROGRESS_RUNTIME_MODE -eq 'Canonical' -and $p.environment.ASPNETCORE_URLS -eq 'http://127.0.0.1:7080/' -and $p.environment.PROGRESS_METRICS_HOST -eq '127.0.0.1' -and $p.environment.ContainsKey('PROGRESS_POSTGRES_CONNECTION_STRING') -and -not $g.environment.ContainsKey('PROGRESS_POSTGRES_CONNECTION_STRING') -and $g.environment.PROGRESS_SERVICE_ADDRESS -eq 'http://127.0.0.1:7080/') 'Progress/Gateway boundary mismatch.'}
Check 'all placement limits match A16/P4/Z4; no test/trace flags' {
    $gateway=Get-RuntimeSpec $config $secrets 'Gateway';Require ($gateway.environment.ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS -eq '16' -and $gateway.environment.GATEWAY_MAX_REGISTERED_ZONES -eq '4') 'Gateway limits mismatch.'
    foreach($zone in $config.zones){$spec=Get-RuntimeSpec $config $secrets $zone.name;Require ($spec.environment.ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS -eq '16' -and $spec.environment.ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS -eq '4' -and ($spec.args -join ' ') -notmatch 'test|trace|heal|AIoff') 'Zone contract mismatch.'}
    foreach($component in @('Auth','ZoneManager','Progress','Gateway')+$config.zones.name){$spec=Get-RuntimeSpec $config $secrets $component;Require (@($spec.environment.Keys|Where-Object{$_ -match 'TEST|TRACE|STARTERTOWN_GAMEPLAY|BYPASS'}).Count -eq 0) 'Test environment leaked.'}
}
Check 'unknown component cannot spawn an arbitrary executable' {Reject {Get-RuntimeSpec $config $secrets 'Unexpected'} }
Check 'PID reuse with another bundle or owner cannot authorize termination' {
    $identity=[pscustomobject]@{ownerSid='unit-owner';bundleId='unit-bundle';deploymentId='startertown-note-stage5'}
    $record=[pscustomobject]@{ownerSid='other-owner';bundleId='unit-bundle';deploymentId='startertown-note-stage5'}
    Require (-not(Test-RuntimeOwnedProcess $record $identity)) 'Foreign owner accepted.'
    $record.ownerSid='unit-owner';$record.bundleId='other-bundle';Require (-not(Test-RuntimeOwnedProcess $record $identity)) 'Foreign bundle accepted.'
}
Check 'container image, restart, ports and mounts reject mismatches before reuse' {
    $store=[pscustomobject]@{name='startertown-stage5-postgres';image='postgres:16-alpine';volume='unit-pg';mount='/var/lib/postgresql/data';containerPort='5432/tcp';hostPort=15432}
    $container=[pscustomobject]@{Config=[pscustomobject]@{Labels=[pscustomobject]@{'seamless.deployment'='startertown-note-stage5'};Image='postgres:15-alpine';Env=@('POSTGRES_USER=stage5','POSTGRES_DB=startertown_stage5','POSTGRES_PASSWORD=unit-postgres')};HostConfig=[pscustomobject]@{RestartPolicy=[pscustomobject]@{Name='unless-stopped'};PortBindings=[pscustomobject]@{'5432/tcp'=@([pscustomobject]@{HostIp='127.0.0.1';HostPort='15432'})}};Mounts=@([pscustomobject]@{Type='volume';Name='unit-pg';Destination='/var/lib/postgresql/data';RW=$true})}
    Reject {Assert-RuntimeContainer $config $container $store $secrets}
    $container.Config.Image='postgres:16-alpine';$container.Mounts[0].Name='foreign-volume';Reject {Assert-RuntimeContainer $config $container $store $secrets}
    $container.Mounts[0].Name='unit-pg';$container.HostConfig.PortBindings.'5432/tcp'[0].HostIp='0.0.0.0';Reject {Assert-RuntimeContainer $config $container $store $secrets}
    $container.HostConfig.PortBindings.'5432/tcp'[0].HostIp='127.0.0.1';$container.Config.Env[-1]='POSTGRES_PASSWORD=different-unit-password';Reject {Assert-RuntimeContainer $config $container $store $secrets}
}
Check 'registry must contain four exact live identities, ports and names' {
    $snapshot=[pscustomobject]@{zones=@($config.zones|ForEach-Object{[pscustomobject]@{servers=@([pscustomobject]@{runtimeZoneId=$_.id;zoneName=$_.name;port=$_.port;ip='127.0.0.1';expiresInSec=10;draining=$false;zoneId=[Guid]::NewGuid().ToString()})}})}
    Require (Test-RuntimeRegistrations $config $snapshot) 'Valid registry rejected.'
    foreach($group in $snapshot.zones){$group.servers[0].zoneId=([Guid]::Parse($group.servers[0].zoneId)).ToString('N')}
    Require (Test-RuntimeRegistrations $config $snapshot) 'Product GUID N format rejected.'
    $validId=$snapshot.zones[0].servers[0].zoneId
    $snapshot.zones[0].servers[0].zoneId=[Guid]::Empty.ToString('N');Require (-not(Test-RuntimeRegistrations $config $snapshot)) 'Empty identity accepted.'
    $snapshot.zones[0].servers[0].zoneId='aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa-';Require (-not(Test-RuntimeRegistrations $config $snapshot)) 'Malformed 36-character identity accepted.'
    $snapshot.zones[0].servers[0].zoneId=$validId
    $generations=@($snapshot.zones|ForEach-Object{$s=$_.servers[0];[pscustomobject]@{z=$s.runtimeZoneId;n=$s.zoneName;p=$s.port;id=$s.zoneId;g=1;r=2;hs=1;d=$false}})
    Require (Test-RuntimeGenerations $config $snapshot $generations) 'Valid generation/heartbeat rejected.'
    $generations[0].g=0;Require (-not(Test-RuntimeGenerations $config $snapshot $generations)) 'Zero generation accepted.'
    $generations[0].g=1;$generations[0].hs=0;Require (-not(Test-RuntimeGenerations $config $snapshot $generations)) 'Missing heartbeat accepted.'
    $snapshot.zones[1].servers[0].runtimeZoneId=21;Require (-not(Test-RuntimeRegistrations $config $snapshot)) 'Duplicate identity accepted.'
}
Check 'bundle hash and file inventory validation reject drift and extras' {
    $root=Join-Path $OutputDirectory ('isolated-bundle-'+[Guid]::NewGuid().ToString('N'));[void][IO.Directory]::CreateDirectory($root)
    $server=Join-Path $root 'server';$backend=Join-Path $root 'backend';[void][IO.Directory]::CreateDirectory($server);[void][IO.Directory]::CreateDirectory($backend)
    [IO.File]::WriteAllText((Join-Path $server 'unit.txt'),'server');[IO.File]::WriteAllText((Join-Path $backend 'unit.txt'),'backend')
    $bundle=[pscustomobject]@{serverRoot=$server;backendRoot=$backend;serverFiles=@(@{path='unit.txt';sha256=(Get-FileHash (Join-Path $server 'unit.txt')).Hash});backendFiles=@(@{path='unit.txt';sha256=(Get-FileHash (Join-Path $backend 'unit.txt')).Hash})}
    Assert-RuntimeBundle $bundle
    [IO.File]::WriteAllText((Join-Path $server 'unit.txt'),'changed');Reject {Assert-RuntimeBundle $bundle}
    [IO.File]::WriteAllText((Join-Path $backend 'extra.txt'),'extra');Reject {Assert-RuntimeBundle $bundle}
}
Check 'exclusive launcher lock rejects a second owner' {$path=Join-Path $OutputDirectory 'unit.lock';$one=Enter-RuntimeLock $path;try{Reject {Enter-RuntimeLock $path}}finally{$one.Dispose()}}
Check 'atomic JSON replacement retains readable complete result' {$path=Join-Path $OutputDirectory 'unit.json';Write-RuntimeJson $path @{version=1};Write-RuntimeJson $path @{version=2};Require ((Read-RuntimeJson $path).version -eq 2) 'Atomic replace mismatch.'}
Check 'JSON create and replacement preserve exact owner SYSTEM protected ACL under inherited parent' {
    $root=Join-Path $OutputDirectory ('json-acl-'+[Guid]::NewGuid().ToString('N'));[void][IO.Directory]::CreateDirectory($root)
    $path=Join-Path $root 'runtime-fixture.json'
    Write-RuntimeJson $path @{version=1;synthetic=$true}
    Assert-RuntimePrivateAcl $path
    # Admin-owned replacement is the observed bug. This fixture never changes real config.
    $acl=Get-Acl -LiteralPath $path;$identity=[Security.Principal.WindowsIdentity]::GetCurrent()
    $principal=New-Object Security.Principal.WindowsPrincipal($identity)
    if($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        $acl.SetOwner((New-Object Security.Principal.SecurityIdentifier('S-1-5-32-544')));Set-Acl -LiteralPath $path -AclObject $acl
    }
    Write-RuntimeJson $path @{version=2;synthetic=$true}
    Assert-RuntimePrivateAcl $path
    Require ((Read-RuntimeJson $path).version -eq 2 -and @((Get-Acl -LiteralPath $path).Access).Count -eq 2) 'JSON bytes/owner/ACL publication mismatch.'
}
Check 'manual task specification binds full owner bundle config boot and hidden action' {
    $taskConfig=[pscustomobject]@{deploymentId='startertown-note-stage5';ownerSid='S-1-5-21-1-2-3-1001';bundleId=('A'*64)}
    $boot=('1'*32);$taskSpec=New-RuntimeTaskSpec $taskConfig 'C:\stage5-state\runtime.json' 'Gateway' $boot $RuntimeDirectory
    Require ($taskSpec.name -match 'SeamlessMMO-stage5-AAAAAAAAAAAA-11111111111111111111111111111111-Gateway' -and $taskSpec.arguments -match '"-WindowStyle" "Hidden"' -and $taskSpec.description.Contains(('A'*64)) -and $taskSpec.arguments -notmatch 'unit-server') 'Task ownership/action contract mismatch.'
    $other=New-RuntimeTaskSpec $taskConfig 'C:\stage5-state\runtime.json' 'Gateway' ('2'*32) $RuntimeDirectory
    Require ($other.name -ne $taskSpec.name -and $other.description -cne $taskSpec.description) 'Separate boot task reused.'
    Reject {New-RuntimeTaskSpec $taskConfig 'C:\stage5-state\runtime.json' 'Unexpected' $boot $RuntimeDirectory}
}
function New-UnitTask($Spec){
    [pscustomobject]@{TaskName=$Spec.name;TaskPath=$Spec.taskPath;Description=$Spec.description;Actions=@([pscustomobject]@{Execute=$Spec.executable;Arguments=$Spec.arguments;WorkingDirectory=$Spec.workingDirectory});Principal=[pscustomobject]@{UserId=$Spec.ownerSid;LogonType=3;RunLevel=0};Triggers=$null;State=4;Settings=[pscustomobject]@{Enabled=$true;AllowDemandStart=$true;Hidden=$true;ExecutionTimeLimit='PT0S';MultipleInstances=2;RestartCount=0;DisallowStartIfOnBatteries=$false;StopIfGoingOnBatteries=$false;RunOnlyIfIdle=$false;RunOnlyIfNetworkAvailable=$false}}
}
Check 'exact existing scheduled task can be reused and numeric Windows settings accepted' {
    $taskConfig=[pscustomobject]@{deploymentId='startertown-note-stage5';ownerSid='S-1-5-21-1-2-3-1001';bundleId=('A'*64)}
    $spec=New-RuntimeTaskSpec $taskConfig 'C:\stage5-state\runtime.json' 'Auth' ('1'*32) $RuntimeDirectory
    $task=New-UnitTask $spec;Assert-RuntimeTask $task $spec;Require (Test-RuntimeTaskActive $task) 'Actual Running numeric state rejected.'
    $task.State=3;Require (-not(Test-RuntimeTaskActive $task)) 'Idle task treated as active.'
}
Check 'foreign task metadata actions principals triggers and restart settings refuse reuse' {
    $taskConfig=[pscustomobject]@{deploymentId='startertown-note-stage5';ownerSid='S-1-5-21-1-2-3-1001';bundleId=('A'*64)}
    $spec=New-RuntimeTaskSpec $taskConfig 'C:\stage5-state\runtime.json' 'Auth' ('1'*32) $RuntimeDirectory
    $task=New-UnitTask $spec;$task.Description='foreign';Reject {Assert-RuntimeTask $task $spec}
    $task=New-UnitTask $spec;$task.Actions[0].Arguments+=' foreign';Reject {Assert-RuntimeTask $task $spec}
    $task=New-UnitTask $spec;$task.Principal.UserId='S-1-5-18';Reject {Assert-RuntimeTask $task $spec}
    $task=New-UnitTask $spec;$task.Principal.LogonType=1;Reject {Assert-RuntimeTask $task $spec}
    $task=New-UnitTask $spec;$task.Principal.RunLevel=1;Reject {Assert-RuntimeTask $task $spec}
    $task=New-UnitTask $spec;$task.Triggers=@([pscustomobject]@{Enabled=$true});Reject {Assert-RuntimeTask $task $spec}
    $task=New-UnitTask $spec;$task.Settings.RestartCount=1;Reject {Assert-RuntimeTask $task $spec}
    $task=New-UnitTask $spec;$task.Settings.ExecutionTimeLimit='PT72H';Reject {Assert-RuntimeTask $task $spec}
}
Check 'task sidecar must match exact boot bundle owner; legacy hosts cannot authorize scheduler stop' {
    $taskConfig=[pscustomobject]@{deploymentId='startertown-note-stage5';ownerSid='S-1-5-21-1-2-3-1001';bundleId=('A'*64)}
    $spec=New-RuntimeTaskSpec $taskConfig 'C:\stage5-state\runtime.json' 'Auth' ('1'*32) $RuntimeDirectory
    $record=[pscustomobject]@{taskName=$spec.name;taskPath=$spec.taskPath;bootId=$spec.bootId;component=$spec.component;ownerSid=$spec.ownerSid;bundleId=$spec.bundleId;deploymentId=$spec.deploymentId;hostExe=$spec.executable;hostCommandLine=([Stage5Runtime.ProcessIO]::Quote($spec.executable)+' '+$spec.arguments)}
    Require (Test-RuntimeTaskRecord $record $spec) 'Exact task record rejected.'
    $record.bootId=('2'*32);Require (-not(Test-RuntimeTaskRecord $record $spec)) 'Wrong boot accepted.'
    $record.bootId=$spec.bootId;$record.hostCommandLine+=' "foreign"';Require (-not(Test-RuntimeTaskRecord $record $spec)) 'Wrong actual host action accepted.'
    Require (-not(Test-RuntimeTaskRecord ([pscustomobject]@{bootId=$spec.bootId}) $spec)) 'Legacy record authorized task operation.'
}
Check 'backend pipe identity is bounded unique and unavailable for Unity components' {
    $one=Get-RuntimeControlSpec $config 'Gateway' ('1'*32);$two=Get-RuntimeControlSpec $config 'Gateway' ('2'*32)
    Require ($one.pipeName -match '^[A-Za-z0-9._-]{1,128}$' -and $one.controlId -match '^[A-Za-z0-9._-]{1,128}$' -and $one.pipeName -ne $two.pipeName -and $one.controlId -ne $two.controlId) 'Private pipe identity mismatch.'
    Reject {Get-RuntimeControlSpec $config 'StarterTown' ('1'*32)}
}
Check 'oversize and malformed pipe requests reject before any connection or token disclosure' {
    Reject {[Stage5Runtime.ProcessIO]::RequestStop('unit-pipe',1,(New-Object byte[] 4097))}
    Reject {[Stage5Runtime.ProcessIO]::RequestStop('foreign/path',1,[byte[]]@(10))}
    Reject {[Stage5Runtime.ProcessIO]::RequestStop('unit-pipe',1,[byte[]]@(123,125))}
}
Check 'private stop reply authenticates acceptance separately and can never confirm a save' {
    $record=[pscustomobject]@{pid=42};$control=[pscustomobject]@{controlId='unit-control'}
    $reply=[pscustomobject]@{accepted=$true;saveConfirmed=$false;processId=42;controlId='unit-control'}
    Require (Test-RuntimeStopReply $reply $record $control) 'Exact acceptance rejected.'
    $reply.saveConfirmed=$true;Require (-not(Test-RuntimeStopReply $reply $record $control)) 'Unverified save accepted.'
    $reply.saveConfirmed=$false;$reply.processId=43;Require (-not(Test-RuntimeStopReply $reply $record $control)) 'Foreign process accepted.'
    $reply.processId=42;$reply.controlId='foreign-control';Require (-not(Test-RuntimeStopReply $reply $record $control)) 'Foreign control identity accepted.'
    $reply.controlId='unit-control';$reply.accepted='true';Require (-not(Test-RuntimeStopReply $reply $record $control)) 'String acceptance treated as Boolean.'
}
Check 'JSON manifest arrays enumerate entries on Windows PowerShell 5.1' {
    $path=Join-Path $OutputDirectory 'manifest-array.json'
    [IO.File]::WriteAllText($path,'[{"path":"Server/one","sha256":"one"},{"path":"Server/two","sha256":"two"}]')
    $entries=@(Read-RuntimeJson $path)
    $mapped=@(Read-RuntimeJson $path | ForEach-Object { [pscustomobject]@{path=$_.path.Substring(7);sha256=$_.sha256} })
    Require ($entries.Count -eq 2 -and $mapped.Count -eq 2 -and $mapped[0].path -eq 'one' -and $mapped[1].path -eq 'two') 'JSON array entries were nested.'
    [IO.File]::WriteAllText($path,'[{"path":"Server/one"}]')
    $single=@(Read-RuntimeJson $path)
    Require ($single.Count -eq 1 -and $single[0].path -eq 'Server/one' -and $single[0] -isnot [array]) 'Single-entry manifest was nested.'
    [IO.File]::WriteAllText($path,'[]')
    Require (@(Read-RuntimeJson $path).Count -eq 0) 'Empty manifest was represented as one entry.'
    $objectPath=Join-Path $OutputDirectory 'manifest-object.json'
    [IO.File]::WriteAllText($objectPath,'{"schemaVersion":1,"files":[1,2]}')
    $objects=@(Read-RuntimeJson $objectPath)
    Require ($objects.Count -eq 1 -and $objects[0].schemaVersion -eq 1 -and $objects[0].files.Count -eq 2) 'JSON object was incorrectly enumerated.'
}
Check 'synthetic machine DPAPI retains all eleven values and exact owner SYSTEM ACL rejects foreign grants' {
    Add-Type -AssemblyName System.Security
    # MAIN's P: backing volume cannot apply this ACL without SeSecurityPrivilege.
    # Notebook state lives on C:. Use one isolated empty local temp directory, then remove it.
    $folder=Join-Path ([IO.Path]::GetTempPath()) ('stage5-synthetic-'+[Guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($folder);Protect-RuntimePath $folder;Assert-RuntimePrivateAcl $folder
    $path=Join-Path $folder 'synthetic.machine.dpapi'
    $plain=[Text.Encoding]::UTF8.GetBytes(($secrets|ConvertTo-Json -Compress));$entropy=[Text.Encoding]::UTF8.GetBytes('synthetic-runtime-test')
    try{
        $encrypted=[Security.Cryptography.ProtectedData]::Protect($plain,$entropy,[Security.Cryptography.DataProtectionScope]::LocalMachine)
        [IO.File]::WriteAllBytes($path,$encrypted);Protect-RuntimePath $path;Assert-RuntimePrivateAcl $path
        $roundtrip=[Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($path),$entropy,[Security.Cryptography.DataProtectionScope]::LocalMachine)
        try{Require (Test-RuntimeSecretEqual $secrets ([Text.Encoding]::UTF8.GetString($roundtrip)|ConvertFrom-Json)) 'Synthetic stable-value roundtrip failed.'}finally{[Array]::Clear($roundtrip,0,$roundtrip.Length)}
        # Evaluate an isolated descriptor instead of installing a foreign grant on MAIN.
        $acl=Get-Acl -LiteralPath $path
        $foreign=New-Object Security.AccessControl.FileSystemAccessRule((New-Object Security.Principal.SecurityIdentifier('S-1-1-0')),'Read','Allow')
        $bad=[pscustomobject]@{Owner=$acl.Owner;AreAccessRulesProtected=$true;Access=@($acl.Access)+@($foreign)}
        Reject {Assert-RuntimePrivateDescriptor $bad (Get-RuntimeSid)}
        $bad.Access=$acl.Access;$bad.AreAccessRulesProtected=$false;Reject {Assert-RuntimePrivateDescriptor $bad (Get-RuntimeSid)}
    }finally{[Array]::Clear($plain,0,$plain.Length);if(Test-Path -LiteralPath $path){Remove-Item -LiteralPath $path};Remove-Item -LiteralPath $folder}
}
Check 'actual in-memory S4U boot definition satisfies contract without registering a task' {
    $cfg=[pscustomobject]@{deploymentId='startertown-note-stage5';ownerSid=(Get-RuntimeSid);bundleId=('A'*64);launchPolicy=[pscustomobject]@{logonType='S4U';secretScope='LocalMachine'};startup=[pscustomobject]@{id=('2'*32)}}
    $spec=New-RuntimeStartupSpec $cfg 'C:\stage5-state\runtime.json' $RuntimeDirectory
    $actionSpec=New-ScheduledTaskAction -Execute $spec.executable -Argument $spec.arguments -WorkingDirectory $spec.workingDirectory
    $principal=New-ScheduledTaskPrincipal -UserId $spec.ownerSid -LogonType S4U -RunLevel Limited
    $settings=New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -Hidden
    $definition=New-ScheduledTask -Action $actionSpec -Principal $principal -Settings $settings -Trigger (New-ScheduledTaskTrigger -AtStartup) -Description $spec.description
    $task=[pscustomobject]@{TaskName=$spec.name;TaskPath=$spec.taskPath;Description=$definition.Description;Actions=$definition.Actions;Principal=$definition.Principal;Settings=$definition.Settings;Triggers=$definition.Triggers}
    Assert-RuntimeTask $task $spec
}
Check 'start quiescence excludes only the currently validated supervisor and refuses active component tasks' {
    $cfg=[pscustomobject]@{deploymentId='startertown-note-stage5';ownerSid='S-1-5-21-1-2-3-1001';bundleId=('A'*64);stateRoot=(Join-Path ([IO.Path]::GetTempPath()) ('stage5-uncreated-'+[Guid]::NewGuid().ToString('N')));zones=@([pscustomobject]@{name='StarterTown'});launchPolicy=[pscustomobject]@{logonType='S4U';secretScope='LocalMachine'};startup=[pscustomobject]@{id=('2'*32)}}
    $cfgPath=Join-Path $cfg.stateRoot 'runtime.json'
    $spec=New-RuntimeStartupSpec $cfg $cfgPath $RuntimeDirectory
    $taskFixture=New-UnitTask $spec;$taskFixture.Principal.LogonType=2
    $taskFixture.Triggers=@([pscustomobject]@{CimClass=[pscustomobject]@{CimClassName='MSFT_TaskBootTrigger'};Enabled=$true;StartBoundary=$null;EndBoundary=$null;Delay=$null;ExecutionTimeLimit=$null;Repetition=$null})
    $probeFixture=[pscustomobject]@{TaskName='SeamlessMMO-Stage5-S4U-Probe-2c01fd1d910e419aba1e0e59355a799c';Description='Read-only Stage5 S4U capability probe; owner=synthetic; probe=synthetic; scriptSha256=synthetic';State=4}
    function Get-ScheduledTask { [CmdletBinding()]param($TaskPath);@($taskFixture,$probeFixture) }
    $script:supervisorValidated=$false
    function Assert-RuntimeSupervisorInvocation($Config,$Spec){Require ($Spec.name -eq $taskFixture.TaskName) 'Wrong supervisor bypass.';$script:supervisorValidated=$true}
    Reject {Assert-RuntimeQuiescent $cfg $cfgPath}
    Assert-RuntimeQuiescent $cfg $cfgPath -AllowCurrentSupervisor
    Require $script:supervisorValidated 'Supervisor exclusion skipped actual identity validation.'
    $componentSpec=New-RuntimeTaskSpec $cfg $cfgPath 'Auth' ('1'*32) $RuntimeDirectory
    $taskFixture=New-UnitTask $componentSpec;$taskFixture.Principal.LogonType=2
    Reject {Assert-RuntimeQuiescent $cfg $cfgPath -AllowCurrentSupervisor}
}
Check 'old manual policy remains unchanged; partial scope or privilege selection fails closed' {
    $cfg=[pscustomobject]@{}
    Require ((Get-RuntimeLaunchPolicy $cfg).logonType -eq 'Interactive') 'Manual default changed.'
    $cfg|Add-Member launchPolicy ([pscustomobject]@{logonType='S4U';secretScope='CurrentUser'})
    Reject {Get-RuntimeLaunchPolicy $cfg}
    $cfg.launchPolicy.secretScope='LocalMachine';Require ((Get-RuntimeLaunchPolicy $cfg).secretFile -eq 'private/credentials.machine.dpapi') 'Machine file mismatch.'
    $cfg.launchPolicy.logonType='Password';Reject {Get-RuntimeLaunchPolicy $cfg}
}
Check 'non-JSON S4U probe namespace is unrelated even when active' {
    $cfg=[pscustomobject]@{deploymentId='startertown-note-stage5';ownerSid='S-1-5-21-1-2-3-1001'}
    foreach($id in @('2c01fd1d910e419aba1e0e59355a799c','12a2064ff5c544bebed295236b0a59dd')){
        $task=[pscustomobject]@{TaskName=('SeamlessMMO-Stage5-S4U-Probe-'+$id);Description='Read-only Stage5 S4U capability probe; owner=synthetic; probe=synthetic';State=4}
        Require ($null -eq (Get-RuntimeOwnedTaskMetadata $task $cfg 'C:\stage5-state\runtime.json')) 'Probe was claimed as runtime.'
    }
}
Check 'manual S4U components and boot supervisors are classified separately' {
    $cfg=[pscustomobject]@{deploymentId='startertown-note-stage5';ownerSid='S-1-5-21-1-2-3-1001';bundleId=('A'*64)}
    $path='C:\stage5-state\runtime.json'
    $manual=New-RuntimeTaskSpec $cfg $path 'Auth' ('1'*32) $RuntimeDirectory
    Require ((Get-RuntimeOwnedTaskMetadata (New-UnitTask $manual) $cfg $path).kind -eq 'component') 'Manual component classification failed.'
    $cfg|Add-Member launchPolicy ([pscustomobject]@{logonType='S4U';secretScope='LocalMachine'})
    $cfg|Add-Member startup ([pscustomobject]@{id=('2'*32)})
    $component=New-RuntimeTaskSpec $cfg $path 'StarterTownSouth' ('1'*32) $RuntimeDirectory
    Require ((Get-RuntimeOwnedTaskMetadata (New-UnitTask $component) $cfg $path).kind -eq 'component') 'S4U component classification failed.'
    $supervisor=New-RuntimeStartupSpec $cfg $path $RuntimeDirectory
    Require ((Get-RuntimeOwnedTaskMetadata (New-UnitTask $supervisor) $cfg $path).kind -eq 'supervisor') 'Boot supervisor classification failed.'
}
Check 'owned JSON metadata cannot claim an unknown task namespace' {
    $cfg=[pscustomobject]@{deploymentId='startertown-note-stage5';ownerSid='S-1-5-21-1-2-3-1001';bundleId=('A'*64)}
    $path='C:\stage5-state\runtime.json';$spec=New-RuntimeTaskSpec $cfg $path 'Auth' ('1'*32) $RuntimeDirectory
    $task=New-UnitTask $spec;$task.TaskName='Other-Unknown-Task';Reject {Get-RuntimeOwnedTaskMetadata $task $cfg $path}
    $task.TaskName='SeamlessMMO-Stage5-S4U-Probe-'+('1'*32);Reject {Get-RuntimeOwnedTaskMetadata $task $cfg $path}
}
Check 'regular runtime namespaces reject non-JSON null and missing ownership fields under StrictMode' {
    $cfg=[pscustomobject]@{deploymentId='startertown-note-stage5';ownerSid='S-1-5-21-1-2-3-1001';bundleId=('A'*64)}
    $path='C:\stage5-state\runtime.json';$spec=New-RuntimeTaskSpec $cfg $path 'Auth' ('1'*32) $RuntimeDirectory
    $task=New-UnitTask $spec;$task.Description='not-json';Reject {Get-RuntimeOwnedTaskMetadata $task $cfg $path}
    $task.Description='null';Reject {Get-RuntimeOwnedTaskMetadata $task $cfg $path}
    foreach($name in @('deploymentId','ownerSid','configPath')){
        $metadata=$spec.description|ConvertFrom-Json;$metadata.PSObject.Properties.Remove($name);$task.Description=$metadata|ConvertTo-Json -Compress
        Reject {Get-RuntimeOwnedTaskMetadata $task $cfg $path}
    }
}
Check 'complete foreign deployment SID or config metadata stays outside this launcher' {
    $cfg=[pscustomobject]@{deploymentId='startertown-note-stage5';ownerSid='S-1-5-21-1-2-3-1001';bundleId=('A'*64)}
    $path='C:\stage5-state\runtime.json';$spec=New-RuntimeTaskSpec $cfg $path 'Auth' ('1'*32) $RuntimeDirectory
    foreach($name in @('deploymentId','ownerSid','configPath')){
        $metadata=$spec.description|ConvertFrom-Json;$metadata.$name='foreign-identity';$task=New-UnitTask $spec;$task.Description=$metadata|ConvertTo-Json -Compress
        Require ($null -eq (Get-RuntimeOwnedTaskMetadata $task $cfg $path)) 'Foreign deployment task was claimed.'
    }
}
Check 'migration requires all eleven unchanged nonempty typed values, without hashes of secret values' {
    $other=$secrets|ConvertTo-Json|ConvertFrom-Json
    Require (Test-RuntimeSecretEqual $secrets $other) 'Equal stable values rejected.'
    $other.Postgres='changed';Require (-not(Test-RuntimeSecretEqual $secrets $other)) 'Changed DB password accepted.'
    $other.Postgres=$secrets.Postgres;$other|Add-Member foreign 'extra';Require (-not(Test-RuntimeSecretEqual $secrets $other)) 'Extra value accepted.'
    $other.PSObject.Properties.Remove('foreign');$other.Server='';Require (-not(Test-RuntimeSecretEqual $secrets $other)) 'Empty value accepted.'
}
Check 'stale record requires exact UTC seven-digit timestamps for both child and host before OS boot' {
    $boot=[DateTime]::Parse('2026-10-01T01:00:00.0000000Z').ToUniversalTime()
    $record=[pscustomobject]@{startUtc='2026-10-01T00:00:00.0000000Z';hostStartUtc='2026-10-01T00:00:01.0000000Z'}
    Require (Test-RuntimeRecordBeforeOsBoot $record $boot) 'Old OS record rejected.'
    $record.hostStartUtc='2026-10-01T01:00:00.0000000Z';Require (-not(Test-RuntimeRecordBeforeOsBoot $record $boot)) 'Current host archived.'
    $record.hostStartUtc='2026-10-01T00:00:01+00:00';Require (-not(Test-RuntimeRecordBeforeOsBoot $record $boot)) 'Ambiguous timestamp accepted.'
    $record.PSObject.Properties.Remove('hostStartUtc');Require (-not(Test-RuntimeRecordBeforeOsBoot $record $boot)) 'Missing host timestamp accepted.'
}
Check 'S4U child principal and namespace are explicit and never interchangeable with manual tasks' {
    $cfg=[pscustomobject]@{deploymentId='startertown-note-stage5';ownerSid='S-1-5-21-1-2-3-1001';bundleId=('A'*64);launchPolicy=[pscustomobject]@{logonType='S4U';secretScope='LocalMachine'}}
    $spec=New-RuntimeTaskSpec $cfg 'C:\stage5-state\runtime.json' 'Auth' ('1'*32) $RuntimeDirectory
    Require ($spec.name -like 'SeamlessMMO-stage5-s4u-*' -and $spec.description -match 'LocalMachine') 'S4U identity absent.'
    $task=New-UnitTask $spec;Reject {Assert-RuntimeTask $task $spec}
    $task.Principal.LogonType=2;Assert-RuntimeTask $task $spec
    $task.Settings.Enabled=$false;Reject {Assert-RuntimeTask $task $spec};Assert-RuntimeTask $task $spec -AllowDisabled
}
Check 'startup accepts exactly one boot trigger and rejects logon, repetition, owner, action and policy substitutions' {
    $cfg=[pscustomobject]@{deploymentId='startertown-note-stage5';ownerSid='S-1-5-21-1-2-3-1001';bundleId=('A'*64);launchPolicy=[pscustomobject]@{logonType='S4U';secretScope='LocalMachine'};startup=[pscustomobject]@{id=('2'*32)}}
    $spec=New-RuntimeStartupSpec $cfg 'C:\stage5-state\runtime.json' $RuntimeDirectory
    $task=New-UnitTask $spec;$task.Principal.LogonType=2
    $trigger=[pscustomobject]@{CimClass=[pscustomobject]@{CimClassName='MSFT_TaskBootTrigger'};Enabled=$true;StartBoundary=$null;EndBoundary=$null;Delay=$null;ExecutionTimeLimit=$null;Repetition=$null}
    $task.Triggers=@($trigger);Assert-RuntimeTask $task $spec
    $task.Triggers=@($trigger,$trigger);Reject {Assert-RuntimeTask $task $spec}
    $task.Triggers=@($trigger);$trigger.CimClass.CimClassName='MSFT_TaskLogonTrigger';Reject {Assert-RuntimeTask $task $spec}
    $trigger.CimClass.CimClassName='MSFT_TaskBootTrigger';$trigger.Repetition=[pscustomobject]@{Interval='PT1M';Duration=$null;StopAtDurationEnd=$false};Reject {Assert-RuntimeTask $task $spec}
    $trigger.Repetition=$null;$trigger.Delay='PT1M';Reject {Assert-RuntimeTask $task $spec}
    $trigger.Delay=$null;$task.Principal.UserId='S-1-5-18';Reject {Assert-RuntimeTask $task $spec}
    $task.Principal.UserId=$spec.ownerSid;$task.Actions[0].Arguments+=' other';Reject {Assert-RuntimeTask $task $spec}
}
$tokens=$null;$errors=$null;$parse=@(Get-ChildItem -LiteralPath $RuntimeDirectory -Filter *.ps1|ForEach-Object{[void][Management.Automation.Language.Parser]::ParseFile($_.FullName,[ref]$tokens,[ref]$errors);@{file=$_.Name;errorCount=@($errors).Count}})
$report=@{capturedUtc=[DateTime]::UtcNow.ToString('o');host=$env:COMPUTERNAME;powerShell=$PSVersionTable.PSVersion.ToString();loadMode=$(if($LoadAsText){'pure helper text; file execution not verified'}else{'file'});checks=$results;parser=$parse;passed=(@($results|Where-Object passed -eq $false).Count -eq 0 -and @($parse|Where-Object errorCount -gt 0).Count -eq 0);runtimeStarted=$false;dockerStarted=$false;remoteConnected=$false;realCredentialsRead=$false;scheduledTasksRegisteredStartedOrStopped=$false;namedPipesConnected=$false;testsUseSyntheticValues=$true}
Write-RuntimeJson (Join-Path $OutputDirectory 'pure-validation.json') $report
$report|ConvertTo-Json -Depth 10
if(-not $report.passed){exit 1}
