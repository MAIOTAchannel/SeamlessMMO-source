#requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string]$UnityBuildRoot,[Parameter(Mandatory)][string]$RoutePath,[string]$ArtifactRoot='outputs/startertown-zone-stage3-20260929',[switch]$ReloginOnly)
$ErrorActionPreference='Stop'
$projectRoot=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $PSScriptRoot 'lib\adventure-e2e-functions.ps1')
$projectRoot=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$artifactBase=[IO.Path]::GetFullPath($ArtifactRoot,$projectRoot)
$runId=[Guid]::NewGuid().ToString('N');$runRoot=Join-Path $artifactBase "runs/$runId"
$started=[Collections.Generic.List[Diagnostics.Process]]::new();$containers=[Collections.Generic.List[string]]::new()
if(-not ('Vs00V2Output' -as [type])) { Add-Type -TypeDefinition @"
using System;using System.Diagnostics;using System.IO;
public static class Vs00V2Output {
 public static void Attach(Process p,string l,string o,string e,string[] r) {
  p.OutputDataReceived+=delegate(object s,DataReceivedEventArgs a){if(a.Data!=null)W(Console.Out,o,l,a.Data,r);};
  p.ErrorDataReceived+=delegate(object s,DataReceivedEventArgs a){if(a.Data!=null)W(Console.Error,e,l,a.Data,r);};
 }
 static void W(TextWriter c,string p,string l,string v,string[] r) { string s=v;if(r!=null)foreach(string x in r)if(!String.IsNullOrEmpty(x))s=s.Replace(x,"[redacted]");try{File.AppendAllText(p,s+Environment.NewLine);}catch{} }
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
function ReadSharedText([string]$path){
    $stream=[IO.FileStream]::new($path,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::ReadWrite)
    $reader=[IO.StreamReader]::new($stream)
    try{return $reader.ReadToEnd()}finally{$reader.Dispose()}
}
function WaitNormalRetirement($zones,[string]$zoneLog,[string]$gatewayLog,[string]$sessionId,[int]$previousLeaves){
    $escapedSession=[regex]::Escape($sessionId)
    $leavePattern='Client left: sessionId='+$escapedSession+','
    $completionPattern='(?m)^\[DBG-DISCONNECT\] RetirementCompleted session='+$escapedSession+' retirement=\S+ [^\r\n]*\brecoveryRequired=False ownershipLost=False\r?$'
    $deadline=[DateTime]::UtcNow.AddSeconds(15)
    while([DateTime]::UtcNow-lt$deadline){
        $leaves=[regex]::Matches((ReadSharedText $zoneLog),$leavePattern).Count
        if($leaves-gt$previousLeaves-and(ReadSharedText $gatewayLog)-match$completionPattern){
            $counts=@{}
            foreach($zone in $zones){
                $metrics=(Invoke-WebRequest -Uri "http://127.0.0.1:$($zone.MetricsPort)/metrics" -TimeoutSec 3).Content
                if($metrics-notmatch '(?m)^zoneserver_active_players (\d+)\s*$'){throw 'Missing disconnect player metric.'}
                $counts[$zone.Name]=[int]$Matches[1]
            }
            if(@($counts.Values|Where-Object{$_-ne0}).Count-eq0){
                return [pscustomobject]@{sessionId=$sessionId;zoneLeaveCount=$leaves;gatewayRetirementCompleted=$true;counts=$counts}
            }
        }
        Start-Sleep -Milliseconds 200
    }
    throw "Normal disconnect did not retire session $sessionId and clear all Zone players."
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
    New-Item -ItemType Directory -Force -Path $artifactBase | Out-Null
    if (-not (Under $runRoot $artifactBase) -or (Test-Path $runRoot)) { throw 'Unsafe evidence root.' }
    New-Item -ItemType Directory -Path $runRoot | Out-Null
    $buildRoot = [IO.Path]::GetFullPath($UnityBuildRoot, $projectRoot)
    $routes = [IO.Path]::GetFullPath($RoutePath, $projectRoot)
    $profilePath = Join-Path $projectRoot 'unity/Assets/_Server/Scenes/StarterTownZones/startertown-zone-stage3-installation.json'
    $profile = Get-Content -Raw $profilePath | ConvertFrom-Json
    if (-not $profile.launchEnabled -or -not $profile.runtimeEnabled -or $profile.zones.Count -ne 4) { throw 'Active stage3 profile required.' }
    $backend=Join-Path $runRoot 'backend'
    $builds=@{Auth=@{P='backend/gateway/AuthServer/AuthServer.csproj';D='AuthServer.dll'};ZM=@{P='backend/gateway/ZoneManagerServer/ZoneManagerServer.csproj';D='ZoneManagerServer.dll'};Progress=@{P='backend/gateway/ProgressServer/ProgressServer.csproj';D='ProgressServer.dll'};Migration=@{P='backend/gateway/ProgressSchemaMigration/ProgressSchemaMigration.csproj';D='ProgressSchemaMigration.dll'};Gateway=@{P='backend/gateway/GatewayServer/GatewayServer.csproj';D='GatewayServer.dll'}}
    foreach($n in $builds.Keys){$b=$builds[$n];$b.O=Join-Path $backend $n;&dotnet build (Join-Path $projectRoot $b.P) -c Release -o $b.O --nologo;if($LASTEXITCODE-ne0){throw "Backend build failed: $n"};$b.Path=Join-Path $b.O $b.D}
    $clientExe=Join-Path $buildRoot 'Client/MmoClient.exe'
    $zones=@($profile.zones | ForEach-Object {
        $base=[IO.Path]::GetFileNameWithoutExtension($_.scenePath)
        [pscustomobject]@{Name=$_.logicalName;Id=[int]$_.runtimeZoneIntId;Exe=(Join-Path $buildRoot "Server/$base/ZoneServer.exe");Port=(Get-FreeUdpPort);MetricsPort=(Get-FreeTcpPort)}
    })
    foreach($f in @($clientExe,$routes)+@($zones.Exe)) { if(-not(Test-Path $f)) {throw "Missing artifact: $f"} }
    $buildStamp=Get-Content -Raw (Join-Path $buildRoot 'stage3-build-stamp.json')|ConvertFrom-Json
    if($buildStamp.schemaVersion-ne1){throw 'Unsupported build stamp.'}
    $buildResult=Get-Content -Raw (Join-Path $buildRoot 'stage3-build-result.json')|ConvertFrom-Json
    if($buildResult.success-ne$true-or@($buildResult.build.reports).Count-ne5-or
        @($buildResult.build.reports|Where-Object{$_.result-ne'Succeeded'-or$_.totalErrors-ne0}).Count-ne0){throw 'Five successful current Unity builds required.'}
    if($buildStamp.sourcesUnchanged-ne$true-or
        (($buildStamp.sources|ConvertTo-Json -Depth 4 -Compress)-ne($buildStamp.sourcesAfterBuild|ConvertTo-Json -Depth 4 -Compress))){throw 'Source changed during build.'}
    foreach($zone in $profile.zones){
        $reports=@($buildResult.build.reports|Where-Object{$_.name-eq$zone.logicalName-and$_.isServer-eq$true})
        if($reports.Count-ne1-or@($reports[0].scenes).Count-ne1-or$reports[0].scenes[0]-ne$zone.scenePath){throw "Incorrect server build: $($zone.logicalName)"}
    }
    $clientReports=@($buildResult.build.reports|Where-Object{$_.name-eq'StarterTownClient'-and$_.isServer-eq$false})
    if($clientReports.Count-ne1-or'unity/'+$clientReports[0].scenes[-1]-ne'unity/Assets/_Client/Scenes/StarterTown/StarterTown.unity'){throw 'Incorrect client build.'}
    $requiredSources=@(
        'unity/Assets/_Client/Scripts/Debug/StarterTownStage3ScenarioRunner.cs',
        'unity/Assets/_Server/Scripts/StarterTownZoneRouter.cs',
        'unity/Assets/_Server/Scripts/StarterTownEnemyOwnershipGuard.cs',
        'unity/Assets/Editor/StarterTownZones/StarterTownZoneStage3Installer.cs',
        'unity/Assets/Editor/AdminEnemyCatalogBuilder.cs',
        'unity/Assets/_Shared/Resources/Admin/WorldScenes.asset',
        'unity/Assets/_Client/Scenes/StarterTown/StarterTown.unity',
        'unity/Assets/_Server/Scenes/StarterTownZones/startertown-zone-stage3-installation.json'
    )+@($profile.zones|ForEach-Object{'unity/'+$_.scenePath})
    foreach($required in $requiredSources){if(@($buildStamp.sources|Where-Object{$_.path-eq$required}).Count-ne1){throw "Missing required build source: $required"}}
    foreach($source in $buildStamp.sources){
        if(-not(Under (Join-Path $projectRoot $source.path) $projectRoot)){throw 'Invalid source stamp path.'}
        if((Get-FileHash (Join-Path $projectRoot $source.path) -Algorithm SHA256).Hash-ne$source.sha256){throw "Build source changed: $($source.path)"}
    }
    $runtimePaths=@(Get-ChildItem (Join-Path $projectRoot 'unity/Assets') -Recurse -File|Where-Object{
        $_.Extension-eq'.asmdef'-or($_.Extension-eq'.cs'-and$_.FullName.Replace('\','/')-notmatch'/Editor/')
    }|ForEach-Object{[IO.Path]::GetRelativePath($projectRoot,$_.FullName).Replace('\','/')}|Sort-Object)
    $stampedRuntimePaths=@($buildStamp.sources.path|Where-Object{
        $_.EndsWith('.asmdef')-or($_.EndsWith('.cs')-and$_-notmatch'/Editor/')
    }|Sort-Object)
    if(($runtimePaths-join'|')-ne($stampedRuntimePaths-join'|')){throw 'Runtime source inventory changed since build.'}
    $actualArtifactPaths=@(Get-ChildItem (Join-Path $buildRoot 'Client'),(Join-Path $buildRoot 'Server') -Recurse -File|ForEach-Object{[IO.Path]::GetRelativePath($buildRoot,$_.FullName).Replace('\','/')}|Sort-Object)
    $stampedArtifactPaths=@($buildStamp.artifacts.path|Sort-Object)
    if(($actualArtifactPaths-join'|')-ne($stampedArtifactPaths-join'|')){throw 'Build artifact inventory differs from stamp.'}
    foreach($artifact in $buildStamp.artifacts){
        if(-not(Under (Join-Path $buildRoot $artifact.path) $buildRoot)){throw 'Invalid artifact stamp path.'}
        if((Get-FileHash (Join-Path $buildRoot $artifact.path) -Algorithm SHA256).Hash-ne$artifact.sha256){throw "Stale or changed build artifact: $($artifact.path)"}
    }
    $artifactHashes=$buildStamp.artifacts
    $authPort=Get-FreeTcpPort;$zmPort=Get-FreeTcpPort;$progressPort=Get-FreeTcpPort;$progressMetricsPort=Get-FreeTcpPort;$gatewayPort=Get-FreeUdpPort;$zonePort=Get-FreeUdpPort;$metricsPort=Get-FreeTcpPort;$redisPort=Get-FreeTcpPort;$pgPort=Get-FreeTcpPort
    $allocated=@($authPort,$zmPort,$progressPort,$progressMetricsPort,$gatewayPort,$zonePort,$metricsPort,$redisPort,$pgPort)+@($zones.Port)+@($zones.MetricsPort)
    if(@($allocated|Select-Object -Unique).Count-ne$allocated.Count){throw 'Port collision.'}
    $s=[Guid]::NewGuid().ToString('N');$redis="seamless-town3-redis-$s";$pg="seamless-town3-postgres-$s";$containers.Add($redis);$containers.Add($pg)
    $token=[Guid]::NewGuid().ToString('N');$server=[Guid]::NewGuid().ToString('N');$key=[Guid]::NewGuid().ToString('N');$progressSecret=[Guid]::NewGuid().ToString('N');$active=[Guid]::NewGuid().ToString('N');$recovery=[Guid]::NewGuid().ToString('N');$validator=[Guid]::NewGuid().ToString('N');$handoff=[Convert]::ToBase64String([Guid]::NewGuid().ToByteArray()+[Guid]::NewGuid().ToByteArray());$pgPassword=[Guid]::NewGuid().ToString('N');$password=[Guid]::NewGuid().ToString('N');$user="town3_$($s.Substring(0,12))"
    $redactions=@($token,$server,$key,$progressSecret,$active,$recovery,$validator,$handoff,$pgPassword,$password)
    $conn="Host=127.0.0.1;Port=$pgPort;Database=seamless;Username=v2;Password=$pgPassword";$zmAddress="http://127.0.0.1:$zmPort";$progressAddress="http://127.0.0.1:$progressPort";$prefix="town3-$s"
    [void](StartOwned 'Redis' 'docker' @('run','--rm','--name',$redis,'--label',"seamless.e2e.run=$runId",'-p',"127.0.0.1:$($redisPort):6379",'redis:7.4-alpine') @{} $redactions)
    [void](StartOwned 'Postgres' 'docker' @('run','--rm','--name',$pg,'--label',"seamless.e2e.run=$runId",'-e','POSTGRES_USER=v2','-e',"POSTGRES_PASSWORD=$pgPassword",'-e','POSTGRES_DB=seamless','-p',"127.0.0.1:$($pgPort):5432",'postgres:16-alpine') @{} $redactions)
    WaitTcp $redisPort;WaitTcp $pgPort;WaitPostgres $pg
    InitializeCanonical $builds.Migration.Path $conn $pg $redactions
    Migration $builds.Migration.Path @('apply','--to-version','6') $conn $redactions
    Migration $builds.Migration.Path @('status','--expect-version','6') $conn $redactions
    [void](StartOwned 'Auth' 'dotnet' @('exec',$builds.Auth.Path) @{AUTH_ENVIRONMENT='Production';AUTH_TLS_TERMINATED_BY_PROXY='true';AUTH_TOKEN_SECRET=$token;AUTH_DB_PATH=(Join-Path $runRoot 'auth.db');AUTH_PORT=$authPort} $redactions);WaitTcp $authPort
    [void](StartOwned 'ZoneManager' 'dotnet' @('exec',$builds.ZM.Path) @{ZONEMANAGER_GRPC_PORT=$zmPort;ZONE_REGISTRY_STORE='redis';ZONE_REGISTRY_REDIS_CONNECTION="127.0.0.1:$redisPort";ZONE_REGISTRY_PREFIX=$prefix;ZONEMANAGER_REQUIRE_RUNTIME_ZONE_ID='true';ZONE_OUTBOX_LEASE_ACTIVE_SECRET=$active;ZONE_OUTBOX_LEASE_RECOVERY_SECRET=$recovery;ZONE_OUTBOX_LEASE_VALIDATOR_SECRET=$validator} $redactions);WaitTcp $zmPort
    $catalog=@{PROGRESS_ITEM_CATALOG_PATH=(Join-Path $builds.Gateway.O 'items.json');PROGRESS_QUEST_CATALOG_PATH=(Join-Path $builds.Gateway.O 'quests.json');PROGRESS_SKILL_CATALOG_PATH=(Join-Path $builds.Gateway.O 'skills.json');PROGRESS_REWARD_CATALOG_PATH=(Join-Path $builds.Progress.O 'reward-catalog.json')}
    [void](StartOwned 'Progress' 'dotnet' @('exec',$builds.Progress.Path) (@{ASPNETCORE_URLS=$progressAddress;PROGRESS_RUNTIME_MODE='Canonical';PROGRESS_METRICS_PORT=$progressMetricsPort;PROGRESS_POSTGRES_CONNECTION_STRING=$conn;PROGRESS_SERVICE_SECRET=$progressSecret}+$catalog) $redactions);WaitProgress $progressAddress $progressSecret
    $gateway=@{GATEWAY_ENVIRONMENT='Production';GATEWAY_PROGRESS_MODE='remote';GATEWAY_ID="town3-gateway-$s";AUTH_TOKEN_SECRET=$token;GATEWAY_SERVER_SECRET=$server;GATEWAY_CONNECTION_KEY=$key;GATEWAY_UDP_PORT=$gatewayPort;GATEWAY_ZONE_UDP_PORT=$zonePort;GATEWAY_METRICS_PORT=$metricsPort;ZONEMANAGER_ADDRESS=$zmAddress;GATEWAY_REALTIME_STORE='redis';GATEWAY_REDIS_CONNECTION_STRING="127.0.0.1:$redisPort";GATEWAY_REDIS_PREFIX=$prefix;PROGRESS_SERVICE_ADDRESS=$progressAddress;PROGRESS_SERVICE_SECRET=$progressSecret;ZONE_OUTBOX_LEASE_VALIDATOR_SECRET=$validator;ZONE_TRANSFER_HANDOFF_SECRET=$handoff;GATEWAY_VS00_ENABLE_TEST_COMMANDS='true';ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS='4';GATEWAY_MAX_REGISTERED_ZONES='4';ITEM_CATALOG_PATH=(Join-Path $builds.Gateway.O 'items.json');QUEST_CATALOG_PATH=(Join-Path $builds.Gateway.O 'quests.json');SKILL_CATALOG_PATH=(Join-Path $builds.Gateway.O 'skills.json')}
    [void](StartOwned 'GatewayRemote' 'dotnet' @('exec',$builds.Gateway.Path) $gateway $redactions);WaitTcp $metricsPort
    $outbox=@{ZONE_OUTBOX_LEASE_ADDRESS=$zmAddress;ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL=$active;ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL=$recovery;ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS='4';ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS='4';ZONE_OUTBOX_MAX_PENDING_EVENTS='32';ZONE_OUTBOX_MAX_PENDING_PAYLOAD_BYTES='262144';ZONE_OUTBOX_MAX_OLDEST_AGE_SECONDS='300';ZONE_OUTBOX_MAX_JOURNAL_BYTES='1048576';GATEWAY_SERVER_SECRET=$server;GATEWAY_CONNECTION_KEY=$key;ZONEMANAGER_ADDRESS=$zmAddress;ZONE_TRANSFER_HANDOFF_SECRET=$handoff;SKILL_CATALOG_PATH=(Join-Path $builds.Gateway.O 'skills.json')}
    foreach($zone in $zones){$e=$outbox.Clone();$e.ZONE_OUTBOX_STORAGE_ROOT=Join-Path $runRoot "outbox/$($zone.Id)";[void][IO.Directory]::CreateDirectory($e.ZONE_OUTBOX_STORAGE_ROOT);[void](StartOwned $zone.Name $zone.Exe @('-batchmode','-nographics','-zonePort',"$($zone.Port)",'-zoneName',$zone.Name,'-zoneIntId',"$($zone.Id)",'-metricsPort',"$($zone.MetricsPort)",'-vs00EnableSelfDeathTest','-logFile',(Join-Path $runRoot "$($zone.Name).log")) $e $redactions)}
    $deadline=[DateTime]::UtcNow.AddSeconds(90);$ready=$false
    while([DateTime]::UtcNow-lt$deadline){
        try{$snapshot=Invoke-RestMethod -Uri "$zmAddress/api/zones" -TimeoutSec 3;$registered=@($snapshot.zones|ForEach-Object{$_.servers}|Where-Object{$_.expiresInSec-gt0});$log=Get-Content -Raw (Join-Path $runRoot 'GatewayRemote.stdout.log');$ready=$registered.Count-eq4
            foreach($zone in $zones){$matches=@($registered|Where-Object{$_.runtimeZoneId-eq$zone.Id-and$_.zoneName-eq$zone.Name-and$_.port-eq$zone.Port});if($matches.Count-ne1-or$log-notmatch "Zone registered: zone=$($zone.Id), name=$($zone.Name),"){$ready=$false}}
            if($ready){$snapshot|ConvertTo-Json -Depth 20|Set-Content (Join-Path $runRoot 'registry.json');break}
        }catch{}
        Start-Sleep -Milliseconds 300
    }
    if(-not$ready){throw 'Four real Unity zones did not register.'}
    $clientEnv=@{SEAMLESS_AUTH_SERVER="http://127.0.0.1:$authPort";SEAMLESS_GATEWAY="127.0.0.1:$gatewayPort";GATEWAY_CONNECTION_KEY=$key;SEAMLESS_USERNAME=$user;SEAMLESS_PASSWORD=$password;SEAMLESS_AUTOLOGIN='true'}
    $retirementEvidence=[Collections.Generic.List[object]]::new()
    $roundtripSession=''
    foreach($mode in @('roundtrip','relogin')){
        $result=Join-Path $runRoot "$mode.json"
        $client=StartOwned "Client-$mode" $clientExe @('-batchmode','-nographics','-autologin','-initialZoneName','StarterTown','-starterTownStage3Routes',$routes,'-starterTownStage3Result',$result,'-starterTownStage3Mode',$mode,'-vs00EnableSelfDeathTest','-logFile',(Join-Path $runRoot "client-$mode.log")) $clientEnv $redactions
        $deadline=[DateTime]::UtcNow.AddSeconds(900)
        $checked=0
        $observedSession=''
        $leavesBeforeDisconnect=0
        while(-not(Test-Path $result)-and[DateTime]::UtcNow-lt$deadline){
            if($client.HasExited){throw "Client exited before $mode result."}
            $progressPath=$result+'.progress.json'
            if(Test-Path $progressPath){
                try{$progress=Get-Content -Raw $progressPath|ConvertFrom-Json}catch{$progress=$null}
                if($null-ne$progress-and$progress.checkpoints.Count-gt$checked){
                    if([string]::IsNullOrWhiteSpace($progress.SessionId)){throw 'Checkpoint has no authenticated session.'}
                    if($observedSession-eq''){$observedSession=$progress.SessionId}
                    if($observedSession-ne$progress.SessionId){throw "Session changed during $mode traversal."}
                    $checkpoint=$progress.checkpoints[-1];$settle=[DateTime]::UtcNow.AddSeconds(8);$vectorOk=$false;$counts=@{}
                    while([DateTime]::UtcNow-lt$settle){
                        $vectorOk=$true
                        foreach($zone in $zones){
                            $metrics=(Invoke-WebRequest -Uri "http://127.0.0.1:$($zone.MetricsPort)/metrics" -TimeoutSec 3).Content
                            if($metrics-notmatch '(?m)^zoneserver_active_players (\d+)\s*$'){throw 'Missing active player metric.'}
                            $count=[int]$Matches[1];$counts[$zone.Name]=$count
                            $expected=if($zone.Id-eq$checkpoint.zone){1}else{0}
                            if($count-ne$expected){$vectorOk=$false}
                        }
                        if($vectorOk){break};Start-Sleep -Milliseconds 200
                    }
                    $retirementEvidence.Add([pscustomobject]@{mode=$mode;checkpoint=$checkpoint.checkpoint;zone=$checkpoint.zone;sessionId=$progress.SessionId;counts=$counts;passed=$vectorOk})
                    $retirementEvidence|ConvertTo-Json -Depth 8|Set-Content (Join-Path $runRoot 'retirement-checkpoints.json')
                    if(-not$vectorOk){throw "Old owner retirement failed at $($checkpoint.checkpoint)."}
                    $checked=$progress.checkpoints.Count
                    $checkpointZone=$zones|Where-Object Id -eq $checkpoint.zone
                    $leavePattern='Client left: sessionId='+[regex]::Escape($observedSession)+','
                    $leavesBeforeDisconnect=[regex]::Matches((ReadSharedText (Join-Path $runRoot ($checkpointZone.Name+'.log'))),$leavePattern).Count
                    Write-Host "[$mode] $($checkpoint.checkpoint): zone=$($checkpoint.zone), active players=1/0/0/0 (current/other zones)"
                    [IO.File]::WriteAllText($result+'.ack',[string]$checked)
                }
            }
            Start-Sleep -Milliseconds 300
        }
        if(-not(Test-Path $result)){throw "Timed out: $mode"}
        if(-not$client.WaitForExit(10000)){throw 'Client did not exit after result.'}
        $scenario=Get-Content -Raw $result|ConvertFrom-Json
        if(-not$scenario.Passed-or$client.ExitCode-ne0){throw "Scenario failed: $($scenario.Failure)"}
        if($scenario.SessionId-ne$observedSession-or$checked-ne$scenario.checkpoints.Count){throw "Incomplete authenticated checkpoints during $mode."}
        if(Select-String -LiteralPath (Join-Path $runRoot "client-$mode.log") -Pattern 'ParseException:|NullReferenceException:|MissingReferenceException:' -Quiet){throw "Client runtime exception during $mode."}
        if($mode-eq'roundtrip'){
            $expectedBindings=@('0>21','21>23','23>24','24>22','22>21','21>24','24>23','23>21','21>22','22>24','24>21','21>23','23>24','24>22','22>21')
            if($ReloginOnly){$expectedBindings=@('0>21','21>23','23>21')}
            $actualBindings=@($scenario.bindings|ForEach-Object{"$($_.from)>$($_.to)"})
            if(($actualBindings-join'|')-ne($expectedBindings-join'|')){throw 'Unexpected, duplicate, or missing binding.'}
            $roundtripSession=$scenario.SessionId
            if([string]::IsNullOrWhiteSpace($roundtripSession)){throw 'Missing roundtrip session ID.'}
            $edges=@($scenario.bindings|Where-Object{$_.from-ne0}|ForEach-Object{"$($_.from)>$($_.to)"})
            if(-not$ReloginOnly){foreach($required in @('21>22','22>21','21>23','23>21','21>24','24>21','22>24','24>22','23>24','24>23')){if($required-notin$edges){throw "Missing directed edge: $required"}}
            if(@($scenario.checkpoints|Where-Object{$_.checkpoint-match'junction-(diagonal|reverse)$'}).Count-ne4){throw 'Four T-junction routes required.'}}
            elseif($scenario.completedPoints-ne5){throw 'Relogin acceptance requires exactlyfive ordinaryinput points.'}
        }else{
            if([string]::IsNullOrWhiteSpace($scenario.SessionId)-or$scenario.SessionId-eq$roundtripSession){throw 'Relogin must create a new session for the same account.'}
        }
        $finalZone=[int]$scenario.checkpoints[-1].zone
        $sourceLog=Join-Path $runRoot (($zones|Where-Object Id -eq $finalZone).Name+'.log')
        # Complete the first session's normal retirement before starting the same-account relogin client.
        $retirement=WaitNormalRetirement $zones $sourceLog (Join-Path $runRoot 'GatewayRemote.stdout.log') $scenario.SessionId $leavesBeforeDisconnect
        [pscustomobject]@{mode=$mode;transportDisconnected=$true;retirement=$retirement}|ConvertTo-Json -Depth 5|Set-Content (Join-Path $runRoot "$mode-disconnect.json")
        Write-Host "[$mode] Normal disconnect completed, active players=0/0/0/0"
    }
    [pscustomobject]@{Passed=$true;Scenario=$(if($ReloginOnly){'startertown-stage3-relogin'}else{'startertown-stage3-remote'});CompletedUtc=[DateTime]::UtcNow.ToString('O');UnityBuildRoot=$buildRoot;RouteSha256=(Get-FileHash $routes -Algorithm SHA256).Hash;ProfileSha256=(Get-FileHash $profilePath -Algorithm SHA256).Hash;ArtifactHashes=$artifactHashes;BuildStamp=$buildStamp;Zones=$zones;RunRoot=$runRoot}|ConvertTo-Json -Depth 8|Set-Content (Join-Path $runRoot 'manifest.json')
} finally { StopOwned }
