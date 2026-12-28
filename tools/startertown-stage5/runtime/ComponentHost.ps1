[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$ConfigPath,[Parameter(Mandatory=$true)][ValidateSet('Auth','ZoneManager','Progress','Gateway','StarterTown','StarterTownWest','StarterTownEast','StarterTownSouth')][string]$Component,[Parameter(Mandatory=$true)][ValidatePattern('^[a-f0-9]{32}$')][string]$BootId,[Parameter(Mandatory=$true)][ValidatePattern('^SeamlessMMO-stage5-(s4u-)?[A-F0-9]{12}-[a-f0-9]{32}-(Auth|ZoneManager|Progress|Gateway|StarterTown|StarterTownWest|StarterTownEast|StarterTownSouth)$')][string]$TaskName)
. (Join-Path $PSScriptRoot 'Runtime.ps1')
$config=Read-RuntimeConfig $ConfigPath
$lock=Enter-RuntimeLock (Join-Path $config.stateRoot ('processes/'+$Component+'.lock'))
$process=$null; $record=$null
try {
    Initialize-RuntimeTypes
    $taskSpec=New-RuntimeTaskSpec $config $ConfigPath $Component $BootId $PSScriptRoot
    if($taskSpec.name -ne $TaskName){throw 'Component host task identity mismatch.'}
    $persistedSpec=Read-RuntimeJson (Join-Path $config.stateRoot ('tasks/'+$TaskName+'.json'))
    if(($persistedSpec|ConvertTo-Json -Compress) -cne ($taskSpec|ConvertTo-Json -Compress)){throw 'Component host task sidecar differs from owned specification.'}
    Assert-RuntimeTask (Get-RuntimeTask $taskSpec) $taskSpec
    $secrets=Get-RuntimeSecret $config
    $spec=Get-RuntimeSpec $config $secrets $Component
    $control=$null
    if($Component -in @('Auth','ZoneManager','Progress','Gateway')){
        $control=Get-RuntimeControlSpec $config $Component $BootId
        $spec.environment.SEAMLESS_RUNTIME_CONTROL_PIPE=$control.pipeName
        $spec.environment.SEAMLESS_RUNTIME_CONTROL_ID=$control.controlId
        $spec.environment.SEAMLESS_RUNTIME_CONTROL_TOKEN=$secrets.Server
    }
    $redactions=@($secrets.PSObject.Properties | ForEach-Object {[string]$_.Value}) + @(Get-RuntimeConnection $config $secrets)
    $recordPath=Get-RuntimeRecordPath $config $Component
    if (Test-Path -LiteralPath $recordPath) {
        $previous=Read-RuntimeJson $recordPath
        if ((Test-RuntimeOwnedProcess $previous $config) -or (Test-RuntimeOwnedProcess $previous $config -HostProcess)) { throw 'Previous component instance is still owned and alive.' }
        if (Get-Process -Id $previous.pid -ErrorAction SilentlyContinue) { throw 'Previous PID has uncertain identity; refuse replacement.' }
    }
    $hostProcess=Get-Process -Id $PID; $hostCim=Get-CimInstance Win32_Process -Filter ('ProcessId='+$PID)
    $logRoot=Join-Path $config.stateRoot ('logs/'+$BootId);[void][IO.Directory]::CreateDirectory($logRoot)
    $stopPath=Join-Path $config.stateRoot ('processes/'+$Component+'.stop')
    for ($attempt=0;$attempt -le 2;$attempt++) {
        if (Test-Path -LiteralPath $stopPath) { break }
        Assert-RuntimeBundle $config; Test-RuntimeDependencies $config $secrets $Component
        Assert-RuntimePortFree $spec.port $spec.protocol
        foreach($endpoint in $spec.extraPorts){Assert-RuntimePortFree $endpoint.port $endpoint.protocol}
        $process=[Stage5Runtime.ProcessIO]::Start($spec.file,[string[]]$spec.args,$spec.environment,[IO.Path]::GetDirectoryName($spec.file))
        $stdout=[Stage5Runtime.ProcessIO]::Pump($process.StandardOutput,(Join-Path $logRoot ($Component+'.'+$attempt+'.stdout.log')),[string[]]$redactions)
        $stderr=[Stage5Runtime.ProcessIO]::Pump($process.StandardError,(Join-Path $logRoot ($Component+'.'+$attempt+'.stderr.log')),[string[]]$redactions)
        $cim=Get-CimInstance Win32_Process -Filter ('ProcessId='+$process.Id)
        $record=[ordered]@{ownerSid=$config.ownerSid;deploymentId=$config.deploymentId;bundleId=$config.bundleId;bootId=$BootId;component=$Component;taskName=$taskSpec.name;taskPath=$taskSpec.taskPath;attempt=$attempt;pid=$process.Id;startUtc=$process.StartTime.ToUniversalTime().ToString('o');exe=$process.MainModule.FileName;commandLine=$cim.CommandLine;hostPid=$PID;hostStartUtc=$hostProcess.StartTime.ToUniversalTime().ToString('o');hostExe=$hostProcess.Path;hostCommandLine=$hostCim.CommandLine;status='running';exitCode=$null;stopRequested=$false;updatedUtc=[DateTime]::UtcNow.ToString('o')}
        $record.controlId=$(if($null -ne $control){$control.controlId}else{$null});$record.controlPipe=$(if($null -ne $control){$control.pipeName}else{$null})
        Write-RuntimeJson $recordPath $record
        while (-not $process.WaitForExit(1000)) {
            if (Test-Path -LiteralPath $stopPath) {
                # Stop owns drain and termination. Host stops restart attempts only; never guesses a shutdown endpoint.
                $record.stopRequested=$true;Write-RuntimeJson $recordPath $record
            }
        }
        [Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($stdout,$stderr))
        $record.exitCode=$process.ExitCode;$record.status='exited';$record.updatedUtc=[DateTime]::UtcNow.ToString('o');Write-RuntimeJson $recordPath $record
        if ($record.stopRequested -or (Test-Path -LiteralPath $stopPath)) { break }
        if ($attempt -eq 2) { $record.status='restart-budget-exhausted';Write-RuntimeJson $recordPath $record;break }
        $process.Dispose();$process=$null
        # Finite 2/4-second crash backoff. Revalidate bundle/schema/dependencies before every retry.
        Start-Sleep -Seconds ([int][Math]::Pow(2,$attempt+1))
    }
} catch {
    if ($null -ne $process -and -not $process.HasExited) { $process.Kill();$process.WaitForExit() }
    # Never persist exception.Message: third-party exceptions can contain credentials.
    Write-RuntimeJson (Join-Path $config.stateRoot ('operations/'+$BootId+'-'+$Component+'-failure.json')) @{component=$Component;bootId=$BootId;status='host-failed';exceptionType=$_.Exception.GetType().FullName;saveConfirmed=$false;capturedUtc=[DateTime]::UtcNow.ToString('o')}
    exit 1
} finally { if($null -ne $process){$process.Dispose()};$lock.Dispose() }
