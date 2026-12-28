#requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string]$UnityBuildRoot,[string]$RoutePath='outputs/startertown-zone-stage4-20260930/routes-safe.json',[string]$ArtifactRoot='outputs/startertown-zone-stage4-negative-20260930',[string[]]$Cases=@('TransferRetry','ServiceNear','ServiceFar','ServiceOtherOwner','ServiceDead','GatherNear','GatherFar','GatherOtherOwner','GatherGeneric','GatherDead','GatherLostTerminal','EnemyReturn'))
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
function StartOwned([string]$name,[string]$file,[string[]]$arguments,[hashtable]$env,[string[]]$redactions) {
    $i=[Diagnostics.ProcessStartInfo]::new()
    $i.FileName=$file;$i.WorkingDirectory=$runRoot;$i.UseShellExecute=$false;$i.CreateNoWindow=$true;$i.WindowStyle=[Diagnostics.ProcessWindowStyle]::Hidden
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
function Psql([string]$container,[string]$sql,[switch]$ReturnJson) {
    $i=[Diagnostics.ProcessStartInfo]::new()
    $i.FileName='docker';$i.UseShellExecute=$false;$i.CreateNoWindow=$true
    $i.RedirectStandardInput=$true;$i.RedirectStandardOutput=$true;$i.RedirectStandardError=$true
    $i.Environment.Clear()
    foreach($e in (ChildEnv @{}).GetEnumerator()) { $i.Environment[$e.Key]=[string]$e.Value }
    foreach($a in @('exec','-i',$container,'psql','-U','v2','-d','seamless','-t','-A','-v','ON_ERROR_STOP=1')) { [void]$i.ArgumentList.Add($a) }
    $p=[Diagnostics.Process]::Start($i)
    try {
        $stdout=$p.StandardOutput.ReadToEndAsync();$stderr=$p.StandardError.ReadToEndAsync()
        $p.StandardInput.Write($sql);$p.StandardInput.Close()
        if(-not $p.WaitForExit(3000)) { throw 'Owned PostgreSQL query timed out.' }
        [Threading.Tasks.Task]::WaitAll(@($stdout,$stderr))
        if($p.ExitCode -ne 0) { throw 'PostgreSQL query failed.' }
        if($ReturnJson){return $stdout.Result.Trim()}
    } finally {
        if(-not $p.HasExited) { $p.Kill($true);[void]$p.WaitForExit(5000) }
        $p.Dispose()
    }
}
function WaitPostgres([string]$container){$deadline=[DateTime]::UtcNow.AddSeconds(30);while([DateTime]::UtcNow-lt$deadline){try{Psql $container 'SELECT 1;';return}catch{Start-Sleep -Milliseconds 250}};throw 'Owned PostgreSQL did not become query-ready.'}
function InitializeCanonical([string]$dll,[string]$conn,[string]$pg,[string[]]$redactions){Migration $dll @('apply') $conn $redactions;Psql $pg "UPDATE trade_proof.progress_cutover_state SET state='Ready',source_manifest_sha256=repeat('a',64) WHERE id=1;INSERT INTO trade_proof.progress_cutover_operation(id,operation_id,phase,target_identity_sha256,batch_manifest_sha256,cutover_plan_sha256) VALUES(1,'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa','Completed',repeat('c',64),repeat('a',64),repeat('d',64)) ON CONFLICT(id)DO UPDATE SET phase='Completed',batch_manifest_sha256=excluded.batch_manifest_sha256;";Migration $dll @('apply','--to-version','2') $conn $redactions;Migration $dll @('apply','--to-version','3') $conn $redactions;Psql $pg "UPDATE trade_proof.guild_cutover_state SET state='Ready',operation_id='00000000-0000-0000-0000-000000000504',source_manifest_sha256=repeat('a',64),batch_manifest_sha256=repeat('a',64),started_at=clock_timestamp(),ready_at=clock_timestamp() WHERE id=1;";Migration $dll @('apply','--to-version','4') $conn $redactions;Migration $dll @('apply','--to-version','5') $conn $redactions;Migration $dll @('status','--expect-version','5') $conn $redactions}
function StopOwned{foreach($p in $started){try{if(-not$p.HasExited){$p.Kill($true);[void]$p.WaitForExit(5000)}}catch{}finally{$p.Dispose()}};foreach($n in $containers){try{&docker rm -f $n 2>$null|Out-Null}catch{}}}
function SaveCanonicalProof([string]$label) {
    $proof=@{}
    foreach($table in @('player_root','session_registration','wallet','inventory_stack','player_status','player_equipment','player_quest','player_quest_objective','player_gather_cooldown','normal_command_result','player_zone_placement','guild_state','guild_member','enemy_kill_count','reward_event_result')) {
        $json=Psql $pg "SELECT COALESCE(json_agg(row_to_json(t) ORDER BY row_to_json(t)::text),'[]'::json) FROM trade_proof.$table t;" -ReturnJson
        $proof[$table]=$json|ConvertFrom-Json
    }
    $proof|ConvertTo-Json -Depth 24|Set-Content (Join-Path $runRoot "canonical-$label.json")
}
function AssertNoRewardCanonical([object]$database,[string]$account,[string]$caseName) {
    $root=@($database.player_root|Where-Object user_id -eq $account)
    $wallet=@($database.wallet|Where-Object user_id -eq $account)
    $status=@($database.player_status|Where-Object user_id -eq $account)
    $inventory=@($database.inventory_stack|Where-Object user_id -eq $account)
    $equipment=@($database.player_equipment|Where-Object user_id -eq $account)
    $quests=@($database.player_quest|Where-Object user_id -eq $account)
    $objectives=@($database.player_quest_objective|Where-Object user_id -eq $account)
    $kills=@($database.enemy_kill_count|Where-Object user_id -eq $account)
    $cooldowns=@($database.player_gather_cooldown|Where-Object user_id -eq $account)
    $normalResults=@($database.normal_command_result|Where-Object user_id -eq $account)
    $events=@($database.reward_event_result|Where-Object user_id -eq $account)
    if($root.Count-ne1-or[int64]$root[0].progress_revision-ne0-or
       $wallet.Count-ne1-or[int64]$wallet[0].balance-ne100-or
       $status.Count-ne1-or[int]$status[0].level-ne1-or[int64]$status[0].experience_within_level-ne0-or
       [int]$status[0].unspent_skill_points-ne0-or[int]$status[0].character_class-ne0-or
       $inventory.Count-ne1-or$inventory[0].item_definition_id-ne'potion_small'-or
       [int]$inventory[0].slot_no-ne0-or[int]$inventory[0].definition_version-ne1-or[int]$inventory[0].quantity-ne3-or
       $equipment.Count-ne0-or$quests.Count-ne0-or$objectives.Count-ne0-or$kills.Count-ne0-or
       $cooldowns.Count-ne0-or@($normalResults|Where-Object outcome -eq 'Ok').Count-ne0){
        throw "Unexpected canonical reward or progression state in $caseName."
    }
    foreach($event in $events){
        $payload=$event.payload
        $player=$payload.Player
        $seed=@($player.Inventory)
        if($event.event_kind-cne'ZoneVisited'-or$event.outcome-cne'NoChange'-or
           $event.response_kind-cne'ProgressServerEventResponse'-or[int]$event.response_version-ne2-or
           [string]::IsNullOrWhiteSpace([string]$event.placement_id)-or[int64]$event.event_sequence-le0-or
           $null-eq$payload-or$payload.Outcome-cne'NoChange'-or$payload.Recorded-isnot[bool]-or-not$payload.Recorded-or
           $payload.EventId-ne$event.event_id-or$payload.ChangedDomains-isnot[array]-or
           @($payload.ChangedDomains).Count-ne0-or$null-eq$payload.ProgressRevision-or
           [int64]$payload.ProgressRevision-ne0-or
           $null-eq$player-or$player.UserId-ne$account-or$null-eq$player.ProgressRevision-or
           [int64]$player.ProgressRevision-ne0-or[int64]$player.Gold-ne100-or
           $null-eq$player.ClaimedExperience-or[int64]$player.ClaimedExperience-ne0-or
           $null-eq$player.Status-or[int]$player.Status.Level-ne1-or
           $null-eq$player.Status.Experience-or[int64]$player.Status.Experience-ne0-or
           [int]$player.Status.UnspentSkillPoints-ne0-or[int]$player.Status.CharacterClass-ne0-or
           @($player.Quests).Count-ne0-or@($player.Equipment).Count-ne0-or@($player.EnemyKills).Count-ne0-or
           $seed.Count-ne1-or$seed[0].ItemId-ne'potion_small'-or[int]$seed[0].Slot-ne0-or
           [int]$seed[0].DefinitionVersion-ne1-or[int]$seed[0].Quantity-ne3){
            throw "Unexpected reward event in $caseName."
        }
    }
}
function AssertCanonicalClient([object]$clientResult,[object]$database) {
    $registration=@($database.session_registration|Where-Object auth_session_id -eq $clientResult.SessionId)
    if($registration.Count-ne1){throw 'Client session must resolve to one canonical account.'}
    $account=$registration[0].user_id;$state=$clientResult.stateSnapshot
    $wallet=@($database.wallet|Where-Object user_id -eq $account)
    $status=@($database.player_status|Where-Object user_id -eq $account)
    if($wallet.Count-ne1-or$wallet[0].balance-ne$state.gold-or$status.Count-ne1-or$status[0].level-ne$state.level-or$status[0].experience_within_level-ne$state.experience){throw 'Client wallet/status differs from canonical account.'}
    $inventory=@($database.inventory_stack|Where-Object user_id -eq $account|ForEach-Object {"$($_.item_definition_id):$($_.quantity)"}|Sort-Object)
    $clientInventory=@($state.slots|Where-Object {$_-notmatch '^:'}|Sort-Object)
    if(($inventory-join'|')-ne($clientInventory-join'|')){throw 'Client inventory differs from canonical stacks.'}
    $equipment=@('','','')
    foreach($item in @($database.player_equipment|Where-Object user_id -eq $account)){$equipment[[int]$item.equipment_slot]=[string]$item.item_definition_id}
    if(($equipment-join'|')-ne($state.equipment-join'|')){throw 'Client equipped items differ from canonical equipment.'}
    foreach($questText in $state.quests) {
        $parts=$questText-split ':';$quest=@($database.player_quest|Where-Object {$_.user_id-eq$account-and$_.quest_id-eq$parts[0]})
        $expectedStatus=if($quest.Count-eq1){[int]$quest[0].status}else{0}
        if([int]$parts[1]-ne$expectedStatus){throw 'Client quest status differs from canonical quest.'}
        $objectives=@($parts[2]-split ',')
        for($i=0;$i-lt$objectives.Count;$i++) {
            if([string]::IsNullOrEmpty($objectives[$i])){continue}
            $stored=@($database.player_quest_objective|Where-Object {$_.user_id-eq$account-and$_.quest_id-eq$parts[0]-and$_.objective_index-eq$i})
            $count=if($stored.Count-eq1){[int]$stored[0].objective_count}else{0}
            if([int](($objectives[$i]-split '/')[0])-ne$count){throw 'Client quest objective differs from canonical progress.'}
        }
    }
    $guild=@($database.guild_member|Where-Object user_id -eq $account)
    $guildId=if($guild.Count-eq1){[string]$guild[0].guild_id}else{''}
    if($guildId-ne$state.guildId){throw 'Client guild membership differs from canonical member.'}
    foreach($kill in @($database.enemy_kill_count|Where-Object user_id -eq $account)) {
        if("$($kill.enemy_id):True:True:$($kill.kill_count)"-notin$state.compendium){throw 'Client enemy discovery differs from canonical kill count.'}
    }
    [pscustomobject]@{role=$clientResult.Role;sessionId=$clientResult.SessionId;account=$account;inventory=$true;equipment=$true;wallet=$true;status=$true;quests=$true;guild=$true;compendium=$true}
}

try {
    New-Item -ItemType Directory -Force -Path $artifactBase | Out-Null
    if (-not (Under $runRoot $artifactBase) -or (Test-Path $runRoot)) { throw 'Unsafe evidence root.' }
    New-Item -ItemType Directory -Path $runRoot | Out-Null
    $buildRoot = [IO.Path]::GetFullPath($UnityBuildRoot, $projectRoot)
    $routes = [IO.Path]::GetFullPath($RoutePath, $projectRoot)
    $sourceRoutes=$routes;$frozenRouteHash=(Get-FileHash -LiteralPath $routes -Algorithm SHA256).Hash
    $routes=Join-Path $runRoot 'routes.json';Copy-Item -LiteralPath $sourceRoutes -Destination $routes
    if((Get-FileHash -LiteralPath $routes -Algorithm SHA256).Hash-ne$frozenRouteHash){throw 'Route changed while freezing.'}
    $routeDocument=Get-Content -Raw $routes|ConvertFrom-Json
    $stage4Path=Join-Path $projectRoot 'unity/Assets/_Server/Scenes/StarterTownZones/startertown-zone-stage4-installation.json'
    $stage4=Get-Content -Raw $stage4Path|ConvertFrom-Json
    if($stage4.schemaVersion-ne1-or$stage4.catalogFingerprint-notmatch '^[a-fA-F0-9]{64}$'-or$stage4.gatherPointCount-ne15-or$stage4.servicePointCount-ne5-or$stage4.enterableHouseCount-ne6){throw 'Verified Stage4 installation required.'}
    if($stage4.gatherPointIds.Count-ne15-or$stage4.servicePointIds.Count-ne5){throw 'Explicit Stage4 point identities required.'}
    if($routeDocument.schemaVersion-ne1){throw 'Unsupported route schema.'}
    $expectedCheckpoints=@($routeDocument.roles.A.points|Where-Object checkpoint|ForEach-Object checkpoint)
    $peerCheckpoints=@($routeDocument.roles.B.points|Where-Object checkpoint|ForEach-Object checkpoint)
    if($expectedCheckpoints.Count-ne56-or($expectedCheckpoints-join'|')-ne($peerCheckpoints-join'|')){throw 'Approved synchronized Stage4 checkpoints required.'}
    $gathers=@($routeDocument.roles.A.points|Where-Object action -eq 'Gather'|ForEach-Object pointId|Sort-Object)
    if(($gathers-join'|')-ne(($stage4.gatherPointIds|Sort-Object)-join'|')){throw 'Exactly all 15 gathering instances required.'}
    $services=@($routeDocument.roles.A.points|Where-Object {$_.action-like'Service*'}|ForEach-Object pointId|Sort-Object -Unique)
    if(($services-join'|')-ne(($stage4.servicePointIds|Sort-Object)-join'|')){throw 'All five service locations required.'}
    $enemyKinds=@($routeDocument.roles.A.points|Where-Object action -eq 'EnemyAttack'|ForEach-Object targetEntityKind|Sort-Object)
    if(($enemyKinds-join'|')-ne'StarterTownHornRabbit|StarterTownSlime|StarterTownWildBoar'){throw 'Three exact field enemy species required.'}
    foreach($role in @('A','B')){
        foreach($action in @('HouseEnter','HouseExit')){
            if(@($routeDocument.roles.$role.points|Where-Object action -eq $action|ForEach-Object houseId|Sort-Object -Unique).Count-ne6){throw "All six house $action paths required for $role."}
        }
    }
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
        'unity/Assets/_Client/Scripts/Debug/StarterTownStage4ScenarioRunner.cs',
        'unity/Assets/_Client/Scripts/Debug/StarterTownStage4ScenarioRunner.cs.meta',
        'unity/Assets/_Client/Scripts/Debug/StarterTownStage4NegativeScenarioRunner.cs',
        'unity/Assets/_Client/Scripts/Debug/StarterTownStage4NegativeScenarioRunner.cs.meta',
        'unity/Assets/Editor/StarterTownZones/StarterTownZoneStage4Installer.cs',
        'unity/Assets/Editor/StarterTownZones/StarterTownZoneStage4Installer.cs.meta',
        'unity/Assets/_Shared/Scripts/StarterTownGameplayCatalog.cs',
        'unity/Assets/_Shared/Scripts/StarterTownGameplayCatalog.cs.meta',
        'unity/Assets/_Server/Scenes/StarterTownZones/startertown-zone-stage4-installation.json',
        'unity/Assets/_Server/Scenes/StarterTownZones/startertown-zone-stage4-installation.json.meta',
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
    $s=[Guid]::NewGuid().ToString('N');$redis="seamless-town4-redis-$s";$pg="seamless-town4-postgres-$s";$containers.Add($redis);$containers.Add($pg)
    $token=[Guid]::NewGuid().ToString('N');$server=[Guid]::NewGuid().ToString('N');$key=[Guid]::NewGuid().ToString('N');$progressSecret=[Guid]::NewGuid().ToString('N');$active=[Guid]::NewGuid().ToString('N');$recovery=[Guid]::NewGuid().ToString('N');$validator=[Guid]::NewGuid().ToString('N');$handoff=[Convert]::ToBase64String([Guid]::NewGuid().ToByteArray()+[Guid]::NewGuid().ToByteArray());$pgPassword=[Guid]::NewGuid().ToString('N');$password=[Guid]::NewGuid().ToString('N');$user="town4_$($s.Substring(0,6))"
    $redactions=@($token,$server,$key,$progressSecret,$active,$recovery,$validator,$handoff,$pgPassword,$password)
    $conn="Host=127.0.0.1;Port=$pgPort;Database=seamless;Username=v2;Password=$pgPassword";$zmAddress="http://127.0.0.1:$zmPort";$progressAddress="http://127.0.0.1:$progressPort";$prefix="town4-$s"
    [void](StartOwned 'Redis' 'docker' @('run','--rm','--name',$redis,'--label',"seamless.e2e.run=$runId",'-p',"127.0.0.1:$($redisPort):6379",'redis:7.4-alpine') @{} $redactions)
    [void](StartOwned 'Postgres' 'docker' @('run','--rm','--name',$pg,'--label',"seamless.e2e.run=$runId",'-e','POSTGRES_USER=v2','-e',"POSTGRES_PASSWORD=$pgPassword",'-e','POSTGRES_DB=seamless','-p',"127.0.0.1:$($pgPort):5432",'postgres:16-alpine') @{} $redactions)
    WaitTcp $redisPort;WaitTcp $pgPort;WaitPostgres $pg
    InitializeCanonical $builds.Migration.Path $conn $pg $redactions
    Migration $builds.Migration.Path @('apply','--to-version','6') $conn $redactions
    Migration $builds.Migration.Path @('status','--expect-version','6') $conn $redactions
    [void](StartOwned 'Auth' 'dotnet' @('exec',$builds.Auth.Path) @{AUTH_ENVIRONMENT='Production';AUTH_TLS_TERMINATED_BY_PROXY='true';AUTH_TOKEN_SECRET=$token;AUTH_DB_PATH=(Join-Path $runRoot 'auth.db');AUTH_PORT=$authPort} $redactions);WaitTcp $authPort
    [void](StartOwned 'ZoneManager' 'dotnet' @('exec',$builds.ZM.Path) @{ZONEMANAGER_GRPC_PORT=$zmPort;ZONE_REGISTRY_STORE='redis';ZONE_REGISTRY_REDIS_CONNECTION="127.0.0.1:$redisPort";ZONE_REGISTRY_PREFIX=$prefix;ZONEMANAGER_REQUIRE_RUNTIME_ZONE_ID='true';ZONE_OUTBOX_LEASE_ACTIVE_SECRET=$active;ZONE_OUTBOX_LEASE_RECOVERY_SECRET=$recovery;ZONE_OUTBOX_LEASE_VALIDATOR_SECRET=$validator} $redactions);WaitTcp $zmPort
    $catalog=@{PROGRESS_ITEM_CATALOG_PATH=(Join-Path $builds.Gateway.O 'items.json');PROGRESS_QUEST_CATALOG_PATH=(Join-Path $builds.Gateway.O 'quests.json');PROGRESS_SKILL_CATALOG_PATH=(Join-Path $builds.Gateway.O 'skills.json');PROGRESS_REWARD_CATALOG_PATH=(Join-Path $builds.Progress.O 'reward-catalog.json')}
    [void](StartOwned 'Progress' 'dotnet' @('exec',$builds.Progress.Path) (@{ASPNETCORE_URLS=$progressAddress;STARTERTOWN_GAMEPLAY_ENABLED='true';PROGRESS_RUNTIME_MODE='Canonical';PROGRESS_METRICS_PORT=$progressMetricsPort;PROGRESS_POSTGRES_CONNECTION_STRING=$conn;PROGRESS_SERVICE_SECRET=$progressSecret}+$catalog) $redactions);WaitProgress $progressAddress $progressSecret
    # Sequential fresh accounts can leave retained durable owners in both source and destination.
    $negativeCapacity=[Math]::Max(32,$Cases.Count*2+8)
    $gateway=@{STARTERTOWN_GAMEPLAY_ENABLED='true';GATEWAY_ENVIRONMENT='Production';GATEWAY_PROGRESS_MODE='remote';GATEWAY_ID="town4-gateway-$s";AUTH_TOKEN_SECRET=$token;GATEWAY_SERVER_SECRET=$server;GATEWAY_CONNECTION_KEY=$key;GATEWAY_UDP_PORT=$gatewayPort;GATEWAY_ZONE_UDP_PORT=$zonePort;GATEWAY_METRICS_PORT=$metricsPort;ZONEMANAGER_ADDRESS=$zmAddress;GATEWAY_REALTIME_STORE='redis';GATEWAY_REDIS_CONNECTION_STRING="127.0.0.1:$redisPort";GATEWAY_REDIS_PREFIX=$prefix;PROGRESS_SERVICE_ADDRESS=$progressAddress;PROGRESS_SERVICE_SECRET=$progressSecret;ZONE_OUTBOX_LEASE_VALIDATOR_SECRET=$validator;ZONE_TRANSFER_HANDOFF_SECRET=$handoff;GATEWAY_VS00_ENABLE_TEST_COMMANDS='true';ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS="$negativeCapacity";GATEWAY_MAX_REGISTERED_ZONES='4';ITEM_CATALOG_PATH=(Join-Path $builds.Gateway.O 'items.json');QUEST_CATALOG_PATH=(Join-Path $builds.Gateway.O 'quests.json');SKILL_CATALOG_PATH=(Join-Path $builds.Gateway.O 'skills.json')}
    $gateway.STARTERTOWN_GAMEPLAY_DIAGNOSTICS='true'
    [void](StartOwned 'GatewayRemote' 'dotnet' @('exec',$builds.Gateway.Path) $gateway $redactions);WaitTcp $metricsPort
    $outbox=@{STARTERTOWN_GAMEPLAY_ENABLED='true';ZONE_OUTBOX_LEASE_ADDRESS=$zmAddress;ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL=$active;ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL=$recovery;ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS="$negativeCapacity";ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS='4';ZONE_OUTBOX_MAX_PENDING_EVENTS='32';ZONE_OUTBOX_MAX_PENDING_PAYLOAD_BYTES='262144';ZONE_OUTBOX_MAX_OLDEST_AGE_SECONDS='300';ZONE_OUTBOX_MAX_JOURNAL_BYTES='1048576';GATEWAY_SERVER_SECRET=$server;GATEWAY_CONNECTION_KEY=$key;ZONEMANAGER_ADDRESS=$zmAddress;ZONE_TRANSFER_HANDOFF_SECRET=$handoff;SKILL_CATALOG_PATH=(Join-Path $builds.Gateway.O 'skills.json')}
    $outbox.STARTERTOWN_GAMEPLAY_DIAGNOSTICS='true'
    foreach($zone in $zones){$e=$outbox.Clone();$e.ZONE_OUTBOX_STORAGE_ROOT=Join-Path $runRoot "outbox/$($zone.Id)";[void][IO.Directory]::CreateDirectory($e.ZONE_OUTBOX_STORAGE_ROOT);$zoneArgs=@('-batchmode','-nographics','-zonePort',"$($zone.Port)",'-zoneName',$zone.Name,'-zoneIntId',"$($zone.Id)",'-metricsPort',"$($zone.MetricsPort)",'-vs00EnableSelfDeathTest','-starterTownStage4InteractionTrace','true','-starterTownStage4EnemyTrace','true','-starterTownStage4TransferTrace','true','-logFile',(Join-Path $runRoot "$($zone.Name).log"));if($zone.Name-eq'StarterTown'){$zoneArgs+=@('-starterTownStage4DropFirstTransfer','true')};[void](StartOwned $zone.Name $zone.Exe $zoneArgs $e $redactions)}
    $deadline=[DateTime]::UtcNow.AddSeconds(90);$ready=$false
    while([DateTime]::UtcNow-lt$deadline){
        try{$snapshot=Invoke-RestMethod -Uri "$zmAddress/api/zones" -TimeoutSec 3;$registered=@($snapshot.zones|ForEach-Object{$_.servers}|Where-Object{$_.expiresInSec-gt0});$log=Get-Content -Raw (Join-Path $runRoot 'GatewayRemote.stdout.log');$ready=$registered.Count-eq4
            foreach($zone in $zones){$matches=@($registered|Where-Object{$_.runtimeZoneId-eq$zone.Id-and$_.zoneName-eq$zone.Name-and$_.port-eq$zone.Port});if($matches.Count-ne1-or$log-notmatch "Zone registered: zone=$($zone.Id), name=$($zone.Name),"){$ready=$false}}
            if($ready){$snapshot|ConvertTo-Json -Depth 20|Set-Content (Join-Path $runRoot 'registry.json');break}
        }catch{}
        Start-Sleep -Milliseconds 300
    }
    if(-not$ready){throw 'Four real Unity zones did not register.'}
    $clientEnv=@{STARTERTOWN_GAMEPLAY_ENABLED='true';SEAMLESS_AUTH_SERVER="http://127.0.0.1:$authPort";SEAMLESS_GATEWAY="127.0.0.1:$gatewayPort";GATEWAY_CONNECTION_KEY=$key;SEAMLESS_PASSWORD=$password;SEAMLESS_AUTOLOGIN='true'}
    $caseMap=@{
        TransferRetry=@{location='startertown-herb-patch-02';action='Wait';request='';wait=5}
        ServiceNear=@{location='startertown-service-quest-01';action='ServiceNear';request='startertown-service-quest-01'}
        ServiceFar=@{location='startertown-service-quest-01';action='ServiceFar';request='startertown-service-guild-01'}
        ServiceOtherOwner=@{location='startertown-herb-patch-02';action='ServiceOtherOwner';request='startertown-service-quest-01'}
        ServiceDead=@{location='startertown-service-quest-01';action='ServiceDead';request='startertown-service-quest-01'}
        GatherNear=@{location='startertown-herb-patch-03';action='GatherNear';request='startertown-herb-patch-03'}
        GatherFar=@{location='startertown-herb-patch-03';action='GatherFar';request='startertown-herb-patch-01'}
        GatherOtherOwner=@{location='startertown-herb-patch-03';action='GatherOtherOwner';request='startertown-fiber-bush-01'}
        GatherGeneric=@{location='startertown-herb-patch-03';action='GatherGeneric';request='herb-patch'}
        GatherDead=@{location='startertown-herb-patch-03';action='GatherDead';request='startertown-herb-patch-03'}
        GatherLostTerminal=@{location='startertown-herb-patch-03';action='GatherLostTerminal';request='startertown-herb-patch-03'}
    }
    if($Cases.Count-eq0-or@($Cases|Select-Object -Unique).Count-ne$Cases.Count){throw 'Unique negative cases required.'}
    $caseResults=@()
    foreach($caseName in $Cases){
        if($caseName-eq'EnemyReturn'){
            $enemyIndex=-1;$observerIndex=-1
            for($i=0;$i-lt$routeDocument.roles.A.points.Count;$i++){
                $source=$routeDocument.roles.A.points[$i]
                if($enemyIndex-lt0-and$source.action-eq'EnemyAttack'-and$source.targetEntityKind-eq'StarterTownSlime'){$enemyIndex=$i}
                if($observerIndex-lt0-and$source.pointId-eq'startertown-fiber-bush-01'){$observerIndex=$i}
            }
            if($enemyIndex-lt0-or$observerIndex-lt0){throw 'Approved East slime/observer route missing.'}
            $aPoints=@(for($i=0;$i-le$enemyIndex;$i++){
                $source=$routeDocument.roles.A.points[$i]
                [pscustomobject]@{x=[double]$source.x;y=[double]$source.y;z=[double]$source.z;zone=[int]$source.zone;action='Move';pointId='';waitSeconds=0}
            })
            $aPoints[-1].x=4.0;$aPoints[-1].z=35.0
            $aPoints[-1].action='EnemyLure';$aPoints[-1].waitSeconds=4
            $aPoints+=@([pscustomobject]@{x=2.0;y=15.0;z=35.0;zone=23;action='Move';pointId='';waitSeconds=0},
                [pscustomobject]@{x=-12.0;y=15.0;z=35.0;zone=21;action='Wait';pointId='';waitSeconds=4})
            $bPoints=@(for($i=0;$i-le$observerIndex;$i++){
                $source=$routeDocument.roles.A.points[$i]
                [pscustomobject]@{x=[double]$source.x;y=[double]$source.y;z=[double]$source.z;zone=[int]$source.zone;action='Move';pointId='';waitSeconds=0}
            })
            $bPoints[-1].action='WaitForRelease'
            $enemyRouteA=Join-Path $runRoot 'route-EnemyReturnA.json'
            $enemyRouteB=Join-Path $runRoot 'route-EnemyReturnB.json'
            [pscustomobject]@{schemaVersion=1;points=$aPoints}|ConvertTo-Json -Depth 7|Set-Content $enemyRouteA
            [pscustomobject]@{schemaVersion=1;points=$bPoints}|ConvertTo-Json -Depth 7|Set-Content $enemyRouteB
            $enemyResults=@{};$enemyClients=@{}
            foreach($role in @('B','A')){
                $enemyResults[$role]=Join-Path $runRoot "result-EnemyReturn$role.json"
                $routeForRole=if($role-eq'A'){$enemyRouteA}else{$enemyRouteB}
                $envForClient=$clientEnv.Clone();$envForClient.SEAMLESS_USERNAME=[string]::Concat($user,'_EnemyReturn',$role)
                $log=Join-Path $runRoot "client-EnemyReturn$role.log"
                $argsForClient=@('-force-d3d11','-autologin','-initialZoneName','StarterTown','-starterTownStage4NegativeCase',"EnemyReturn$role",'-starterTownStage4NegativeRoute',$routeForRole,'-starterTownStage4NegativeResult',$enemyResults[$role],'-screen-width','960','-screen-height','540','-screen-fullscreen','0','-vs00EnableSelfDeathTest','-logFile',$log)
                $enemyClients[$role]=StartOwned "Client-EnemyReturn$role" $clientExe $argsForClient $envForClient $redactions
                if($role-eq'B'){
                    $observerDeadline=[DateTime]::UtcNow.AddMinutes(12)
                    while([DateTime]::UtcNow-lt$observerDeadline-and-not(Test-Path ($enemyResults.B+'.progress.json'))){
                        if($enemyClients.B.HasExited){throw 'Enemy observer exited before holding source Zone.'}
                        Start-Sleep -Milliseconds 250
                    }
                    if(-not(Test-Path ($enemyResults.B+'.progress.json'))){throw 'Enemy observer did not reach East.'}
                    $holding=Get-Content -Raw ($enemyResults.B+'.progress.json')|ConvertFrom-Json
                    if(@($holding.Observations)[-1].zone-ne23-or-not$holding.EnemyRenderObserved){throw 'Enemy observer lacks a rendered source-Zone enemy.'}
                }
            }
            $attackerDeadline=[DateTime]::UtcNow.AddMinutes(25)
            $expectedEastRetirements=0;$previousRouteZone=21
            for($i=0;$i-le$enemyIndex;$i++){
                if($aPoints[$i].zone-eq23-and$previousRouteZone-ne23){$expectedEastRetirements++}
                $previousRouteZone=[int]$aPoints[$i].zone
            }
            if($expectedEastRetirements-lt1){throw 'Frozen lure route has no source East admission.'}
            $earlySession='';$earlyLureEntity='';$returnDeadline=$null
            $retiredActors=[Collections.Generic.HashSet[string]]::new()
            $transferIndex=-1;$returnIndex=-1;$wanderIndex=-1;$retireIndex=-1
            while([DateTime]::UtcNow-lt$attackerDeadline){
                if($enemyClients.A.HasExited-and-not(Test-Path $enemyResults.A)){throw 'Enemy lure client exited without evidence.'}
                if($enemyClients.B.HasExited){throw 'Enemy observer exited before return completion.'}
                $clientLogPath=Join-Path $runRoot 'client-EnemyReturnA.log'
                if(-not(Test-Path $clientLogPath)){Start-Sleep -Milliseconds 250;continue}
                $sessions=@([regex]::Matches((ReadSharedText $clientLogPath),'(?m)^\[Client\] Session accepted: sessionId=([a-fA-F0-9-]{36}), zoneId=21\s*$')|ForEach-Object {$_.Groups[1].Value}|Sort-Object -Unique)
                if($sessions.Count-gt1){throw 'Enemy lure client changed authenticated session.'}
                if($sessions.Count-eq0){Start-Sleep -Milliseconds 250;continue}
                $earlySession=$sessions[0];$sourceTransfer=[regex]::Escape($earlySession)
                if($earlySession-eq$holding.SessionId){throw 'Enemy lure and observer must have distinct sessions.'}
                # Retain only bounded-format decision/retirement lines for matching;
                # Unity stack traces and ordinary frame logs do not enter evidence.
                $eastLines=@([regex]::Matches((ReadSharedText (Join-Path $runRoot 'StarterTownEast.log')),'(?m)^(?:STAGE4_(?:ENEMY|TRANSFER)_TRACE [^\r\n]+|\[GatewayConnector\] Client left: sessionId=[^\r\n]+)')|Select-Object -Last 4096|ForEach-Object Value)
                $retireIndex=-1;$chaseIndex=-1;$transferIndex=-1;$returnIndex=-1;$wanderIndex=-1
                for($i=0;$i-lt$eastLines.Count;$i++){
                    if($eastLines[$i]-match "^\[GatewayConnector\] Client left: sessionId=$sourceTransfer, entityId=(\d+)$"){$retireIndex=$i;$earlyLureEntity=$Matches[1];[void]$retiredActors.Add($earlyLureEntity)}
                }
                if($retiredActors.Count-lt$expectedEastRetirements){Start-Sleep -Milliseconds 100;continue}
                if($retiredActors.Count-ne$expectedEastRetirements){throw 'Enemy lure source retirement ordinal differs from the frozen route.'}
                if($retireIndex-ge0){
                    for($i=$retireIndex-1;$i-ge0;$i--){
                        if($eastLines[$i]-match "^STAGE4_ENEMY_TRACE zone=StarterTownEast entity=(\d+) state=Chase .*target=$earlyLureEntity$"){$chaseIndex=$i;$enemyEntity=$Matches[1];break}
                    }
                }
                if($chaseIndex-ge0){
                    for($i=$chaseIndex+1;$i-le$retireIndex;$i++){
                        if($eastLines[$i]-match "^STAGE4_TRANSFER_TRACE session=$sourceTransfer zone=StarterTownEast target=StarterTown retry=(?:True|False) outcome=Sent$"){$transferIndex=$i;break}
                    }
                }
                if($transferIndex-ge0){
                    if($null-eq$returnDeadline){$returnDeadline=[DateTime]::UtcNow.AddSeconds(10)}
                    for($i=$transferIndex+1;$i-lt$eastLines.Count;$i++){
                        if($eastLines[$i]-match "^STAGE4_ENEMY_TRACE zone=StarterTownEast entity=$enemyEntity state=Return .*target=-1$"){$returnIndex=$i;break}
                    }
                    if($returnIndex-ge0){
                        for($i=$returnIndex+1;$i-lt$eastLines.Count;$i++){
                            if($eastLines[$i]-match "^STAGE4_ENEMY_TRACE zone=StarterTownEast entity=$enemyEntity state=Wander .*target=-1$"){$wanderIndex=$i;break}
                        }
                    }
                }
                if($wanderIndex-ge0){$chase=@($eastLines[$chaseIndex]);break}
                if($null-ne$returnDeadline-and[DateTime]::UtcNow-ge$returnDeadline){throw 'Exact retired lure enemy did not complete Return within ten seconds.'}
                Start-Sleep -Milliseconds 100
            }
            if($transferIndex-lt0-or$returnIndex-lt0-or$wanderIndex-lt0){throw 'Enemy source retirement, Chase, transfer and Return evidence timed out.'}
            $returnEnd=$eastLines[$wanderIndex]
            $distanceEvidence=[regex]::Match($returnEnd,'x=([-0-9.]+) z=([-0-9.]+) anchorX=([-0-9.]+) anchorZ=([-0-9.]+)')
            if(-not$distanceEvidence.Success){throw 'Enemy anchor coordinates missing.'}
            foreach($trace in @($chase[0],$eastLines[$returnIndex])){
                $anchorEvidence=[regex]::Match($trace,'anchorX=([-0-9.]+) anchorZ=([-0-9.]+)')
                if(-not$anchorEvidence.Success-or[double]$anchorEvidence.Groups[1].Value-ne[double]$distanceEvidence.Groups[3].Value-or[double]$anchorEvidence.Groups[2].Value-ne[double]$distanceEvidence.Groups[4].Value){throw 'Enemy anchor changed across Chase, transfer and Return.'}
            }
            $distance=[Math]::Sqrt([Math]::Pow([double]$distanceEvidence.Groups[1].Value-[double]$distanceEvidence.Groups[3].Value,2)+[Math]::Pow([double]$distanceEvidence.Groups[2].Value-[double]$distanceEvidence.Groups[4].Value,2))
            if($distance-gt1.0){throw 'Enemy Wander resumed before returning to anchor.'}
            [IO.File]::WriteAllLines((Join-Path $runRoot 'enemy-return-trace.log'),@($chase[0],$eastLines[$transferIndex],$eastLines[$retireIndex],$eastLines[$returnIndex],$returnEnd))
            $releasePath=$enemyResults.B+'.release'
            [IO.File]::WriteAllText($releasePath+'.tmp',[string]$enemyEntity)
            [IO.File]::Move($releasePath+'.tmp',$releasePath)
            [pscustomobject]@{session=$earlySession;lureEntity=[int]$earlyLureEntity;enemyEntity=[int]$enemyEntity;sourceZone=23;targetZone=21;expectedEastRetirements=$expectedEastRetirements;observedEastRetirements=$retiredActors.Count;anchorX=[double]$distanceEvidence.Groups[3].Value;anchorZ=[double]$distanceEvidence.Groups[4].Value;releaseUtc=[DateTime]::UtcNow.ToString('O');finalPublishedAtRelease=(Test-Path $enemyResults.A);returnDistance=$distance;traceLinesMax=4096;pollMilliseconds=100}|ConvertTo-Json -Depth 4|Set-Content -LiteralPath (Join-Path $runRoot 'enemy-return-early-trigger.json')
            # The early trigger is provisional. Final client evidence must bind it
            # to this route's exact authenticated source actor before any pass.
            while([DateTime]::UtcNow-lt$attackerDeadline-and-not(Test-Path $enemyResults.A)){
                if($enemyClients.A.HasExited){throw 'Enemy lure client exited without evidence.'}
                Start-Sleep -Milliseconds 250
            }
            if(-not(Test-Path $enemyResults.A)){throw 'Enemy lure route timed out.'}
            if(-not$enemyClients.A.WaitForExit(10000)-or$enemyClients.A.ExitCode-ne0){throw 'Enemy lure client did not exit successfully.'}
            $attack=Get-Content -Raw $enemyResults.A|ConvertFrom-Json
            if(-not$attack.Passed-or$attack.FinalZone-ne21-or$attack.CompletedPoints-ne$aPoints.Count){throw "Enemy lure route failed: $($attack.Failure)"}
            $lure=@($attack.Observations|Where-Object pointIndex -eq $enemyIndex)
            if($lure.Count-ne1-or$lure[0].zone-ne23-or[int]$lure[0].entity-ne[int]$earlyLureEntity-or$attack.InitialSessionId-ne$earlySession-or$attack.SessionId-ne$earlySession){throw 'Early enemy return trigger differs from the final exact lure actor/session.'}
            if(-not$enemyClients.B.WaitForExit(20000)-or$enemyClients.B.ExitCode-ne0){throw 'Enemy observer did not exit cleanly.'}
            $observer=Get-Content -Raw $enemyResults.B|ConvertFrom-Json
            foreach($role in @('A','B')){
                if(Select-String -LiteralPath (Join-Path $runRoot "client-EnemyReturn$role.log") -Pattern 'ParseException:|NullReferenceException:|MissingReferenceException:' -Quiet){
                    throw "EnemyReturn client $role raised a runtime exception."
                }
            }
            $returnCapture=$enemyResults.B+'.return.png'
            if(-not$observer.Passed-or$observer.FinalZone-ne23-or-not$observer.EnemyRenderObserved-or
               [int]$enemyEntity -notin @($observer.VisibleEnemyEntities)-or
               [int]$observer.ReleaseEnemyEntity-ne[int]$enemyEntity-or-not$observer.ReleaseEnemyRenderable-or
               [int]$observer.ReleaseAuthorityZone-ne23-or[int]$observer.ReleaseAuthorityHealth-le0-or
               $observer.ReleaseCapturePath-ne$returnCapture-or-not(Test-Path $returnCapture)-or
               (Get-Item -LiteralPath $returnCapture).Length-lt1000){
                throw 'Enemy observer lacks fresh same-entity render, live Zone authority, or completed return capture.'
            }
            $observedAnchorDistance=[Math]::Sqrt([Math]::Pow([double]$observer.ReleaseEnemyX-[double]$distanceEvidence.Groups[3].Value,2)+[Math]::Pow([double]$observer.ReleaseEnemyZ-[double]$distanceEvidence.Groups[4].Value,2))
            if($observedAnchorDistance-gt2.0){throw 'Rendered returned enemy is not at its authoritative anchor.'}
            SaveCanonicalProof 'after-EnemyReturn'
            $enemyDb=Get-Content -Raw (Join-Path $runRoot 'canonical-after-EnemyReturn.json')|ConvertFrom-Json
            foreach($session in @($attack.SessionId,$observer.SessionId)){
                $registration=@($enemyDb.session_registration|Where-Object auth_session_id -eq $session)
                if($registration.Count-ne1){throw 'Enemy lure canonical account missing.'}
                $account=[string]$registration[0].user_id
                AssertNoRewardCanonical $enemyDb $account "EnemyReturn$session"
                $placements=@($enemyDb.player_zone_placement|Where-Object user_id -eq $account)
                $active=@($placements|Where-Object state -eq 'Active')
                $expectedZone=if($session-eq$attack.SessionId){'StarterTown'}else{'StarterTownEast'}
                if($active.Count-ne1-or$active[0].zone_name-ne$expectedZone){throw 'EnemyReturn account lacks one exact current placement.'}
            }
            $attackerAccount=[string](@($enemyDb.session_registration|Where-Object auth_session_id -eq $attack.SessionId)[0].user_id)
            $eastPlacements=@($enemyDb.player_zone_placement|Where-Object{$_.user_id-eq$attackerAccount-and$_.zone_name-eq'StarterTownEast'})
            $retiredEast=@($eastPlacements|Where-Object{$_.state-eq'Closed'-and$_.close_reason-eq'Sealed'})
            $eastAdmissions=@($attack.Observations|Where-Object zone -eq 23|ForEach-Object entity|Sort-Object -Unique)
            if($eastAdmissions.Count-lt1-or$retiredEast.Count-ne$eastAdmissions.Count-or
               @($eastPlacements|Where-Object{$_.state-eq'Prepared'-or$_.state-eq'Active'}).Count-ne0-or
               (ReadSharedText (Join-Path $runRoot 'StarterTownEast.log'))-notmatch ('Client left: sessionId='+[regex]::Escape($attack.InitialSessionId)+', entityId='+[int]$lure[0].entity+'\b')){
                throw 'EnemyReturn source East placement or exact player actor was not retired.'
            }
            $caseResults+=@([pscustomobject]@{Case=$caseName;SessionId=$attack.SessionId;ObserverSessionId=$observer.SessionId;EnemyEntity=$enemyEntity;ReturnDistance=$distance;ObservedAnchorDistance=$observedAnchorDistance;ReturnCapture=$returnCapture;Passed=$true})
            Write-Host '[EnemyReturn] real two-client Chase, transfer, Return, anchor and reward evidence saved'
            continue
        }
        if(-not$caseMap.ContainsKey($caseName)){throw "Unknown negative case: $caseName"}
        $spec=$caseMap[$caseName]
        $targetIndex=-1
        for($i=0;$i-lt$routeDocument.roles.A.points.Count;$i++){
            if($routeDocument.roles.A.points[$i].pointId-eq$spec.location){$targetIndex=$i;break}
        }
        if($targetIndex-lt0){throw "Approved route lacks $($spec.location)"}
        $points=@(for($i=0;$i-le$targetIndex;$i++){
            $source=$routeDocument.roles.A.points[$i]
            [pscustomobject]@{x=[double]$source.x;y=[double]$source.y;z=[double]$source.z;zone=[int]$source.zone;action='Move';pointId='';waitSeconds=0}
        })
        $points[-1].action=$spec.action
        $points[-1].pointId=$spec.request
        $points[-1].waitSeconds=if($spec.ContainsKey('wait')){$spec.wait}else{0}
        $negativeRoute=Join-Path $runRoot "route-$caseName.json"
        [pscustomobject]@{schemaVersion=1;points=$points}|ConvertTo-Json -Depth 7|Set-Content $negativeRoute
        SaveCanonicalProof "before-$caseName"
        $resultPath=Join-Path $runRoot "result-$caseName.json"
        $clientLog=Join-Path $runRoot "client-$caseName.log"
        $envForClient=$clientEnv.Clone();$envForClient.SEAMLESS_USERNAME=[string]::Concat($user,'_',$caseName)
        $argsForClient=@('-force-d3d11','-autologin','-initialZoneName','StarterTown','-starterTownStage4NegativeCase',$caseName,'-starterTownStage4NegativeRoute',$negativeRoute,'-starterTownStage4NegativeResult',$resultPath,'-screen-width','960','-screen-height','540','-screen-fullscreen','0','-vs00EnableSelfDeathTest','-logFile',$clientLog)
        $client=StartOwned "Client-$caseName" $clientExe $argsForClient $envForClient $redactions
        $deadline=[DateTime]::UtcNow.AddMinutes(8)
        while([DateTime]::UtcNow-lt$deadline-and-not(Test-Path $resultPath)){
            if($client.HasExited){throw "Client $caseName exited without evidence."}
            Start-Sleep -Milliseconds 250
        }
        if(-not(Test-Path $resultPath)){throw "Timed out negative case $caseName."}
        if(-not$client.WaitForExit(10000)-or$client.ExitCode-ne0){throw "Client $caseName did not exit successfully."}
        $final=Get-Content -Raw $resultPath|ConvertFrom-Json
        if(-not$final.Passed-or$final.Case-ne$caseName-or$final.CompletedPoints-ne$points.Count-or[string]::IsNullOrWhiteSpace($final.SessionId)-or[string]::IsNullOrWhiteSpace($final.InitialSessionId)){
            throw "Negative runner failed $caseName : $($final.Failure)"
        }
        if(Select-String -LiteralPath $clientLog -Pattern 'ParseException:|NullReferenceException:|MissingReferenceException:' -Quiet){throw "Client exception in $caseName."}
        $observed=@($final.Observations)[-1]
        if($observed.zone-ne$points[-1].zone-or[math]::Abs($observed.authorityX-$observed.x)-gt1.5-or[math]::Abs($observed.authorityZ-$observed.z)-gt1.5){throw "Actual Zone observation missing in $caseName."}
        if($caseName -in @('GatherDead','ServiceDead')){
            $dead=$final.DeathRequest
            if($null-eq$dead-or$dead.action-ne$spec.action-or$dead.pointId-ne$spec.request-or
               [int]$dead.zone-ne[int]$points[-1].zone-or[int]$dead.entity-ne[int]$observed.entity-or
               ([int]$dead.health-gt0-and-not$dead.pendingRespawn)-or
               [double]$dead.probeAgeSeconds-lt0-or[double]$dead.probeAgeSeconds-ge0.5){
                throw "Fresh dead-state authority at request time missing in $caseName."
            }
        }
        SaveCanonicalProof "after-$caseName"
        $after=Get-Content -Raw (Join-Path $runRoot "canonical-after-$caseName.json")|ConvertFrom-Json
        $registrations=@($after.session_registration|Where-Object auth_session_id -eq $final.SessionId)
        if($registrations.Count-ne1){throw "Canonical account missing in $caseName."}
        $account=[string]$registrations[0].user_id
        $placements=@($after.player_zone_placement|Where-Object user_id -eq $account)
        $active=@($placements|Where-Object state -eq 'Active')
        $expectedActiveZone=($zones|Where-Object Id -eq $final.FinalZone).Name
        if($active.Count-ne1-or$active[0].zone_name-ne$expectedActiveZone){
            throw "Account $caseName has duplicate or incorrect Active placements."
        }
        if($caseName -in @('TransferRetry','GatherLostTerminal')){
            $sourceZone='StarterTown'
            $retired=@($placements|Where-Object{$_.zone_name-eq$sourceZone-and$_.state-eq'Closed'-and$_.close_reason-eq'Sealed'})
            $oldEntity=[int]@($final.Observations)[0].entity
            $sourceLog=ReadSharedText (Join-Path $runRoot ($sourceZone+'.log'))
            if($retired.Count-ne1-or$sourceLog-notmatch ('Client left: sessionId='+[regex]::Escape($final.InitialSessionId)+', entityId='+$oldEntity+'\b')){
                throw "Source placement or exact old actor was not retired in $caseName."
            }
        }
        $inventory=@($after.inventory_stack|Where-Object user_id -eq $account)
        $noReward=$caseName -notin @('GatherNear','GatherLostTerminal')
        if($noReward){AssertNoRewardCanonical $after $account $caseName}
        if($caseName -in @('GatherNear','GatherLostTerminal')){
            $herbs=@($inventory|Where-Object item_definition_id -eq 'material_herb')
            $potions=@($inventory|Where-Object item_definition_id -eq 'potion_small')
            if($inventory.Count-ne2-or$potions.Count-ne1-or[int]$potions[0].quantity-ne3-or
                $herbs.Count-ne1-or[int]$herbs[0].quantity-ne1-or$final.FinalCount-ne1){
                throw "Accepted $caseName did not preserve seed and create exactly one canonical herb."
            }
            $gatherResults=@($after.normal_command_result|Where-Object{$_.user_id-eq$account-and$_.operation-eq'Gather'})
            if($gatherResults.Count-ne1-or$gatherResults[0].outcome-ne'Ok'){throw "Accepted $caseName lacks one canonical Gather result."}
        }
        if($caseName-eq'GatherLostTerminal'){
            if(-not$final.TerminalDropped-or-not$final.Reconnected-or$final.Outcome-ne'ReplayedAccepted'-or$final.FinalCount-ne($final.InitialCount+1)){
                throw 'Lost Gather terminal did not recover exactly once.'
            }
        }
        if($caseName-eq'TransferRetry'){
            $sourceLog=ReadSharedText (Join-Path $runRoot 'StarterTown.log')
            $escaped=[regex]::Escape($final.InitialSessionId)
            if($sourceLog-notmatch "STAGE4_TRANSFER_TRACE session=$escaped .*outcome=SuppressedOnce" -or
               $sourceLog-notmatch "STAGE4_TRANSFER_TRACE session=$escaped .*retry=True outcome=Sent" -or
               $final.FinalZone-ne23){throw 'Suppressed first handoff did not retry into East.'}
        }
        if($caseName -in @('GatherNear','GatherFar','GatherOtherOwner','GatherGeneric','GatherDead','GatherLostTerminal')){
            $sourceLog=ReadSharedText (Join-Path $runRoot 'StarterTown.log')
            $outcome=if($caseName -in @('GatherNear','GatherLostTerminal')){'PermitAccepted'}else{'NodeOwnerRangeOrAliveRefused'}
            if($sourceLog-notmatch ('STAGE4_INTERACTION_TRACE kind=Gather zone=StarterTown session='+[regex]::Escape($final.InitialSessionId)+'.*outcome='+$outcome)){
                throw "Real Zone Gather decision not observed for $caseName."
            }
        }
        if($caseName -in @('ServiceNear','ServiceFar','ServiceDead')){
            $sourceLog=ReadSharedText (Join-Path $runRoot 'StarterTown.log')
            $outcome=if($caseName-eq'ServiceNear'){'Accepted'}else{'Refused'}
            if($sourceLog-notmatch ('STAGE4_INTERACTION_TRACE kind=Service zone=StarterTown session='+[regex]::Escape($final.InitialSessionId)+'.*outcome='+$outcome)){
                throw "Real Zone Service decision not observed for $caseName."
            }
        }
        $caseResults+=@([pscustomobject]@{Case=$caseName;SessionId=$final.SessionId;Account=$account;Outcome=$final.Outcome;Zone=$final.FinalZone;Passed=$true})
        Write-Host "[$caseName] real client and canonical evidence saved"
    }
    if((Get-FileHash $routes -Algorithm SHA256).Hash-ne$frozenRouteHash){throw 'Frozen route changed during acceptance.'}
    [pscustomobject]@{Passed=$true;Scenario='startertown-stage4-negative';CompletedUtc=[DateTime]::UtcNow.ToString('O');UnityBuildRoot=$buildRoot;RouteSha256=$frozenRouteHash;CatalogFingerprint=$stage4.catalogFingerprint;Stage4ManifestSha256=(Get-FileHash $stage4Path -Algorithm SHA256).Hash;ProfileSha256=(Get-FileHash $profilePath -Algorithm SHA256).Hash;ArtifactHashes=$artifactHashes;BuildStamp=$buildStamp;Cases=$caseResults;RunRoot=$runRoot}|ConvertTo-Json -Depth 8|Set-Content (Join-Path $runRoot 'manifest.json')} finally { StopOwned }
