[CmdletBinding()]param([Parameter(Mandatory=$true)][string]$OutputPath)
Set-StrictMode -Version Latest;$ErrorActionPreference='Stop';. (Join-Path $PSScriptRoot 'PublicNativePhaseR5.ps1')
$count=0
function Check([string]$Name,[scriptblock]$Body,[bool]$Reject=$false){$failed=$false;try{& $Body|Out-Null}catch{$failed=$true};if($failed -ne $Reject){throw ('Fixture '+$Name)};$script:count++}
function Event([string]$Phase,$Controller=$null,$Type=$null){[pscustomobject]@{schemaVersion=1;kind='PublicNativePhase';phase=$Phase;controller=$Controller;exceptionType=$null;scriptLineNumber=0;typeExists=$Type;nativeCalls=0}}
$c=[pscustomobject]@{pid=123;startUtc='2026-10-02T15:00:00.0000000Z';exe='C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe'}
$phases=@('PayloadFrameEntered','PayloadFramed','NativeDeclarationEntered','NativeDeclarationCompleted')
foreach($i in 0..3){$d=Event $phases[$i];if($i -eq 0){$d.controller=$c};if($i -eq 3){$d.typeExists=$true};Check ('positive'+$i) {Read-PublicNativePhaseEvent ($d|ConvertTo-Json -Depth 5 -Compress) $i}}
Check 'line-overflow' {Read-PublicNativePhaseEvent ('x'*1025) 0} $true
Check 'count-overflow' {Read-PublicNativePhaseEvent '{}' 8} $true
foreach($name in @('extra','phase','wrong-order','controller-extra','controller-pid','controller-start','controller-exe','schema-type','native-call','native-type','type-early','exception-early','line-type')){
 $d=Event 'PayloadFrameEntered' ([pscustomobject]@{pid=$c.pid;startUtc=$c.startUtc;exe=$c.exe})
 switch($name){'extra'{$d|Add-Member other 1};'phase'{$d.phase='Other'};'wrong-order'{$d.phase='PayloadFramed'};'controller-extra'{$d.controller|Add-Member SID 'forbidden'};'controller-pid'{$d.controller.pid='123'};'controller-start'{$d.controller.startUtc='bad'};'controller-exe'{$d.controller.exe='C:\other.exe'};'schema-type'{$d.schemaVersion='1'};'native-call'{$d.nativeCalls=1};'native-type'{$d.nativeCalls='0'};'type-early'{$d.typeExists=$true};'exception-early'{$d.exceptionType='System.Exception'};'line-type'{$d.scriptLineNumber='0'}}
 Check $name {Read-PublicNativePhaseEvent ($d|ConvertTo-Json -Depth 5 -Compress) 0} $true
}
$d=Event 'PayloadFramed' $c;Check 'repeated-controller' {Read-PublicNativePhaseEvent ($d|ConvertTo-Json -Depth 5 -Compress) 1} $true
$d=Event 'NativeDeclarationCompleted' $null $false;Check 'false-completed' {Read-PublicNativePhaseEvent ($d|ConvertTo-Json -Depth 5 -Compress) 3} $true
$d=Event 'ProbeFailed';$d.exceptionType='System.Management.Automation.RuntimeException';$d.scriptLineNumber=4;Check 'fixed-exception' {Read-PublicNativePhaseEvent ($d|ConvertTo-Json -Depth 5 -Compress) 2}
foreach($n in @('PublicNativePhaseR5.ps1','Observe-PublicStagingNativeR5.ps1','Observe-PublicStagingNativeRemoteR5.ps1')){$t=$null;$e=$null;[void][Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot $n),[ref]$t,[ref]$e);Check ('parser'+$n) {if($e.Count){throw 'parse'}}}
[IO.File]::WriteAllText($OutputPath,([pscustomobject]@{passed=$count;failed=0;powerShell=$PSVersionTable.PSVersion.ToString();noteOperations=0}|ConvertTo-Json),[Text.UTF8Encoding]::new($false));'pure passed: '+$count
