Set-StrictMode -Version Latest;$ErrorActionPreference='Stop'
function Emit-Phase([string]$Phase,$Controller=$null,$ExceptionType=$null,[int]$Line=0,$TypeExists=$null){$d=[pscustomobject]@{schemaVersion=1;kind='PublicNativePhase';phase=$Phase;controller=$Controller;exceptionType=$ExceptionType;scriptLineNumber=$Line;typeExists=$TypeExists;nativeCalls=0};[Console]::Out.WriteLine(($d|ConvertTo-Json -Compress -Depth 5));[Console]::Out.Flush()}
try{
 $self=Get-Process -Id $PID;$controller=[pscustomobject]@{pid=$PID;startUtc=$self.StartTime.ToUniversalTime().ToString('o');exe=$self.MainModule.FileName}
 Emit-Phase 'PayloadDrainEntered' $controller
 $buffer=New-Object char[] 8192;$length=0;while(($read=[Console]::In.Read($buffer,0,$buffer.Length)) -gt 0){$length+=$read;if($length -gt 8388608){throw 'Input limit.'}}
 Emit-Phase 'PayloadDrained'
 Emit-Phase 'NativeDeclarationEntered'
 Add-Type -TypeDefinition 'namespace PublicFileStaging { public static class Native { [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint="CreateDirectoryW", CharSet=System.Runtime.InteropServices.CharSet.Unicode, SetLastError=true)] [return:System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)] public static extern bool CreateDirectory(string path, System.IntPtr attributes); } }'
 Emit-Phase 'NativeDeclarationCompleted' $null $null 0 ($null -ne ('PublicFileStaging.Native' -as [type]))
}catch{Emit-Phase 'ProbeFailed' $null $_.Exception.GetType().FullName $_.InvocationInfo.ScriptLineNumber}