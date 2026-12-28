[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][ValidateSet('Start','Stop','Status','Supervise','StartSupervisor')][string]$Action,
    [string]$ConfigPath='C:\Users\h2005\SeamlessMMO-stage5\state\runtime.json',
    [switch]$PrivateNetworkReady,
    [switch]$ForceOwned,
    [ValidateRange(5,180)][int]$StopTimeoutSeconds=90,
    [ValidatePattern('^[a-f0-9]{32}$')][string]$StartupId,
    [ValidatePattern('^SeamlessMMO-stage5-boot-[A-F0-9]{12}-[a-f0-9]{32}$')][string]$TaskName
)
. (Join-Path $PSScriptRoot 'Runtime.ps1')
$config=Read-RuntimeConfig $ConfigPath
Initialize-RuntimeTypes
$components=@('Auth','ZoneManager','Progress','Gateway')+@($config.zones.name)
function Get-ControlStatus {
    $processes=@()
    foreach ($component in $components) {
        $path=Get-RuntimeRecordPath $config $component
        if (-not (Test-Path -LiteralPath $path)) { $processes+=@{component=$component;state='unobserved';owned=$false};continue }
        $record=Read-RuntimeJson $path
        $owned=Test-RuntimeOwnedProcess $record $config
        $taskOwned=$false;$taskState='unverified';$taskName=$null
        try{
            if($null -ne $record.PSObject.Properties['taskName']){
                $taskSpec=New-RuntimeTaskSpec $config $ConfigPath $component $record.bootId $PSScriptRoot
                if(Test-RuntimeTaskRecord $record $taskSpec){$task=Get-RuntimeTask $taskSpec;Assert-RuntimeTask $task $taskSpec;$taskOwned=Test-RuntimeTaskActive $task;$taskState=[string]$task.State;$taskName=$taskSpec.name}
            }
        }catch{}
        $processes+=@{component=$component;state=$record.status;owned=$owned;pid=$record.pid;startUtc=$record.startUtc;attempt=$record.attempt;bootId=$record.bootId;hostOwned=(Test-RuntimeOwnedProcess $record $config -HostProcess);taskOwned=$taskOwned;taskState=$taskState;taskName=$taskName}
    }
    $health='unavailable';$authTls='unverified';$registration='unverified';$snapshot=$null;$generations=@();$generationReady=$false
    try { $secret=Get-RuntimeSecret $config;if((Get-RuntimeProgressHealth $secret).Status -eq 'ready'){$health='ready'} } catch {}
    try { Assert-RuntimeAuthTls $config;$authTls='chain-hostname-and-pin-verified' } catch {}
    try {$snapshot=Get-RuntimeRegistry;if(Test-RuntimeRegistrations $config $snapshot){$registration='four-exact-live'}else{$registration='mismatch'}} catch {}
    try {$generations=@(Get-RuntimeGenerations $config);$generationReady=Test-RuntimeGenerations $config $snapshot $generations} catch {}
    [pscustomobject]@{capturedUtc=[DateTime]::UtcNow.ToString('o');deploymentId=$config.deploymentId;bundleId=$config.bundleId;processes=$processes;progress=$health;authTls=$authTls;registrations=$registration;registry=$snapshot;registryGenerations=$generations;generationReady=$generationReady;ready=(@($processes|Where-Object {-not $_.owned -or -not $_.hostOwned -or -not $_.taskOwned}).Count -eq 0 -and $health -eq 'ready' -and $authTls -eq 'chain-hostname-and-pin-verified' -and $registration -eq 'four-exact-live' -and $generationReady);saveConfirmed=$false;generationVerification='confirmed registry hash generation plus advancing heartbeat; Gateway acceptance matched by manager GUID during Start';stage5Accepted=$false;productionAccepted=$false;beforeOsLogonVerified=$false;startupMode=(Get-RuntimeLaunchPolicy $config).logonType}
}
if($Action -in @('Supervise','StartSupervisor')){
    $spec=New-RuntimeStartupSpec $config $ConfigPath
    if(-not $config.startup.enabled -or -not $config.startup.privateNetworkReady){throw 'Startup supervisor is disabled or private-network approval is absent.'}
    $task=Get-RuntimeTask $spec;Assert-RuntimeTask $task $spec
    $sidecar=Read-RuntimeJson (Join-Path $config.stateRoot 'private/startup-task.json')
    if(($sidecar|ConvertTo-Json -Compress) -cne ($spec|ConvertTo-Json -Compress)){throw 'Supervisor sidecar ownership mismatch.'}
    if($Action -eq 'StartSupervisor'){
        if(Test-RuntimeTaskActive $task){throw 'Supervisor is already active.'}
        Start-ScheduledTask -TaskName $spec.name -TaskPath $spec.taskPath -ErrorAction Stop
        return
    }
    if($StartupId -ne $spec.startupId -or $TaskName -ne $spec.name -or -not(Test-RuntimeTaskActive $task)){throw 'Supervisor invocation identity mismatch.'}
    Assert-RuntimeSupervisorInvocation $config $spec
    $supervisorLock=Enter-RuntimeLock (Join-Path $config.stateRoot 'supervisor.lock')
    $operation=Join-Path $config.stateRoot ('operations/unattended-'+[Guid]::NewGuid().ToString('N')+'.json')
    try{
        Assert-RuntimeBundle $config;$secrets=Get-RuntimeSecret $config;Assert-RuntimeTls $config $secrets
        Wait-RuntimeDocker $config
        $already=Get-ControlStatus
        if($already.ready){Assert-RuntimeSchema $config $secrets;$result=$already}
        else{
            # Start itself owns the launcher lock and never clears same-OS uncertain records.
            $result=(& $PSCommandPath -Action Start -ConfigPath $ConfigPath -PrivateNetworkReady)|ConvertFrom-Json
        }
        Assert-RuntimeBundle $config;Assert-RuntimeSchema $config $secrets;Assert-RuntimeTls $config $secrets
        $verified=Get-ControlStatus
        if(-not $verified.ready -or @($verified.processes).Count -ne 8){throw 'Supervisor did not retain all eight exact task/host/child identities and four generations.'}
        Write-RuntimeJson $operation @{status='ready';readiness=$verified;supervisorCompleted=$true;watchdog=$false;beforeOsLogonVerified=$false;stage5Accepted=$false;productionAccepted=$false;saveConfirmed=$false;capturedUtc=[DateTime]::UtcNow.ToString('o')}
    }catch{
        Write-RuntimeJson $operation @{status='failed';exceptionType=$_.Exception.GetType().FullName;beforeOsLogonVerified=$false;stage5Accepted=$false;productionAccepted=$false;saveConfirmed=$false;partialRuntimeRetained=$true;capturedUtc=[DateTime]::UtcNow.ToString('o')}
        throw 'Startup supervisor failed; inspect redacted operation evidence; partial runtime retained.'
    }finally{$supervisorLock.Dispose()}
    return
}
if($Action -eq 'Status') { Get-ControlStatus | ConvertTo-Json -Depth 20;return }
$lock=Enter-RuntimeLock (Join-Path $config.stateRoot 'launcher.lock')
try {
    if($Action -eq 'Start') {
        if(-not $PrivateNetworkReady){throw 'Start requires PrivateNetworkReady after the operator verifies LAN-only ingress and backend/metrics firewall isolation.'}
        Assert-RuntimeBundle $config
        $secrets=Get-RuntimeSecret $config;Assert-RuntimeTls $config $secrets
        Move-RuntimeStaleRecords $config
        Assert-RuntimeQuiescent $config $ConfigPath -AllowCurrentSupervisor
        foreach($component in $components){
            $path=Get-RuntimeRecordPath $config $component
            if(Test-Path -LiteralPath $path){
                $record=Read-RuntimeJson $path
                if((Test-RuntimeOwnedProcess $record $config) -or (Test-RuntimeOwnedProcess $record $config -HostProcess)){throw 'A prior owned boot is still active; use Status/Stop first.'}
                if(Get-Process -Id $record.pid -ErrorAction SilentlyContinue){throw 'Prior PID identity is uncertain; refusing a duplicate boot.'}
            }
        }
        foreach($port in @(7070,7060,7080,9184,9185,11021,11022,11023,11024)){Assert-RuntimePortFree $port 'TCP'}
        foreach($port in @(9050,9051,10021,10022,10023,10024)){Assert-RuntimePortFree $port 'UDP'}
        Start-RuntimeStores $config $secrets
        Assert-RuntimeSchema $config $secrets
        $bootId=[Guid]::NewGuid().ToString('N')
        Write-RuntimeJson (Join-Path $config.stateRoot ('operations/'+$bootId+'-start.json')) @{bootId=$bootId;status='starting';bundleId=$config.bundleId;capturedUtc=[DateTime]::UtcNow.ToString('o')}
        foreach($component in $components){
            $stopPath=Join-Path $config.stateRoot ('processes/'+$component+'.stop')
            if(Test-Path -LiteralPath $stopPath){Remove-Item -LiteralPath $stopPath}
            $taskSpec=Start-RuntimeTask $config $ConfigPath $component $bootId
            $deadline=[DateTime]::UtcNow.AddSeconds(90);$observed=$false
            while([DateTime]::UtcNow -lt $deadline){
                $task=Get-RuntimeTask $taskSpec;Assert-RuntimeTask $task $taskSpec
                $path=Get-RuntimeRecordPath $config $component
                if(Test-Path -LiteralPath $path){
                    $record=Read-RuntimeJson $path
                    if((Test-RuntimeTaskActive $task) -and (Test-RuntimeTaskRecord $record $taskSpec) -and (Test-RuntimeOwnedProcess $record $config) -and (Test-RuntimeOwnedProcess $record $config -HostProcess)){
                        try {
                            switch($component){
                                'Auth'{Assert-RuntimeAuthTls $config}
                                'Progress'{if((Get-RuntimeProgressHealth $secrets).Status -ne 'ready'){throw 'Progress not ready'}}
                                'ZoneManager'{[void](Get-RuntimeRegistry)}
                                'Gateway'{[void](Invoke-WebRequest -Uri 'http://127.0.0.1:9184/metrics' -UseBasicParsing -TimeoutSec 3)}
                                default{$zone=@($config.zones|Where-Object name -eq $component)[0];[void](Invoke-WebRequest -Uri ('http://127.0.0.1:'+$zone.metrics+'/healthz') -UseBasicParsing -TimeoutSec 3)}
                            }
                            $observed=$true;break
                        } catch {}
                    }
                }
                $failurePath=Join-Path $config.stateRoot ('operations/'+$bootId+'-'+$component+'-failure.json')
                if(Test-Path -LiteralPath $failurePath){throw ('Scheduled component host failed during startup: '+$component)}
                Start-Sleep -Milliseconds 500
            }
            if(-not $observed){throw ('Component readiness deadline exceeded: '+$component)}
        }
        $ready=$false;$deadline=[DateTime]::UtcNow.AddSeconds(90)
        while([DateTime]::UtcNow -lt $deadline){
            $status=Get-ControlStatus
            $gatewayRecord=Read-RuntimeJson (Get-RuntimeRecordPath $config 'Gateway')
            $gatewayLog=Join-Path $config.stateRoot ('logs/'+$bootId+'/Gateway.'+$gatewayRecord.attempt+'.stdout.log')
            $gatewayExact=$true
            if($null -ne $status.registry -and (Test-Path -LiteralPath $gatewayLog)){
                $text=Get-Content -LiteralPath $gatewayLog -Raw
                foreach($zone in $config.zones){
                    $server=@($status.registry.zones|ForEach-Object{$_.servers}|Where-Object runtimeZoneId -eq $zone.id)
                    if($server.Count -ne 1 -or $text -notmatch ('Zone registered: zone='+$zone.id+', name='+[regex]::Escape($zone.name)+', zoneManagerId='+[regex]::Escape($server[0].zoneId)+',')){$gatewayExact=$false}
                }
            }else{$gatewayExact=$false}
            if($status.ready -and $gatewayExact){$ready=$true;break};Start-Sleep -Seconds 1
        }
        if(-not $ready){throw 'Exact four-zone Gateway/ZoneManager readiness did not converge.'}
        Write-RuntimeJson (Join-Path $config.stateRoot ('operations/'+$bootId+'-ready.json')) $status
        $status|ConvertTo-Json -Depth 20
    } else {
        $operationId=[Guid]::NewGuid().ToString('N');$uncertain=@();$forceUsed=$false;$identityUncertain=$false
        $secrets=Get-RuntimeSecret $config
        # Disable host restarts before requesting drain, while keeping all dependencies available.
        foreach($component in $components){
            $path=Get-RuntimeRecordPath $config $component
            if(Test-Path -LiteralPath $path){
                $record=Read-RuntimeJson $path
                if(Test-RuntimeOwnedProcess $record $config -HostProcess){Write-RuntimeJson (Join-Path $config.stateRoot ('processes/'+$component+'.stop')) @{bootId=$record.bootId;operationId=$operationId}}
                elseif(Get-Process -Id $record.hostPid -ErrorAction SilentlyContinue){$identityUncertain=$true;$uncertain+=($component+'-host-identity-mismatch')}
                if(-not(Test-RuntimeOwnedProcess $record $config) -and (Get-Process -Id $record.pid -ErrorAction SilentlyContinue)){$identityUncertain=$true;$uncertain+=($component+'-process-identity-mismatch')}
            }
        }
        try {
            $snapshot=Get-RuntimeRegistry
            foreach($zone in $config.zones){
                $recordPath=Get-RuntimeRecordPath $config $zone.name
                if(-not(Test-Path -LiteralPath $recordPath)){continue};$record=Read-RuntimeJson $recordPath
                if(-not(Test-RuntimeOwnedProcess $record $config)){continue}
                $matches=@($snapshot.zones|ForEach-Object{$_.servers}|Where-Object{$_.runtimeZoneId -eq $zone.id -and $_.zoneName -eq $zone.name -and $_.port -eq $zone.port -and $_.expiresInSec -gt 0})
                if($matches.Count -ne 1 -or -not(Test-RuntimeManagerId ([string]$matches[0].zoneId))){throw 'Drain registration identity mismatch.'}
                $result=Invoke-RestMethod -Method Post -Uri ('http://127.0.0.1:7060/api/zones/'+$matches[0].zoneId+'/drain') -TimeoutSec 5
                if(-not $result.ok -or -not $result.draining){throw 'Drain not acknowledged.'}
            }
        } catch { $uncertain+='zone-drain-unconfirmed' }
        $deadline=[DateTime]::UtcNow.AddSeconds($StopTimeoutSeconds)
        do {
            $alive=@($config.zones | Where-Object { $p=Get-RuntimeRecordPath $config $_.name;if(Test-Path -LiteralPath $p){Test-RuntimeOwnedProcess (Read-RuntimeJson $p) $config}else{$false} })
            if($alive.Count -eq 0){break};Start-Sleep -Seconds 1
        }while([DateTime]::UtcNow -lt $deadline)
        $ordered=@($config.zones.name)+@('Gateway','ZoneManager','Progress','Auth')
        foreach($component in $ordered){
            $path=Get-RuntimeRecordPath $config $component
            if(-not(Test-Path -LiteralPath $path)){continue};$record=Read-RuntimeJson $path
            if(-not(Test-RuntimeOwnedProcess $record $config)){continue}
            if($component -in @('Gateway','ZoneManager','Progress','Auth') -and $identityUncertain){$uncertain+='backend-dependencies-kept-for-uncertain-zone-identity';break}
            $process=Get-Process -Id $record.pid
            # Retain the native handle before any request/termination: PID reuse cannot retarget it.
            [void]$process.Handle
            if($process.StartTime.ToUniversalTime().ToString('o') -ne $record.startUtc -or $process.Path -ne $record.exe -or -not(Test-RuntimeOwnedProcess $record $config)){$identityUncertain=$true;$uncertain+=($component+'-changed-before-stop');break}
            $normalRequested=$false
            if($component -in @('Gateway','ZoneManager','Progress','Auth')){
                try{$normalRequested=Invoke-RuntimeNormalStop $config $secrets $record}catch{$uncertain+=($component+'-normal-stop-unconfirmed')}
            }else{[void]$process.CloseMainWindow()}
            $waitMilliseconds=$(if($normalRequested){[Math]::Min($StopTimeoutSeconds,30)*1000}else{3000})
            if(-not $process.WaitForExit($waitMilliseconds)){
                if($ForceOwned -and (Test-RuntimeOwnedProcess $record $config)){$process.Kill();[void]$process.WaitForExit(5000);$forceUsed=$true;$uncertain+=($component+'-forced-save-unconfirmed')}
                else{$uncertain+=($component+'-still-running');break}
            }
        }
        $remaining=Get-ControlStatus
        foreach($component in $components){
            $path=Get-RuntimeRecordPath $config $component
            if(Test-Path -LiteralPath $path){
                $record=Read-RuntimeJson $path
                if((-not(Test-RuntimeOwnedProcess $record $config) -and (Get-Process -Id $record.pid -ErrorAction SilentlyContinue)) -or (-not(Test-RuntimeOwnedProcess $record $config -HostProcess) -and (Get-Process -Id $record.hostPid -ErrorAction SilentlyContinue))){$identityUncertain=$true;$uncertain+=($component+'-identity-uncertain-after-wait')}
            }
        }
        if(-not $identityUncertain -and @($remaining.processes|Where-Object owned -eq $true).Count -eq 0){
            foreach($component in $components){
                $path=Get-RuntimeRecordPath $config $component
                if(Test-Path -LiteralPath $path){
                    try{[void](Stop-RuntimeTaskAfterChildren $config (Read-RuntimeJson $path))}catch{$identityUncertain=$true;$uncertain+=($component+'-scheduler-stop-unconfirmed')}
                }
            }
        }
        if(-not $identityUncertain -and @($remaining.processes|Where-Object owned -eq $true).Count -eq 0){
            foreach($store in @($config.stores|Sort-Object name -Descending)){
                try {$container=Get-RuntimeContainer $config $store.name;Assert-RuntimeContainer $config $container $store;if($container.State.Running){[void](Invoke-RuntimeCommand $config.docker @('stop','--time','30',$store.name) @{} 40)}}catch{$uncertain+=($store.name+'-stop-unconfirmed')}
            }
        }else{$uncertain+='stores-kept-for-live-or-uncertain-dependencies'}
        $result=@{operationId=$operationId;status=$(if($uncertain.Count -eq 0){'processes-stopped-save-unverified'}else{'uncertain'});uncertainty=$uncertain;forceUsed=$forceUsed;saveConfirmed=$false;volumesRetained=$true;capturedUtc=[DateTime]::UtcNow.ToString('o')}
        Write-RuntimeJson (Join-Path $config.stateRoot ('operations/'+$operationId+'-stop.json')) $result
        $result|ConvertTo-Json -Depth 10
    }
} catch {
    Write-RuntimeJson (Join-Path $config.stateRoot ('operations/'+[Guid]::NewGuid().ToString('N')+'-control-failed.json')) @{action=$Action;status='failed';saveConfirmed=$false;exceptionType=$_.Exception.GetType().FullName;capturedUtc=[DateTime]::UtcNow.ToString('o')}
    # Preserve partial boot and data for exact-owner inspection. Never blindly clean up.
    throw
} finally {$lock.Dispose()}
