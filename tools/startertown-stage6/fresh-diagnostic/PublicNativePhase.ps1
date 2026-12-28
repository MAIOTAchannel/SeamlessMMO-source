Set-StrictMode -Version Latest
function Read-PublicNativePhaseEvent([string]$Line,[int]$Index){
 if($Index -ge 8 -or $Line.Length -gt 1024){throw 'Phase limit.'}
 $d=if((Get-Command ConvertFrom-Json).Parameters.ContainsKey('DateKind')){$Line|ConvertFrom-Json -DateKind String}else{$Line|ConvertFrom-Json}
 if((@($d.PSObject.Properties.Name|Sort-Object)-join '|') -cne 'controller|exceptionType|kind|nativeCalls|phase|schemaVersion|scriptLineNumber|typeExists'){throw 'Phase schema.'}
 if(($d.schemaVersion -isnot [int] -and $d.schemaVersion -isnot [long]) -or ($d.nativeCalls -isnot [int] -and $d.nativeCalls -isnot [long]) -or $d.kind -isnot [string] -or $d.phase -isnot [string] -or $d.schemaVersion -ne 1 -or $d.kind -cne 'PublicNativePhase' -or $d.nativeCalls -ne 0 -or $d.phase -cnotin @('PayloadDrainEntered','PayloadDrained','NativeDeclarationEntered','NativeDeclarationCompleted','ProbeFailed')){throw 'Phase identity.'}
 if($Index -eq 0){if($d.phase -cne 'PayloadDrainEntered' -or $null -eq $d.controller -or (@($d.controller.PSObject.Properties.Name|Sort-Object)-join '|') -cne 'exe|pid|startUtc'){throw 'Controller schema.'};if(($d.controller.pid -isnot [int] -and $d.controller.pid -isnot [long]) -or $d.controller.pid -le 0 -or $d.controller.startUtc -cnotmatch '^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{7}Z$' -or -not [IO.Path]::IsPathRooted($d.controller.exe) -or [IO.Path]::GetFileName($d.controller.exe) -ine 'powershell.exe'){throw 'Controller identity.'};[void][datetime]::Parse($d.controller.startUtc)}elseif($null -ne $d.controller){throw 'Controller repeated.'}
 $expected=@('PayloadDrainEntered','PayloadDrained','NativeDeclarationEntered','NativeDeclarationCompleted')
 if($d.phase -cne 'ProbeFailed' -and ($Index -ge 4 -or $d.phase -cne $expected[$Index])){throw 'Phase order.'}
 if(($d.scriptLineNumber -isnot [int] -and $d.scriptLineNumber -isnot [long]) -or $d.scriptLineNumber -lt 0){throw 'Line type.'}
 if($d.phase -ceq 'ProbeFailed'){if($d.exceptionType -cnotmatch '^(System|Microsoft\.PowerShell)\.[A-Za-z0-9_.]+$' -or $null -ne $d.typeExists){throw 'Exception schema.'}}elseif($null -ne $d.exceptionType -or $d.scriptLineNumber -ne 0){throw 'Exception present.'}
 if($d.phase -ceq 'NativeDeclarationCompleted'){if($d.typeExists -isnot [bool] -or -not $d.typeExists){throw 'Type evidence.'}}elseif($null -ne $d.typeExists){throw 'Premature type.'}
 $d
}
