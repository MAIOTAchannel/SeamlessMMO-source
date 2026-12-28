#requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string]$UnityBuildRoot,[Parameter(Mandatory)][string]$RoutePath,[string]$ArtifactRoot='outputs/startertown-zone-stage4-20260930')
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
    foreach($table in @('player_root','session_registration','wallet','inventory_stack','player_status','player_equipment','player_quest','player_quest_summary','player_quest_objective','player_gather_cooldown','normal_command_result','player_zone_placement','guild_state','guild_member','enemy_kill_count','reward_event_result')) {
        $json=Psql $pg "SELECT COALESCE(json_agg(row_to_json(t) ORDER BY row_to_json(t)::text),'[]'::json) FROM trade_proof.$table t;" -ReturnJson
        $proof[$table]=$json|ConvertFrom-Json
    }
    $proof|ConvertTo-Json -Depth 24|Set-Content (Join-Path $runRoot "canonical-$label.json")
}
function AssertRabbitRetreatHold([hashtable]$results,[hashtable]$progress,[object]$a,[object]$b) {
    $proofPath=Join-Path $runRoot 'gameplay-rabbit-retreat-hold.json'
    $series=@{A=[Collections.Generic.List[object]]::new();B=[Collections.Generic.List[object]]::new()}
    $anchors=@{A=$a;B=$b};$last=@{};$holdHealth=@{};$stable=@{A=0;B=0};$baseline=@{};$appended=@{};$passed=$false;$failure=''
    $logPaths=@((Join-Path $runRoot 'client-gameplay-A.log'),(Join-Path $runRoot 'client-gameplay-B.log'),(Join-Path $runRoot 'StarterTownSouth.log'))
    $watch=[Diagnostics.Stopwatch]::StartNew();$holdStarted=-1.0;$flushStarted=-1.0
    try {
        foreach($path in $logPaths){$baseline[$path]=(ReadSharedText $path).Length}
        foreach($role in @('A','B')) {
            $anchor=$anchors[$role]
            $ready=ReadSharedText ($results[$role]+'.ready.json')|ConvertFrom-Json
            if($anchor.zone-ne24-or$anchor.entity-lt0-or$anchor.health-le0-or$ready.role-ne$role-or$ready.mode-ne'gameplay'-or$ready.checkpoint-ne'enemy-horn-rabbit'-or$ready.zone-ne$anchor.zone-or$ready.entity-ne$anchor.entity-or$ready.sessionId-ne$progress[$role].SessionId){throw "Rabbit hold ready binding mismatch: $role."}
        }
        # Runtime diagnostics are emitted once a second. Poll at 250 ms, but count only
        # advancing elapsed values. Both series must independently span the full hold.
        while($watch.Elapsed.TotalSeconds-lt18) {
            $now=$watch.Elapsed.TotalSeconds;$allReady=$true
            foreach($role in @('A','B')) {
                $path=$results[$role]+'.runtime.json'
                $diagnostic=ReadSharedText $path|ConvertFrom-Json
                $anchor=$anchors[$role]
                foreach($name in @('elapsed','probeAge','probeHealth','x','y','z','authorityX','authorityY','authorityZ','moveInputX','moveInputY')) {
                    if($null-eq$diagnostic.PSObject.Properties[$name]-or$null-eq$diagnostic.$name-or[double]::IsNaN([double]$diagnostic.$name)-or[double]::IsInfinity([double]$diagnostic.$name)){throw "Rabbit hold invalid numeric diagnostic: $role/$name."}
                }
                if($diagnostic.role-ne$role-or$diagnostic.mode-ne'gameplay'-or$diagnostic.checkpoint-ne'enemy-horn-rabbit'-or$diagnostic.currentZone-ne$anchor.zone-or$diagnostic.localEntity-ne$anchor.entity-or$diagnostic.probeZone-ne$anchor.zone-or$diagnostic.sessionState-ne'Connected'-or-not$diagnostic.hasLocalEntity-or-not$diagnostic.hasLocalObject-or$diagnostic.failure){throw "Rabbit hold runtime binding mismatch: $role."}
                if(-not$diagnostic.awaitingAck-or$diagnostic.capturePending-or$diagnostic.rendezvousPending) {
                    if($holdStarted-ge0){throw "Rabbit hold client left stationary ack: $role."}
                    $allReady=$false;continue
                }
                if($diagnostic.probeAge-lt0-or$diagnostic.probeAge-ge1-or([DateTime]::UtcNow-(Get-Item -LiteralPath $path).LastWriteTimeUtc).TotalSeconds-gt1.25-or$diagnostic.probeHealth-le0-or$diagnostic.probeHealth-lt$anchor.health-or$diagnostic.moveInputX-ne0-or$diagnostic.moveInputY-ne0){throw "Rabbit hold stale/dead/damaged/moving diagnostic: $role."}
                if($holdStarted-ge0-and$diagnostic.probeHealth-ne$holdHealth[$role]){throw "Rabbit hold health changed: $role."}
                # Some runtime schemas expose pending flags; never invent an absent field.
                foreach($flag in @('pendingRespawn','pendingDeath','probePendingRespawn')) {
                    if($null-ne$diagnostic.PSObject.Properties[$flag]-and$diagnostic.$flag){throw "Rabbit hold pending death/respawn: $role."}
                }
                $authorityError=[Math]::Sqrt([Math]::Pow($diagnostic.x-$diagnostic.authorityX,2)+[Math]::Pow($diagnostic.y-$diagnostic.authorityY,2)+[Math]::Pow($diagnostic.z-$diagnostic.authorityZ,2))
                $clientDrift=[Math]::Sqrt([Math]::Pow($diagnostic.x-$anchor.x,2)+[Math]::Pow($diagnostic.z-$anchor.z,2))
                $authorityDrift=[Math]::Sqrt([Math]::Pow($diagnostic.authorityX-$anchor.authorityX,2)+[Math]::Pow($diagnostic.authorityZ-$anchor.authorityZ,2))
                if($authorityError-gt1.5-or$clientDrift-gt.45-or$authorityDrift-gt.45){throw "Rabbit hold retreat position diverged: $role."}
                if($last.ContainsKey($role)) {
                    if($diagnostic.elapsed-lt$last[$role].elapsed-or$diagnostic.probeHealth-lt$last[$role].probeHealth){throw "Rabbit hold elapsed/health regressed: $role."}
                    if($diagnostic.elapsed-eq$last[$role].elapsed){continue}
                    if($diagnostic.elapsed-$last[$role].elapsed-gt1.5){throw "Rabbit hold diagnostic gap: $role."}
                    if($diagnostic.probeHealth-eq$last[$role].probeHealth){$stable[$role]++}else{$stable[$role]=0}
                }
                $last[$role]=$diagnostic
                if($holdStarted-ge0){$series[$role].Add([pscustomobject]@{wallSeconds=$now;elapsed=$diagnostic.elapsed;zone=$diagnostic.currentZone;entity=$diagnostic.localEntity;health=$diagnostic.probeHealth;probeAge=$diagnostic.probeAge;x=$diagnostic.x;y=$diagnostic.y;z=$diagnostic.z;authorityX=$diagnostic.authorityX;authorityY=$diagnostic.authorityY;authorityZ=$diagnostic.authorityZ;authorityError=$authorityError;clientDrift=$clientDrift;authorityDrift=$authorityDrift})}
            }
            foreach($path in $logPaths) {
                $text=ReadSharedText $path
                if($text.Length-lt$baseline[$path]){throw 'Rabbit hold log was truncated.'}
                $newText=$text.Substring($baseline[$path]);$hits=[Collections.Generic.List[string]]::new()
                foreach($role in @('A','B')) {
                    $id=[regex]::Escape([string]$anchors[$role].entity)
                    $pattern='(?m)^.*(?:\[ClientCombatSystem\] Damaged: entityId='+$id+', attacker=-?\d+, amount=[1-9]\d*\b|\[ClientCombatSystem\] Damaged: entityId='+$id+',[^\r\n]*\(suppressed [1-9]\d*\)|\[ClientCombatSystem\] Died: entityId='+$id+',|\[GatewayConnector\] Player died: entityId='+$id+',).*$'
                    foreach($match in [regex]::Matches($newText,$pattern)){$hits.Add($match.Value)}
                }
                $appended[[IO.Path]::GetFileName($path)]=[pscustomobject]@{baselineCharacters=$baseline[$path];endCharacters=$text.Length;ownDamageOrDeath=@($hits)}
                if($hits.Count){throw 'Rabbit hold own entity damage/death or suppressed combat evidence.'}
            }
            if($holdStarted-lt0-and$allReady-and$stable.A-ge1-and$stable.B-ge1) {
                $holdStarted=$now;foreach($role in @('A','B')){$holdHealth[$role]=$last[$role].probeHealth}
                # The first counted sample must be obtained after this common start.
                $last.Clear()
            }elseif($holdStarted-lt0-and$now-gt3){throw 'Rabbit hold did not obtain both stationary ack diagnostics.'}
            $covered=$holdStarted-ge0-and($now-$holdStarted)-ge10
            foreach($role in @('A','B')) {
                $samples=$series[$role]
                if($samples.Count-lt11-or($samples[-1].elapsed-$samples[0].elapsed)-lt10){$covered=$false}
            }
            if($covered-and$flushStarted-lt0){$flushStarted=$now}
            # Include a fresh health sample after the end and allow throttled/delayed
            # combat notifications to flush while the same ack remains withheld.
            if($flushStarted-ge0-and($now-$flushStarted)-ge1.25) {
                if($series.A[-1].wallSeconds-gt$flushStarted-and$series.B[-1].wallSeconds-gt$flushStarted){$passed=$true;break}
            }
            Start-Sleep -Milliseconds 250
        }
        if(-not$passed){throw 'Rabbit hold lacks full ten-second distinct diagnostics and post-window health evidence.'}
    } catch {$failure=$_.Exception.Message;throw} finally {
        $watch.Stop()
        [pscustomobject]@{checkpoint='enemy-horn-rabbit';requiredSeconds=10;pollMilliseconds=250;requiredDistinctSamplesPerClient=11;requiredAuthorityErrorMax=1.5;requiredHorizontalDriftMax=.45;holdStartWallSeconds=$holdStarted;flushStartWallSeconds=$flushStarted;totalWallSeconds=$watch.Elapsed.TotalSeconds;sessionA=$progress.A.SessionId;sessionB=$progress.B.SessionId;anchors=$anchors;holdHealth=$holdHealth;healthMustRemainEqual=$true;samples=$series;logs=$appended;passed=$passed;failure=$failure}|ConvertTo-Json -Depth 10|Set-Content -LiteralPath $proofPath
    }
}

function AssertCombatRewards([object]$clientResult,[object]$database,[object]$rewardCatalog,[object]$questCatalog) {
    $registration=@($database.session_registration|Where-Object auth_session_id -eq $clientResult.SessionId)
    if($registration.Count-ne1){throw 'Combat session must resolve to one canonical account.'}
    $account=$registration[0].user_id
    $kindMap=@{startertown_slime='startertown_slime';startertown_horn_rabbit='startertown_horn_rabbit';startertown_wild_boar='startertown_wild_boar'}
    $deaths=@($clientResult.deaths)
    if(@($deaths|Group-Object zone,entity|Where-Object Count -ne 1).Count){throw 'Duplicate observed enemy death identity.'}
    $observed=@{};[long]$expectedExperience=0
    foreach($death in $deaths){
        if(-not$kindMap.ContainsKey([string]$death.kind)-or$death.entity-lt0-or$death.killer-lt0-or$death.zone-notin@(22,23,24)){throw 'Invalid observed enemy death.'}
        $ownerZone=switch($death.kind){'startertown_slime'{23};'startertown_horn_rabbit'{24};'startertown_wild_boar'{22}}
        if($death.zone-ne$ownerZone-or@($clientResult.checkpoints|Where-Object {$_.zone-eq$death.zone-and$_.entity-eq$death.killer}).Count-eq0){throw 'Observed death has wrong owner or killer binding.'}
        $enemyId=$kindMap[[string]$death.kind]
        if(-not$observed.ContainsKey($enemyId)){$observed[$enemyId]=0}
        $observed[$enemyId]++
        $reward=@($rewardCatalog.rewards|Where-Object enemyId -eq $enemyId)
        if($reward.Count-ne1){throw 'Missing exact enemy reward catalog entry.'}
        $expectedExperience+=[long]$reward[0].experience
    }
    if($clientResult.Role-eq'A'-and@($kindMap.Values|Where-Object {-not$observed.ContainsKey($_)}).Count){throw 'Missing a required enemy species death.'}
    $kills=@($database.enemy_kill_count|Where-Object user_id -eq $account)
    if($kills.Count-ne$observed.Count){throw 'Canonical enemy species differ from observed deaths.'}
    foreach($kill in $kills){if(-not$observed.ContainsKey([string]$kill.enemy_id)-or$kill.kill_count-ne$observed[[string]$kill.enemy_id]){throw 'Canonical kill count differs from observed deaths.'}}
    $events=@($database.reward_event_result|Where-Object {$_.user_id-eq$account-and$_.event_kind-eq'EnemyKilled'})
    if($events.Count-ne$deaths.Count-or@($events|Group-Object event_id|Where-Object Count -ne 1).Count-or@($events|Group-Object placement_id,event_sequence|Where-Object Count -ne 1).Count){throw 'Enemy reward event count or identity differs from observed deaths.'}
    $previousKills=@{};$revisions=[Collections.Generic.HashSet[long]]::new()
    foreach($event in @($events|Sort-Object {$_.payload.ProgressRevision})){
        $payload=$event.payload
        if($event.outcome-ne'Ok'-or$payload.Outcome-ne'Ok'-or$payload.Recorded-ne$true-or$payload.EventId-ne$event.event_id-or$event.response_kind-ne'ProgressServerEventResponse'-or$event.response_version-ne2-or$payload.Player.UserId-ne$account-or$payload.ProgressRevision-lt1-or$payload.Player.ProgressRevision-ne$payload.ProgressRevision-or-not$revisions.Add([long]$payload.ProgressRevision)){throw 'Invalid recorded enemy reward result.'}
        $placements=@($database.player_zone_placement|Where-Object {$_.placement_id-eq$event.placement_id-and$_.user_id-eq$account-and$_.session_epoch-eq$registration[0].session_epoch})
        if($placements.Count-ne1){throw 'Enemy reward placement does not resolve to this account/session.'}
        $vector=@{};$changedKind='';$increments=0
        foreach($kill in @($payload.Player.EnemyKills)){
            if(-not$kindMap.ContainsKey([string]$kill.EnemyId)-or$vector.ContainsKey([string]$kill.EnemyId)-or$kill.Count-lt1){throw 'Invalid enemy reward kill vector.'}
            $vector[[string]$kill.EnemyId]=[int]$kill.Count
        }
        foreach($kind in $kindMap.Keys){
            $old=if($previousKills.ContainsKey($kind)){$previousKills[$kind]}else{0}
            $current=if($vector.ContainsKey($kind)){$vector[$kind]}else{0}
            if($current-eq$old+1){$increments++;$changedKind=$kind}elseif($current-ne$old){throw 'Enemy reward kill vector does not advance once.'}
        }
        $ownerName=switch($changedKind){'startertown_slime'{'StarterTownEast'};'startertown_horn_rabbit'{'StarterTownSouth'};'startertown_wild_boar'{'StarterTownWest'}}
        if($increments-ne1-or$placements[0].zone_name-ne$ownerName){throw 'Enemy reward kind differs from placement owner.'}
        $previousKills=$vector
    }
    foreach($kind in $observed.Keys){if(-not$previousKills.ContainsKey($kind)-or$previousKills[$kind]-ne$observed[$kind]){throw 'Final event kill vector differs from observed deaths.'}}
    $questSummary=@($database.player_quest_summary|Where-Object user_id -eq $account)
    if($questSummary.Count-ne1){throw 'Missing canonical quest XP summary.'}
    [long]$claimedExperience=$questSummary[0].claimed_experience
    [long]$catalogQuestExperience=0
    foreach($quest in @($database.player_quest|Where-Object {$_.user_id-eq$account-and$_.status-eq3})){
        $definition=@($questCatalog.quests|Where-Object id -eq $quest.quest_id)
        if($definition.Count-ne1){throw 'Missing claimed quest catalog entry.'}
        $catalogQuestExperience+=[long]$definition[0].rewardExperience
    }
    if($claimedExperience-ne$catalogQuestExperience){throw 'Canonical claimed quest XP differs from quest catalog.'}
    foreach($row in @($database.normal_command_result)+@($database.reward_event_result)){
        if($row.user_id-eq$account-and$row.payload.Player-and[long]$row.payload.Player.ClaimedExperience-gt$claimedExperience){throw 'Response claims XP absent from canonical quest summary.'}
    }
    $expectedExperience+=$claimedExperience
    $status=@($database.player_status|Where-Object user_id -eq $account)
    if($status.Count-ne1){throw 'Missing canonical combat status.'}
    [long]$totalExperience=[long]$status[0].experience_within_level+50L*[long]$status[0].level*([long]$status[0].level-1)
    if($totalExperience-ne$expectedExperience){throw 'Canonical XP differs from catalog enemy rewards and claimed quest XP.'}
    [pscustomobject]@{role=$clientResult.Role;account=$account;observedDeaths=$deaths.Count;recordedEvents=$events.Count;enemyExperience=($expectedExperience-$claimedExperience);questExperience=$claimedExperience;totalExperience=$totalExperience;passed=$true}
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
    $token=[Guid]::NewGuid().ToString('N');$server=[Guid]::NewGuid().ToString('N');$key=[Guid]::NewGuid().ToString('N');$progressSecret=[Guid]::NewGuid().ToString('N');$active=[Guid]::NewGuid().ToString('N');$recovery=[Guid]::NewGuid().ToString('N');$validator=[Guid]::NewGuid().ToString('N');$handoff=[Convert]::ToBase64String([Guid]::NewGuid().ToByteArray()+[Guid]::NewGuid().ToByteArray());$pgPassword=[Guid]::NewGuid().ToString('N');$password=[Guid]::NewGuid().ToString('N');$user="town4_$($s.Substring(0,12))"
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
    $gateway=@{STARTERTOWN_GAMEPLAY_ENABLED='true';STARTERTOWN_GAMEPLAY_DIAGNOSTICS='true';GATEWAY_ENVIRONMENT='Production';GATEWAY_PROGRESS_MODE='remote';GATEWAY_ID="town4-gateway-$s";AUTH_TOKEN_SECRET=$token;GATEWAY_SERVER_SECRET=$server;GATEWAY_CONNECTION_KEY=$key;GATEWAY_UDP_PORT=$gatewayPort;GATEWAY_ZONE_UDP_PORT=$zonePort;GATEWAY_METRICS_PORT=$metricsPort;ZONEMANAGER_ADDRESS=$zmAddress;GATEWAY_REALTIME_STORE='redis';GATEWAY_REDIS_CONNECTION_STRING="127.0.0.1:$redisPort";GATEWAY_REDIS_PREFIX=$prefix;PROGRESS_SERVICE_ADDRESS=$progressAddress;PROGRESS_SERVICE_SECRET=$progressSecret;ZONE_OUTBOX_LEASE_VALIDATOR_SECRET=$validator;ZONE_TRANSFER_HANDOFF_SECRET=$handoff;GATEWAY_VS00_ENABLE_TEST_COMMANDS='true';ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS='4';GATEWAY_MAX_REGISTERED_ZONES='4';ITEM_CATALOG_PATH=(Join-Path $builds.Gateway.O 'items.json');QUEST_CATALOG_PATH=(Join-Path $builds.Gateway.O 'quests.json');SKILL_CATALOG_PATH=(Join-Path $builds.Gateway.O 'skills.json')}
    [void](StartOwned 'GatewayRemote' 'dotnet' @('exec',$builds.Gateway.Path) $gateway $redactions);WaitTcp $metricsPort
    $outbox=@{STARTERTOWN_GAMEPLAY_ENABLED='true';ZONE_OUTBOX_LEASE_ADDRESS=$zmAddress;ZONE_OUTBOX_LEASE_ACTIVE_CREDENTIAL=$active;ZONE_OUTBOX_LEASE_RECOVERY_CREDENTIAL=$recovery;ZONE_OUTBOX_MAX_ACTIVE_PLACEMENTS='4';ZONE_OUTBOX_MAX_CURRENT_GATEWAY_PEERS='4';ZONE_OUTBOX_MAX_PENDING_EVENTS='32';ZONE_OUTBOX_MAX_PENDING_PAYLOAD_BYTES='262144';ZONE_OUTBOX_MAX_OLDEST_AGE_SECONDS='300';ZONE_OUTBOX_MAX_JOURNAL_BYTES='1048576';GATEWAY_SERVER_SECRET=$server;GATEWAY_CONNECTION_KEY=$key;ZONEMANAGER_ADDRESS=$zmAddress;ZONE_TRANSFER_HANDOFF_SECRET=$handoff;SKILL_CATALOG_PATH=(Join-Path $builds.Gateway.O 'skills.json')}
    foreach($zone in $zones){$e=$outbox.Clone();$e.ZONE_OUTBOX_STORAGE_ROOT=Join-Path $runRoot "outbox/$($zone.Id)";[void][IO.Directory]::CreateDirectory($e.ZONE_OUTBOX_STORAGE_ROOT);[void](StartOwned $zone.Name $zone.Exe @('-batchmode','-nographics','-zonePort',"$($zone.Port)",'-zoneName',$zone.Name,'-zoneIntId',"$($zone.Id)",'-metricsPort',"$($zone.MetricsPort)",'-vs00EnableSelfDeathTest','-starterTownStage4InteractionTrace','true','-starterTownStage4MovementTraceEntity','all','-starterTownStage4PhysicsTraceEntity','all','-logFile',(Join-Path $runRoot "$($zone.Name).log")) $e $redactions)}
    $deadline=[DateTime]::UtcNow.AddSeconds(90);$ready=$false
    while([DateTime]::UtcNow-lt$deadline){
        try{$snapshot=Invoke-RestMethod -Uri "$zmAddress/api/zones" -TimeoutSec 3;$registered=@($snapshot.zones|ForEach-Object{$_.servers}|Where-Object{$_.expiresInSec-gt0});$log=Get-Content -Raw (Join-Path $runRoot 'GatewayRemote.stdout.log');$ready=$registered.Count-eq4
            foreach($zone in $zones){$matches=@($registered|Where-Object{$_.runtimeZoneId-eq$zone.Id-and$_.zoneName-eq$zone.Name-and$_.port-eq$zone.Port});if($matches.Count-ne1-or$log-notmatch "Zone registered: zone=$($zone.Id), name=$($zone.Name),"){$ready=$false}}
            if($ready){$snapshot|ConvertTo-Json -Depth 20|Set-Content (Join-Path $runRoot 'registry.json');break}
        }catch{}
        Start-Sleep -Milliseconds 300
    }
    if(-not$ready){throw 'Four real Unity zones did not register.'}
    $clientEnv=@{STARTERTOWN_GAMEPLAY_ENABLED='true';SEAMLESS_AUTH_SERVER="http://127.0.0.1:$authPort";SEAMLESS_GATEWAY="127.0.0.1:$gatewayPort";GATEWAY_CONNECTION_KEY=$key;SEAMLESS_USERNAME=$user;SEAMLESS_PASSWORD=$password;SEAMLESS_AUTOLOGIN='true'}
    $accounts=@{A=$user+'_a';B=$user+'_b'}
    $previous=@{}
    $retireBaseline=@{}
    foreach($mode in @('gameplay','relogin')) {
        $clients=@{};$results=@{};$acknowledged=0;$rejectionsAtPrevious=$null
        foreach($role in @('A','B')) {
            $results[$role]=Join-Path $runRoot "$mode-$role.json"
            $envForClient=$clientEnv.Clone();$envForClient.SEAMLESS_USERNAME=$accounts[$role]
            $argsForClient=@('-force-d3d11','-autologin','-initialZoneName','StarterTown','-starterTownStage4Role',$role,'-starterTownStage4Mode',$mode,'-starterTownStage4Routes',$routes,'-starterTownStage4Result',$results[$role],'-starterTownStage4PeerResult',(Join-Path $runRoot ($mode+'-'+$(if($role-eq'A'){'B'}else{'A'})+'.json')),'-screen-width','960','-screen-height','540','-screen-fullscreen','0','-vs00EnableSelfDeathTest','-logFile',(Join-Path $runRoot "client-$mode-$role.log"))
            if($mode-eq'relogin'){$argsForClient+=@('-starterTownStage4ExpectedState',$previous[$role])}
            $clients[$role]=StartOwned "Client-$mode-$role" $clientExe $argsForClient $envForClient $redactions
        }
        $deadline=[DateTime]::UtcNow.AddMinutes(75)
        while([DateTime]::UtcNow-lt$deadline) {
            $progress=@{};$completed=0
            foreach($role in @('A','B')) {
                if(Test-Path $results[$role]) {
                    $final=Get-Content -Raw $results[$role]|ConvertFrom-Json
                    if(-not$final.Passed){throw "Stage4 $mode/$role failed: $($final.Failure)"}
                    $completed++
                }elseif($clients[$role].HasExited){throw "Client $mode/$role exited without evidence."}
                $progressPath=$results[$role]+'.progress.json'
                if(Test-Path $progressPath){try{$progress[$role]=Get-Content -Raw $progressPath|ConvertFrom-Json}catch{}}
            }
            if($completed-eq2){break}
            if($progress.Count-eq2-and$progress.A.checkpoints.Count-gt$acknowledged-and$progress.B.checkpoints.Count-gt$acknowledged) {
                $a=$progress.A.checkpoints[$acknowledged];$b=$progress.B.checkpoints[$acknowledged]
                if($a.checkpoint-ne$b.checkpoint){throw 'Clients disagree on checkpoint ordering.'}
                if($mode-eq'gameplay'-and$a.checkpoint-ne$expectedCheckpoints[$acknowledged]){throw 'Unexpected Stage4 checkpoint.'}
                if(-not$a.peerRenderable-or-not$b.peerRenderable-or$a.peerEntity-ne$b.entity-or$b.peerEntity-ne$a.entity){throw 'Clients do not render each other at the checkpoint.'}
                $peerErrorA=[Math]::Sqrt([Math]::Pow($a.peerX-$b.x,2)+[Math]::Pow($a.peerY-$b.y,2)+[Math]::Pow($a.peerZ-$b.z,2))
                $peerErrorB=[Math]::Sqrt([Math]::Pow($b.peerX-$a.x,2)+[Math]::Pow($b.peerY-$a.y,2)+[Math]::Pow($b.peerZ-$a.z,2))
                if($peerErrorA-gt2-or$peerErrorB-gt2){throw 'Peer replica position differs from the other real client.'}
                if([string]::IsNullOrWhiteSpace($progress.A.SessionId)-or[string]::IsNullOrWhiteSpace($progress.B.SessionId)-or$progress.A.SessionId-eq$progress.B.SessionId){throw 'Two distinct authenticated sessions required.'}
                $expected=@{};foreach($zone in $zones){$expected[$zone.Name]=[int]($a.zone-eq$zone.Id)+[int]($b.zone-eq$zone.Id)}
                $settle=[DateTime]::UtcNow.AddSeconds(10);$passed=$false;$counts=@{}
                while([DateTime]::UtcNow-lt$settle) {
                    $passed=$true
                    foreach($zone in $zones){
                        $metrics=(Invoke-WebRequest -Uri "http://127.0.0.1:$($zone.MetricsPort)/metrics" -TimeoutSec 3).Content
                        if($metrics-notmatch '(?m)^zoneserver_active_players (\d+)\s*$'){throw 'Missing active player metric.'}
                        $counts[$zone.Name]=[int]$Matches[1]
                        if($counts[$zone.Name]-ne$expected[$zone.Name]){$passed=$false}
                    }
                    if($passed){break};Start-Sleep -Milliseconds 200
                }
                [pscustomobject]@{mode=$mode;checkpoint=$a.checkpoint;A=$a;B=$b;sessionA=$progress.A.SessionId;sessionB=$progress.B.SessionId;expected=$expected;counts=$counts;passed=$passed}|ConvertTo-Json -Depth 8|Set-Content (Join-Path $runRoot "$mode-checkpoint-$acknowledged.json")
                if(-not$passed){throw "Two-client ownership mismatch at $($a.checkpoint)."}
                $gatewayMetrics=(Invoke-WebRequest -Uri "http://127.0.0.1:$metricsPort/metrics" -TimeoutSec 3).Content
                if($gatewayMetrics-notmatch '(?m)^gateway_gameplay_sender_rejections_total (\d+)\s*$'){throw 'Missing sender-rejection metric.'}
                $rejections=[int]$Matches[1]
                if($a.checkpoint-eq'security-probe'-and$null-ne$rejectionsAtPrevious) {
                    # A client capture does not acknowledge delivery to the Gateway. Keep the
                    # same three-rejection requirement while waiting for asynchronous receipt.
                    $rejectionDeadline=[DateTime]::UtcNow.AddSeconds(5)
                    while($rejections-lt($rejectionsAtPrevious+3)-and[DateTime]::UtcNow-lt$rejectionDeadline) {
                        Start-Sleep -Milliseconds 100
                        $gatewayMetrics=(Invoke-WebRequest -Uri "http://127.0.0.1:$metricsPort/metrics" -TimeoutSec 3).Content
                        if($gatewayMetrics-notmatch '(?m)^gateway_gameplay_sender_rejections_total (\d+)\s*$'){throw 'Missing sender-rejection metric.'}
                        $rejections=[int]$Matches[1]
                    }
                }
                [IO.File]::WriteAllText((Join-Path $runRoot "$mode-checkpoint-$acknowledged.metrics"),$gatewayMetrics)
                if($a.checkpoint-eq'security-probe'-and($null-eq$rejectionsAtPrevious-or$rejections-lt($rejectionsAtPrevious+3))){throw "Three forged gameplay requests were not rejected at the Gateway: previous=$rejectionsAtPrevious current=$rejections."}
                $rejectionsAtPrevious=$rejections
                SaveCanonicalProof "$mode-checkpoint-$acknowledged"
                if($mode-eq'gameplay'-and$a.checkpoint-eq'enemy-horn-rabbit'){AssertRabbitRetreatHold $results $progress $a $b}
                $acknowledged++
                foreach($role in @('A','B')){[IO.File]::WriteAllText($results[$role]+'.ack',[string]$acknowledged)}
                Write-Host "[$mode] $($a.checkpoint): verified two current owners"
            }
            Start-Sleep -Milliseconds 250
        }
        foreach($role in @('A','B')) {
            if(-not(Test-Path $results[$role])){throw "Timed out $mode/$role."}
            if(-not$clients[$role].WaitForExit(10000)-or$clients[$role].ExitCode-ne0){throw "Client $mode/$role did not exit successfully."}
            $final=Get-Content -Raw $results[$role]|ConvertFrom-Json
            if(-not$final.Passed){throw "Scenario failed: $($final.Failure)"}
            if($final.Mode-ne$mode-or$final.Role-ne$role){throw 'Result mode/role mismatch.'}
            if($mode-eq'relogin'-and($acknowledged-ne1-or$final.checkpoints.Count-ne1-or$final.checkpoints[0].checkpoint-ne'relogin-state')){throw 'Relogin occupancy checkpoint was not acknowledged.'}
            if($mode-eq'gameplay'){
                if($final.completedPoints-ne$routeDocument.roles.$role.points.Count-or($final.checkpoints.checkpoint-join'|')-ne($expectedCheckpoints-join'|')-or$acknowledged-ne$expectedCheckpoints.Count){throw "Incomplete Stage4 coverage for $role."}
                if($role-eq'A'){
                    $completedGathers=@($final.actions|Where-Object {$_-like'Gather:*:granted'}|ForEach-Object {($_-split':')[1]}|Sort-Object)
                    if(($completedGathers-join'|')-ne($gathers-join'|')){throw 'Missing successful gathering action evidence.'}
                }
            }
            if(Select-String -LiteralPath (Join-Path $runRoot "client-$mode-$role.log") -Pattern 'ParseException:|NullReferenceException:|MissingReferenceException:' -Quiet){throw "Client exception $mode/$role."}
            if($mode-eq'gameplay'){
                $previous[$role]=$results[$role]
                $source=($zones|Where-Object Id -eq $final.checkpoints[-1].zone).Name
                $retireBaseline[$role]=[regex]::Matches((ReadSharedText (Join-Path $runRoot ($source+'.log'))),'Client left: sessionId='+[regex]::Escape($final.SessionId)+',').Count
            }
            else {
                $old=Get-Content -Raw $previous[$role]|ConvertFrom-Json
                if($final.SessionId-eq$old.SessionId){throw 'Fresh authentication must issue new session.'}
                $source=($zones|Where-Object Id -eq $old.checkpoints[-1].zone).Name
                $retired=[regex]::Matches((ReadSharedText (Join-Path $runRoot ($source+'.log'))),'Client left: sessionId='+[regex]::Escape($old.SessionId)+',').Count
                if($retired-le$retireBaseline[$role]){throw "Old authenticated owner $role was not retired."}
            }
        }
        SaveCanonicalProof "$mode-final"
        $canonical=Get-Content -Raw (Join-Path $runRoot "canonical-$mode-final.json")|ConvertFrom-Json
        $clientDbProof=@(foreach($role in @('A','B')){AssertCanonicalClient (Get-Content -Raw $results[$role]|ConvertFrom-Json) $canonical})
        $clientDbProof|ConvertTo-Json -Depth 6|Set-Content (Join-Path $runRoot "client-canonical-$mode.json")
        if($mode-eq'gameplay'){
            $rewardCatalog=Get-Content -Raw (Join-Path $builds.Progress.O 'reward-catalog.json')|ConvertFrom-Json
            $questCatalog=Get-Content -Raw (Join-Path $builds.Gateway.O 'quests.json')|ConvertFrom-Json
            @(foreach($role in @('A','B')){AssertCombatRewards (Get-Content -Raw $results[$role]|ConvertFrom-Json) $canonical $rewardCatalog $questCatalog})|ConvertTo-Json -Depth 6|Set-Content (Join-Path $runRoot 'combat-canonical-proof.json')
        }
    }
    $before=Get-Content -Raw (Join-Path $runRoot 'canonical-gameplay-final.json')|ConvertFrom-Json
    $after=Get-Content -Raw (Join-Path $runRoot 'canonical-relogin-final.json')|ConvertFrom-Json
    foreach($domain in @('wallet','inventory_stack','player_status','player_equipment','player_quest','player_quest_summary','player_quest_objective','player_gather_cooldown','guild_state','guild_member','enemy_kill_count','reward_event_result')) {
        if(($before.$domain|ConvertTo-Json -Depth 20 -Compress)-ne($after.$domain|ConvertTo-Json -Depth 20 -Compress)){throw "Canonical $domain changed unexpectedly during fresh-auth restoration."}
    }
    if((Get-FileHash $routes -Algorithm SHA256).Hash-ne$frozenRouteHash){throw 'Frozen route changed during acceptance.'}
    [pscustomobject]@{Passed=$true;Scenario='startertown-stage4-two-clients';CompletedUtc=[DateTime]::UtcNow.ToString('O');UnityBuildRoot=$buildRoot;RouteSha256=$frozenRouteHash;CatalogFingerprint=$stage4.catalogFingerprint;Stage4ManifestSha256=(Get-FileHash $stage4Path -Algorithm SHA256).Hash;ProfileSha256=(Get-FileHash $profilePath -Algorithm SHA256).Hash;ArtifactHashes=$artifactHashes;BuildStamp=$buildStamp;RunRoot=$runRoot}|ConvertTo-Json -Depth 8|Set-Content (Join-Path $runRoot 'manifest.json')
} catch {
    # Preserve canonical state from a failed attempt before removing its owned stack.
    # A partially initialized schema may not yet support this snapshot.
    if($pg-and$containers.Contains($pg)){try{SaveCanonicalProof 'failure'}catch{}}
    if($metricsPort){try{[IO.File]::WriteAllText((Join-Path $runRoot 'failure-Gateway.metrics'),(Invoke-WebRequest -Uri "http://127.0.0.1:$metricsPort/metrics" -TimeoutSec 3).Content)}catch{}}
    foreach($zone in $zones){if($zone.MetricsPort){try{[IO.File]::WriteAllText((Join-Path $runRoot ('failure-'+$zone.Name+'.metrics')),(Invoke-WebRequest -Uri "http://127.0.0.1:$($zone.MetricsPort)/metrics" -TimeoutSec 3).Content)}catch{}}}
    throw
} finally { StopOwned }
