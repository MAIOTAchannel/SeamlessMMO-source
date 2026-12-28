Set-StrictMode -Version Latest
function Read-PublicFramedPayload([IO.TextReader]$Reader,[string]$ExpectedSha256){
 if($ExpectedSha256 -cnotmatch '^[A-F0-9]{64}$'){throw 'Frame pin.'}
 # Bounded decimal header, including its newline. Never read until EOF.
 $digits=New-Object Text.StringBuilder
 while($true){$n=$Reader.Read();if($n -lt 0){throw 'Frame header incomplete.'};if($n -eq 10){break};if($n -lt 48 -or $n -gt 57 -or $digits.Length -ge 7){throw 'Frame length invalid.'};[void]$digits.Append([char]$n)}
 $header=$digits.ToString();if($header -cnotmatch '^[1-9][0-9]{0,6}$'){throw 'Frame length invalid.'};$length=[int]$header;if($length -gt 8388608){throw 'Frame length limit.'}
 $text=New-Object Text.StringBuilder;$buffer=New-Object char[] 8192
 while($text.Length -lt $length){$remaining=$length-$text.Length;$n=$Reader.Read($buffer,0,[Math]::Min($buffer.Length,$remaining));if($n -le 0){throw 'Frame payload incomplete.'};[void]$text.Append($buffer,0,$n)}
 $payload=$text.ToString();if($payload -cmatch '[^\x20-\x7E]'){throw 'Frame ASCII required.'}
 $sha=[Security.Cryptography.SHA256]::Create();try{$hash=([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($payload)))).Replace('-','')}finally{$sha.Dispose()};if($hash -cne $ExpectedSha256){throw 'Frame payload pin.'}
 $payload
}

Set-StrictMode -Version Latest;$ErrorActionPreference='Stop'
function Emit-Phase([string]$Phase,$Controller=$null,$ExceptionType=$null,[int]$Line=0,$TypeExists=$null){$d=[pscustomobject]@{schemaVersion=1;kind='PublicNativePhase';phase=$Phase;controller=$Controller;exceptionType=$ExceptionType;scriptLineNumber=$Line;typeExists=$TypeExists;nativeCalls=0};[Console]::Out.WriteLine(($d|ConvertTo-Json -Compress -Depth 5));[Console]::Out.Flush()}
try{
 $self=Get-Process -Id $PID;$controller=[pscustomobject]@{pid=$PID;startUtc=$self.StartTime.ToUniversalTime().ToString('o');exe=$self.MainModule.FileName}
 Emit-Phase 'PayloadFrameEntered' $controller
 [void](Read-PublicFramedPayload ([Console]::In) '618B5043BD8C2AF747CAD23599CE67C3971E4353BB02C4250418EA78BA1B4551')
 Emit-Phase 'PayloadFramed'
 Emit-Phase 'NativeDeclarationEntered'
 Add-Type -TypeDefinition 'namespace PublicFileStaging { public static class Native { [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint="CreateDirectoryW", CharSet=System.Runtime.InteropServices.CharSet.Unicode, SetLastError=true)] [return:System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] public static extern bool CreateDirectory(string path, System.IntPtr attributes); } }'
 Emit-Phase 'NativeDeclarationCompleted' $null $null 0 ($null -ne ('PublicFileStaging.Native' -as [type]))
}catch{Emit-Phase 'ProbeFailed' $null $_.Exception.GetType().FullName $_.InvocationInfo.ScriptLineNumber}