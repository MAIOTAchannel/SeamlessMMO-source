[CmdletBinding()]
param([switch]$SkipBuild,[string]$ArtifactRoot,[string]$ResultPath)

# Production remote-progress acceptance: never uses GatewayLegacyProofServer or legacy progress settings.
$ErrorActionPreference = 'Stop'
$projectRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$v2SkipBuild=$SkipBuild;$v2ArtifactRoot=$ArtifactRoot;$v2ResultPath=$ResultPath
. (Join-Path $PSScriptRoot 'lib\adventure-e2e-functions.ps1')
$SkipBuild=$v2SkipBuild;$ArtifactRoot=$v2ArtifactRoot;$ResultPath=$v2ResultPath
$projectRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$unityOutputBase = Join-Path $projectRoot 'outputs\adventure-vs00'
$artifactBase = if ([string]::IsNullOrWhiteSpace($ArtifactRoot)) { Join-Path $projectRoot 'outputs\adventure-v2-e2e' } else { [IO.Path]::GetFullPath($ArtifactRoot,$projectRoot) }
$runId=[Guid]::NewGuid().ToString('N');$runRoot=Join-Path $artifactBase (Join-Path 'runs' $runId)
$started=[Collections.Generic.List[Diagnostics.Process]]::new();$containers=[Collections.Generic.List[string]]::new()

if(-not ('Vs00V2Output' -as [type])) { Add-Type -TypeDefinition @"
using System;using System.Diagnostics;using System.IO;
public static class Vs00V2Output {
 public static void Attach(Process p,string l,string o,string e,string[] r) {
  p.OutputDataReceived+=delegate(object s,DataReceivedEventArgs a){if(a.Data!=null)W(Console.Out,o,l,a.Data,r);};
  p.ErrorDataReceived+=delegate(object s,DataReceivedEventArgs a){if(a.Data!=null)W(Console.Error,e,l,a.Data,r);};
 }
 static void W(TextWriter c,string p,string l,string v,string[] r) { string s=v;if(r!=null)foreach(string x in r)if(!String.IsNullOrEmpty(x))s=s.Replace(x,"[redacted]");try{c.WriteLine("["+l+"] "+s);}catch{}try{File.AppendAllText(p,s+Environment.NewLine);}catch{} }
}
"@ }
function Under([string]$path,[string]$root){$f=[IO.Path]::GetFullPath($path);$r=[IO.Path]::GetFullPath($root).TrimEnd('\','/');$f.StartsWith($r+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)}
function ChildEnv([hashtable]$add) {
    # Start from a narrow OS-runtime allowlist; app, control-panel, and Seamless variables never leak into children.
    $r=@{}
    foreach($name in @('PATH','PATHEXT','SystemRoot','WINDIR','TEMP','TMP','USERPROFILE','APPDATA','LOCALAPPDATA','PROGRAMDATA','PROGRAMFILES','ProgramFiles(x86)','ComSpec','NUMBER_OF_PROCESSORS','PROCESSOR_ARCHITECTURE')) {
        $value=[Environment]::GetEnvironmentVariable($name)
        if(-not [string]::IsNullOrWhiteSpace($value)){$r[$name]=$value}
    }
    foreach($e in $add.GetEnumerator()){$r[[string]$e.Key]=[string]$e.Value}
    return $r
}
function StartOwned([string]$name,[string]$file,[string[]]$arguments,[hashtable]$env,[string[]]$redactions) {
    $i=[Diagnostics.ProcessStartInfo]::new()
    $i.FileName=$file;$i.WorkingDirectory=$runRoot;$i.UseShellExecute=$false;$i.CreateNoWindow=$true
    $i.RedirectStandardOutput=$true;$i.RedirectStandardError=$true;$i.Environment.Clear()
    foreach($a in $arguments){[void]$i.ArgumentList.Add($a)}
    foreach($e in (ChildEnv $env).GetEnumerator()){$i.Environment[$e.Key]=[string]$e.Value}
    $p=[Diagnostics.Process]::new();$p.StartInfo=$i
    [Vs00V2Output]::Attach($p,$name,(Join-Path $runRoot "$name.stdout.log"),(Join-Path $runRoot "$name.stderr.log"),$redactions)
    if(-not$p.Start()){throw "Cannot start $name"}
    [void]$p.BeginOutputReadLine();[void]$p.BeginErrorReadLine();$started.Add($p)
    return $p
}
function WaitTcp([int]$port,[int]$seconds=45){$d=[DateTime]::UtcNow.AddSeconds($seconds);while([DateTime]::UtcNow-lt$d){try{$c=[Net.Sockets.TcpClient]::new();$c.Connect([Net.IPAddress]::Loopback,$port);$c.Dispose();return}catch{Start-Sleep -Milliseconds 150}};throw "Timed out: $port"}
function WaitProgress([string]$address,[string]$secret){$c=[Net.Http.HttpClient]::new();$c.DefaultRequestHeaders.Add('X-Progress-Secret',$secret);try{$d=[DateTime]::UtcNow.AddSeconds(60);while([DateTime]::UtcNow-lt$d){try{$r=$c.GetAsync("$address/health").GetAwaiter().GetResult();if($r.IsSuccessStatusCode){$r.Dispose();return};$r.Dispose()}catch{};Start-Sleep -Milliseconds 200}}finally{$c.Dispose()};throw 'Progress health did not authenticate.'}
function Migration([string]$dll,[string[]]$arguments,[string]$conn,[string[]]$redactions){$p=StartOwned 'ProgressSchemaMigration' 'dotnet' (@('exec',$dll)+$arguments) @{PROGRESS_POSTGRES_CONNECTION_STRING=$conn} $redactions;if(-not$p.WaitForExit(60000)-or$p.ExitCode-ne0){throw "Migration failed: $($arguments -join ' ')"}}
function WaitZones([string]$address,[int]$villagePort,[int]$grasslandPort) {
    $deadline=[DateTime]::UtcNow.AddSeconds(60)
    while([DateTime]::UtcNow -lt $deadline) {
        try {
            $snapshot=Invoke-RestMethod -Uri "$address/api/zones" -TimeoutSec 3
            $servers=@($snapshot.zones | ForEach-Object {$_.servers} | Where-Object {$_.expiresInSec -gt 0})
            $v=@($servers | Where-Object {$_.runtimeZoneId -eq 11 -and $_.zoneName -eq 'AdventureTrailVillage' -and $_.port -eq $villagePort})
            $g=@($servers | Where-Object {$_.runtimeZoneId -eq 12 -and $_.zoneName -eq 'AdventureTrailGrassland' -and $_.port -eq $grasslandPort})
            $gatewayLog=Join-Path $runRoot 'GatewayRemote.stdout.log'
            $registered=$false
            if(Test-Path -LiteralPath $gatewayLog) {
                $log=Get-Content -Raw -LiteralPath $gatewayLog
                $registered=$log -match 'Zone registered: zone=11, name=AdventureTrailVillage,' -and
                    $log -match 'Zone registered: zone=12, name=AdventureTrailGrassland,'
            }
            if($v.Count -eq 1 -and $g.Count -eq 1 -and $registered) { return }
        } catch {}
        Start-Sleep -Milliseconds 250
    }
    throw 'Timed out waiting for both owned runtime zones and Gateway registrations.'
}
function Psql([string]$container,[string]$sql) {
    $i=[Diagnostics.ProcessStartInfo]::new()
    $i.FileName='docker';$i.UseShellExecute=$false;$i.CreateNoWindow=$true
    $i.RedirectStandardInput=$true;$i.RedirectStandardOutput=$true;$i.RedirectStandardError=$true
    $i.Environment.Clear()
    foreach($e in (ChildEnv @{}).GetEnumerator()) { $i.Environment[$e.Key]=[string]$e.Value }
    foreach($a in @('exec','-i',$container,'psql','-U','v2','-d','seamless','-v','ON_ERROR_STOP=1')) { [void]$i.ArgumentList.Add($a) }
    $p=[Diagnostics.Process]::Start($i)
    try {
        $stdout=$p.StandardOutput.ReadToEndAsync();$stderr=$p.StandardError.ReadToEndAsync()
        $p.StandardInput.Write($sql);$p.StandardInput.Close()
        if(-not $p.WaitForExit(3000)) { throw 'Owned PostgreSQL query timed out.' }
        [Threading.Tasks.Task]::WaitAll(@($stdout,$stderr))
        if($p.ExitCode -ne 0) { throw 'PostgreSQL query failed.' }
    } finally {
        if(-not $p.HasExited) { $p.Kill($true);[void]$p.WaitForExit(5000) }
        $p.Dispose()
    }
}
function WaitPostgres([string]$container){$deadline=[DateTime]::UtcNow.AddSeconds(30);while([DateTime]::UtcNow-lt$deadline){try{Psql $container 'SELECT 1;';return}catch{Start-Sleep -Milliseconds 250}};throw 'Owned PostgreSQL did not become query-ready.'}
function InitializeCanonical([string]$dll,[string]$conn,[string]$pg,[string[]]$redactions){Migration $dll @('apply') $conn $redactions;Psql $pg "UPDATE trade_proof.progress_cutover_state SET state='Ready',source_manifest_sha256=repeat('a',64) WHERE id=1;INSERT INTO trade_proof.progress_cutover_operation(id,operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256) VALUES(1,'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa','Completed',repeat('c',64),repeat('a',64),repeat('d',64)) ON CONFLICT(id)DO UPDATE SET phase='Completed',batch_manifest_sha256=excluded.batch_manifest_sha256;";Migration $dll @('apply','--to-version','2') $conn $redactions;Migration $dll @('apply','--to-version','3') $conn $redactions;Psql $pg "UPDATE trade_proof.guild_cutover_state SET state='Ready',operation_id='00000000-0000-0000-0000-000000000504',source_manifest_sha256=repeat('a',64),batch_manifest_sha256=repeat('a',64),started_at=clock_timestamp(),ready_at=clock_timestamp() WHERE id=1;";Migration $dll @('apply','--to-version','4') $conn $redactions;Migration $dll @('apply','--to-version','5') $conn $redactions;Migration $dll @('status','--expect-version','5') $conn $redactions}
function StopOwned{foreach($p in $started){try{if(-not$p.HasExited){$p.Kill($true);[void]$p.WaitForExit(5000)}}catch{}finally{$p.Dispose()}};foreach($n in $containers){try{&docker rm -f $n 2>$null|Out-Null}catch{}}}

try {
 New-Item -ItemType Directory -Force -Path $artifactBase|Out-Null;if(-not(Under $runRoot $artifactBase)-or(Test-Path $runRoot)){throw 'Unsafe V2 evidence root.'};New-Item -ItemType Directory -Path $runRoot,(Join-Path $runRoot 'outbox\village'),(Join-Path $runRoot 'outbox\grassland')|Out-Null
 $identity=Get-ContentIdentity;$script:outputBase=$unityOutputBase;$buildRoot=if($SkipBuild){Get-MatchingBuildRoot $identity}else{$null};if($SkipBuild-and$null-eq$buildRoot){throw 'SkipBuild requires a current stamped Unity build.'};if($null-eq$buildRoot){$buildRoot=Join-Path $unityOutputBase (Join-Path 'builds' $runId);$settings=New-UnitySettingsSnapshots;Invoke-UnityBuildAndWait $buildRoot (Join-Path $runRoot 'build-unity.log');if(-not(Restore-ExpectedUnitySettingsNormalizations $settings)){throw 'Unity project settings could not be restored after V2 build.'};$after=Get-ContentIdentity;if($after.Head-ne$identity.Head-or$after.ContentHash-ne$identity.ContentHash){throw 'Source changed during Unity build.'};[pscustomobject]@{Head=$identity.Head;ContentHash=$identity.ContentHash;BuiltUtc=[DateTime]::UtcNow.ToString('O')}|ConvertTo-Json|Set-Content (Join-Path $buildRoot 'vs00-build-stamp.json') -Encoding utf8NoBOM}
 if($null-eq(Get-Command docker -ErrorAction SilentlyContinue)){throw 'Docker is required.'}
 $backend=Join-Path $runRoot 'backend';$builds=@{Auth=@{P='backend\gateway\AuthServer\AuthServer.csproj';D='AuthServer.dll'};ZM=@{P='backend\gateway\ZoneManagerServer\ZoneManagerServer.csproj';D='ZoneManagerServer.dll'};Progress=@{P='backend\gateway\ProgressServer\ProgressServer.csproj';D='ProgressServer.dll'};Migration=@{P='backend\gateway\ProgressSchemaMigration\ProgressSchemaMigration.csproj';D='ProgressSchemaMigration.dll'};Gateway=@{P='backend\gateway\GatewayServer\GatewayServer.csproj';D='GatewayServer.dll'}};foreach($n in $builds.Keys){$b=$builds[$n];$b.O=Join-Path $backend $n;&dotnet build (Join-Path $projectRoot $b.P) -c Release -o $b.O --nologo;if($LASTEXITCODE-ne0){throw "Backend build failed: $n"};$b.Path=Join-Path $b.O $b.D}
 $clientExe=Join-Path $buildRoot 'Client\MmoClient.exe';$villageExe=Join-Path $buildRoot 'Server\AdventureTrailVillage\ZoneServer.exe';$grasslandExe=Join-Path $buildRoot 'Server\AdventureTrailGrassland\ZoneServer.exe';foreach($f in @($clientExe,$villageExe,$grasslandExe)+@($builds.Values|ForEach-Object{$_.Path})){if(-not(Test-Path $f)){throw "Missing output: $f"}}
 $authPort=Get-FreeTcpPort;$zmPort=Get-FreeTcpPort;$progressPort=Get-FreeTcpPort;$gatewayPort=Get-FreeUdpPort;$zonePort=Get-FreeUdpPort;$metricsPort=Get-FreeTcpPort;$villagePort=Get-FreeUdpPort;$grasslandPort=Get-FreeUdpPort;$redisPort=Get-FreeTcpPort;$pgPort=Get-FreeTcpPort;$allocatedPorts=@($authPort,$zmPort,$progressPort,$gatewayPort,$zonePort,$metricsPort,$villagePort,$grasslandPort,$redisPort,$pgPort);if(@($allocatedPorts|Select-Object -Unique).Count -ne $allocatedPorts.Count){throw 'Refusing protocol-port collision in V2 allocation.'};$s=[Guid]::NewGuid().ToString('N');$redis="seamless-v2-e2e-redis-$s";$pg="seamless-v2-e2e-postgres-$s";$containers.Add($redis);$containers.Add($pg)
 $token="v2-token-$([Guid]::NewGuid().ToString('N'))";$server="v2-server-$([Guid]::NewGuid().ToString('N'))";$key="v2-key-$([Guid]::NewGuid().ToString('N'))";$progressSecret="v2-progress-$([Guid]::NewGuid().ToString('N'))";$active="v2-active-$([Guid]::NewGuid().ToString('N'))";$recovery="v2-recovery-$([Guid]::NewGuid().ToString('N'))";$validator="v2-validator-$([Guid]::NewGuid().ToString('N'))";$handoff=[Convert]::ToBase64String([Guid]::NewGuid().ToByteArray()+[Guid]::NewGuid().ToByteArray());$pgPassword=[Guid]::NewGuid().ToString('N');$password=[Guid]::NewGuid().ToString('N');$user="v2_$($s.Substring(0,12))";$redactions=@($token,$server,$key,$progressSecret,$active,$recovery,$validator,$handoff,$pgPassword,$password);$conn="Host=127.0.0.1;Port=$pgPort;Database=seamless;Username=v2;Password=$pgPassword";$zmAddress="http://127.0.0.1:$zmPort";$progressAddress="http://127.0.0.1:$progressPort";$prefix="v2-$s"
 # Start only run-labelled containers on loopback.
 [void](StartOwned 'Redis' 'docker' @('run','--rm','--name',$redis,'--label','seamless.e2e.owner=v2','--label',"seamless.e2e.run=$runId",'-p',"127.0.0.1:$($redisPort):6379",'redis:7.4-alpine') @{} $redactions)
 [void](StartOwned 'Postgres' 'docker' @('run','--rm','--name',$pg,'--label','seamless.e2e.owner=v2','--label',"seamless.e2e.run=$runId",'-e','POSTGRES_USER=v2','-e',"POSTGRES_PASSWORD=$pgPassword",'-e','POSTGRES_DB=seamless','-p',"127.0.0.1:$($pgPort):5432",'postgres:16-alpine') @{} $redactions)
 WaitTcp $redisPort
 WaitTcp $pgPort
 WaitPostgres $pg
 InitializeCanonical $builds.Migration.Path $conn $pg $redactions
 [void](StartOwned 'Auth' 'dotnet' @('exec',$builds.Auth.Path) @{AUTH_ENVIRONMENT='Production';AUTH_TLS_TERMINATED_BY_PROXY='true';AUTH_TOKEN_SECRET=$token;AUTH_DB_PATH=(Join-Path $runRoot 'auth.db');AUTH_PORT=$authPort} $redactions);WaitTcp $authPort
 [void](StartOwned 'ZoneManager' 'dotnet' @('exec',$builds.ZM.Path) @{ZONEMANAGER_GRPC_PORT=$zmPort;ZONE_REGISTRY_STORE='redis';ZONE_REGISTRY_REDIS_CONNECTION="127.0.0.1:$redisPort";ZONE_REGISTRY_PREFIX=$prefix;ZONEMANAGER_REQUIRE_RUNTIME_ZONE_ID='true';ZONE_OUTBOX_LEASE_ACTIVE_SECRET=$active;ZONE_OUTBOX_LEASE_RECOVERY_SECRET=$recovery;ZONE_OUTBOX_LEASE_VALIDATOR_SECRET=$validator} $redactions);WaitTcp $zmPort
 $catalog=@{PROGRESS_ITEM_CATALOG_PATH=(Join-Path $builds.Gateway.O 'items.json');PROGRESS_QUEST_CATALOG_PATH=(Join-Path $builds.Gateway.O 'quests.json');PROGRESS_SKILL_CATALOG_PATH=(Join-Path $builds.Gateway.O 'skills.json');PROGRESS_REWARD_CATALOG_PATH=(Join-Path $builds.Progress.O 'reward-catalog.json')};[void](StartOwned 'Progress' 'dotnet' @('exec',$builds.Progress.Path) (@{ASPNETCORE_URLS=$progressAddress;PROGRESS_RUNTIME_MODE='Canonical';PROGRESS_POSTGRES_CONNECTION_STRING=$conn;PROGRESS_SERVICE_SECRET=$progressSecret}+$catalog) $redactions);WaitProgress $progressAddress $progressSecret
 $gateway=@{GATEWAY_ENVIRONMENT='Production';GATEWAY_PROGRESS_MODE='remote';GATEWAY_ID="v2-gateway-$s";AUTH_TOKEN_SECRET=$token;GATEWAY_SERVER_SECRET=$server;GATEWAY_CONNECTION_KEY=$key;GATEWAY_UDP_PORT=$gatewayPort;GATEWAY_ZONE_UDP_PORT=$zonePort;GATEWAY_METRICS_PORT=$metricsPort;ZONEMANAGER_ADDRESS=$zmAddress;GATEWAY_REALTIME_STORE='redis';GATEWAY_REDIS_CONNECTION_STRING="127.0.0.1:$redisPort";GATEWAY_REDIS_PREFIX=$prefix;PROGRESS_SERVICE_ADDRESS=$progressAddress;PROGRESS_SERVICE_SECRET=$progressSecret;ZONE_OUTBOX_LEASE_VALIDATOR_SECRET=$validator;ZONE_TRANSFER_HANDOFF_SECRET=$handoff;GATEWAY_VS00_ENABLE_TEST_COMMANDS='true';ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS='2';GATEWAY_MAX_REGISTERED_ZONES='4';ITEM_CATALOG_PATH=(Join-Path $builds.Gateway.O 'items.json');QUEST_CATALOG_PATH=(Join-Path $builds.Gateway.O 'quests.json');SKILL_CATALOG_PATH=(Join-Path $builds.Gateway.O 'skills.json')};[void](StartOwned 'GatewayRemote' 'dotnet' @('exec',$builds.Gateway.Path) $gateway $redactions);WaitTcp $metricsPort
 $outbox=@{ZONE_OUTBOX_LEASE_ADDRESS=$zmAddress;ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL=$active;ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL=$recovery;ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS='2';ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS='4';ZONE_OUTBOX_MAX_PENDING_EVENTS='32';ZONE_OUTBOX_MAX_PENDING_PAYLOAD_BYTES='262144';ZONE_OUTBOX_MAX_OLDEST_AGE_SECONDS='300';ZONE_OUTBOX_MAX_JOURNAL_BYTES='1048576';GATEWAY_SERVER_SECRET=$server;GATEWAY_CONNECTION_KEY=$key;ZONEMANAGER_ADDRESS=$zmAddress;ZONE_TRANSFER_HANDOFF_SECRET=$handoff;SKILL_CATALOG_PATH=(Join-Path $builds.Gateway.O 'skills.json')};$v=$outbox.Clone()
 $v.ZONE_OUTBOX_STORAGE_ROOT=(Join-Path $runRoot 'outbox\village')
 $g=$outbox.Clone()
 $g.ZONE_OUTBOX_STORAGE_ROOT=(Join-Path $runRoot 'outbox\grassland');[void](StartOwned 'Village' $villageExe @('-batchmode','-nographics','-zonePort',$villagePort,'-zoneName','AdventureTrailVillage','-zoneIntId','11','-vs00EnableSelfDeathTest','-logFile',(Join-Path $runRoot 'village.log')) $v $redactions);[void](StartOwned 'Grassland' $grasslandExe @('-batchmode','-nographics','-zonePort',$grasslandPort,'-zoneName','AdventureTrailGrassland','-zoneIntId','12','-vs00EnableSelfDeathTest','-logFile',(Join-Path $runRoot 'grassland.log')) $g $redactions);WaitZones $zmAddress $villagePort $grasslandPort
 $result=if([string]::IsNullOrWhiteSpace($ResultPath)){Join-Path $artifactBase (Join-Path 'results' "adventure-v2-$runId.json")}else{[IO.Path]::GetFullPath($ResultPath,$projectRoot)};if(-not(Under $result $artifactBase)-or(Test-Path $result)){throw 'ResultPath must be new under ArtifactRoot.'};New-Item -ItemType Directory -Force -Path (Split-Path $result)|Out-Null;$client=StartOwned 'Client' $clientExe @('-batchmode','-nographics','-initialZoneName','AdventureTrailVillage','-vs00AdventureScenario','roundtrip-respawn','-vs00ResultJson',$result,'-vs00EnableSelfDeathTest','-vs00VillageZoneId','11','-vs00GrasslandZoneId','12','-logFile',(Join-Path $runRoot 'client.log')) @{SEAMLESS_AUTH_SERVER="http://127.0.0.1:$authPort";SEAMLESS_GATEWAY="127.0.0.1:$gatewayPort";GATEWAY_CONNECTION_KEY=$key;SEAMLESS_USERNAME=$user;SEAMLESS_PASSWORD=$password;SEAMLESS_AUTOLOGIN='true'} $redactions;$deadline=[DateTime]::UtcNow.AddSeconds(120);while(-not(Test-Path $result)-and[DateTime]::UtcNow-lt$deadline){if($client.HasExited){throw 'Client exited before V2 result.'};Start-Sleep -Milliseconds 250};if(-not(Test-Path $result)){throw 'Timed out waiting for V2 result.'};if(-not$client.WaitForExit(10000)){throw 'Client wrote V2 result but did not exit.'};if($client.ExitCode-ne0){throw "Client wrote V2 result but exited $($client.ExitCode)."};$scenario=Get-Content -Raw $result|ConvertFrom-Json;if(-not$scenario.Passed-or$scenario.DeathsPassed-ne2-or$scenario.ProgressSnapshots.Count-ne6){throw "V2 scenario assertions failed: $($scenario.Failure)"};$checkpointNames=@($scenario.ProgressSnapshots|ForEach-Object{$_.Checkpoint});$expectedCheckpoints=@('initial','grassland-after-transfer','grassland-after-death','village-after-roundtrip','village-before-death','village-after-death');if(($checkpointNames -join '|') -ne ($expectedCheckpoints -join '|')){throw 'V2 checkpoint sequence did not match the required remote roundtrip.'};$initialCheckpoint=$scenario.ProgressSnapshots[0];if($initialCheckpoint.ClientQuestDigest -notmatch '(^|\|)q_slime_hunt:1:' -or $initialCheckpoint.GatewayQuestDigest -notmatch '(^|\|)q_slime_hunt:1:'){throw 'V2 initial checkpoint did not prove q_slime_hunt acceptance in both Client and Gateway digests.'};if(@($scenario.ProgressSnapshots|Where-Object{-not $_.Passed}).Count-ne0-or@($scenario.EarlyDeathSnapshots|Where-Object{-not $_.UnderThreeSeconds-or-not $_.DeadOrPending}).Count-ne0){throw 'V2 checkpoints/death assertions failed.'};[pscustomobject]@{Passed=$true;Scenario='adventure-v2-remote-roundtrip-respawn';SourceHead=$identity.Head;SourceContentHash=$identity.ContentHash;UnityBuildRoot=$buildRoot;BackendRoot=$backend;CompletedUtc=[DateTime]::UtcNow.ToString('O');ClientResult=$result;ProgressChecks=$scenario.ProgressSnapshots.Count;DeathsPassed=$scenario.DeathsPassed}|ConvertTo-Json|Set-Content (Join-Path $runRoot 'manifest.json') -Encoding utf8NoBOM
}finally{StopOwned;if(-not(Under $runRoot $artifactBase)){throw 'Refusing unsafe V2 cleanup.'}}
