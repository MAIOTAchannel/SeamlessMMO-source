# Shared helper functions for adventure / startertown E2E acceptance scripts.
$ErrorActionPreference = 'Stop'
$projectRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$unityProject = Join-Path $projectRoot 'unity'
$unityExe = 'C:\Program Files\Unity\Hub\Editor\6000.3.16f1\Editor\Unity.exe'
$vs10Acceptance = $Vs10M01 -or $Vs10M03 -or $Vs10M04 -or $Vs10M05 -or $Vs10M06 -or $Vs10M07 -or $Vs10M08
if ((@($Vs10M01, $Vs10M03, $Vs10M04, $Vs10M05, $Vs10M06, $Vs10M07, $Vs10M08) | Where-Object { $_ }).Count -gt 1) { throw 'Specify only one VS-10 scenario switch.' }
$vs10Scenario = if ($Vs10M03) { 'm03-preaccept-recovery' } elseif ($Vs10M04) { 'm04-checkpoint' } elseif ($Vs10M05) { 'm05-discard-death-recovery' } elseif ($Vs10M06) { 'm06-two-client' } elseif ($Vs10M07) { 'm07-impairment' } elseif ($Vs10M08) { 'm08-sequential-gateway-cutover' } else { 'm01' }
$outputBase = Join-Path $projectRoot $(if ($vs10Acceptance) { 'outputs\adventure-vs10' } else { 'outputs\adventure-vs00' })
$runId = [Guid]::NewGuid().ToString('N')
$runRoot = Join-Path $outputBase (Join-Path 'runs' $runId)
$started = [Collections.Generic.List[Diagnostics.Process]]::new()
$runRootCreated = $false
$succeeded = $false
$preloadedAssetLine = '  - {fileID: 11400000, guid: 99f9c9493070a9d4c979a8fec7c5a8d3, type: 2}'

if (-not ('Vs00UnityJob' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

public static class Vs00UnityJob
{
    private const uint JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectBasicAccountingInformation = 1;
    private const uint JobObjectBasicProcessIdList = 3;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const uint CreateSuspendedFlag = 0x00000004;
    private const uint CreateNoWindow = 0x08000000;
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 258;

    public static void AttachProcessOutput(Process process, string label)
    {
        if (process == null) throw new ArgumentNullException("process");
        if (string.IsNullOrWhiteSpace(label)) throw new ArgumentException("Process label is required.", "label");
        process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs args)
        {
            if (args.Data != null) WriteChildLine(Console.Out, label, args.Data);
        };
        process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs args)
        {
            if (args.Data != null) WriteChildLine(Console.Error, label, args.Data);
        };
    }

    private static void WriteChildLine(TextWriter writer, string label, string line)
    {
        try { writer.WriteLine("[" + label + "] " + line); }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public long Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_ACCOUNTING_INFORMATION
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public uint cb;
        public string lpReserved;
        public string lpDesktop;
        public string lpTitle;
        public uint dwX;
        public uint dwY;
        public uint dwXSize;
        public uint dwYSize;
        public uint dwXCountChars;
        public uint dwYCountChars;
        public uint dwFillAttribute;
        public uint dwFlags;
        public ushort wShowWindow;
        public ushort cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, uint informationClass, IntPtr information, uint informationLength);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string applicationName, System.Text.StringBuilder commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, bool inheritHandles, uint creationFlags, IntPtr environment, string currentDirectory,
        ref STARTUPINFO startupInfo, out PROCESS_INFORMATION processInformation);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(IntPtr job, uint informationClass, IntPtr information,
        uint informationLength, IntPtr returnLength);

    public static IntPtr CreateKillOnClose()
    {
        IntPtr job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObject failed.");
        try
        {
            var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;
            int size = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, buffer, false);
                if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, buffer, (uint)size))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "SetInformationJobObject failed.");
            }
            finally { Marshal.FreeHGlobal(buffer); }
            return job;
        }
        catch { CloseHandle(job); throw; }
    }

    public static void Assign(IntPtr job, IntPtr process)
    {
        if (!AssignProcessToJobObject(job, process))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "AssignProcessToJobObject failed.");
    }

    public static string QuoteWindowsArgument(string value)
    {
        if (value == null) throw new ArgumentNullException("value");
        if (value.Length == 0) return "\"\"";
        bool requiresQuotes = false;
        foreach (char c in value)
            if (char.IsWhiteSpace(c) || c == '\"') { requiresQuotes = true; break; }
        if (!requiresQuotes) return value;
        var quoted = new System.Text.StringBuilder();
        quoted.Append('\"');
        int slashes = 0;
        foreach (char c in value)
        {
            if (c == '\\') { slashes++; continue; }
            if (c == '\"')
            {
                quoted.Append('\\', slashes * 2 + 1);
                quoted.Append('\"');
                slashes = 0;
                continue;
            }
            quoted.Append('\\', slashes);
            slashes = 0;
            quoted.Append(c);
        }
        quoted.Append('\\', slashes * 2);
        quoted.Append('\"');
        return quoted.ToString();
    }

    public static Vs00SuspendedProcess CreateSuspended(string applicationPath, string[] arguments, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(applicationPath)) throw new ArgumentException("Application path is required.", "applicationPath");
        var commandLine = new System.Text.StringBuilder(QuoteWindowsArgument(applicationPath));
        foreach (string argument in arguments)
        {
            commandLine.Append(' ');
            commandLine.Append(QuoteWindowsArgument(argument));
        }
        STARTUPINFO startup = new STARTUPINFO();
        startup.cb = (uint)Marshal.SizeOf(typeof(STARTUPINFO));
        PROCESS_INFORMATION processInfo;
        if (!CreateProcessW(applicationPath, commandLine, IntPtr.Zero, IntPtr.Zero, false,
            CreateSuspendedFlag | CreateNoWindow, IntPtr.Zero, workingDirectory, ref startup, out processInfo))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcessW failed.");
        return new Vs00SuspendedProcess(processInfo.hProcess, processInfo.hThread, processInfo.dwProcessId);
    }

    public static void AssignAndResume(IntPtr job, Vs00SuspendedProcess process, bool injectAssignFailure, bool injectResumeFailure)
    {
        if (injectAssignFailure) throw new InvalidOperationException("Injected AssignProcessToJobObject failure.");
        Assign(job, process.ProcessHandle);
        if (injectResumeFailure) throw new InvalidOperationException("Injected ResumeThread failure.");
        uint previousSuspendCount = ResumeThread(process.ThreadHandle);
        if (previousSuspendCount == 0xFFFFFFFF)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "ResumeThread failed.");
    }

    public static uint GetActiveProcessCount(IntPtr job)
    {
        int size = Marshal.SizeOf(typeof(JOBOBJECT_BASIC_ACCOUNTING_INFORMATION));
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryInformationJobObject(job, JobObjectBasicAccountingInformation, buffer, (uint)size, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "QueryInformationJobObject failed.");
            var accounting = (JOBOBJECT_BASIC_ACCOUNTING_INFORMATION)Marshal.PtrToStructure(
                buffer, typeof(JOBOBJECT_BASIC_ACCOUNTING_INFORMATION));
            return accounting.ActiveProcesses;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public static uint[] GetProcessIds(IntPtr job)
    {
        int capacity = 64;
        int size = 8 + IntPtr.Size * capacity;
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryInformationJobObject(job, JobObjectBasicProcessIdList, buffer, (uint)size, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "QueryInformationJobObject process list failed.");
            long rawCount = Marshal.ReadInt32(buffer, 4);
            if (rawCount < 0 || rawCount > capacity) throw new InvalidOperationException("Invalid job process count.");
            int count = (int)rawCount;
            uint[] processIds = new uint[count];
            for (int index = 0; index < count; index++)
                processIds[index] = unchecked((uint)Marshal.ReadIntPtr(buffer, 8 + IntPtr.Size * index).ToInt64());
            return processIds;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}

public sealed class Vs00SuspendedProcess
{
    private const uint WaitObject0 = 0;
    private const uint WaitTimeout = 258;
    private IntPtr _processHandle;
    private IntPtr _threadHandle;
    public uint ProcessId { get; private set; }
    public IntPtr ProcessHandle { get { return _processHandle; } }
    public IntPtr ThreadHandle { get { return _threadHandle; } }

    public Vs00SuspendedProcess(IntPtr processHandle, IntPtr threadHandle, uint processId)
    {
        _processHandle = processHandle;
        _threadHandle = threadHandle;
        ProcessId = processId;
    }

    public bool WaitForExit(uint milliseconds)
    {
        uint result = WaitForSingleObject(_processHandle, milliseconds);
        if (result == WaitObject0) return true;
        if (result == WaitTimeout) return false;
        throw new Win32Exception(Marshal.GetLastWin32Error(), "WaitForSingleObject failed.");
    }

    public uint ExitCode
    {
        get
        {
            uint exitCode;
            if (!GetExitCodeProcess(_processHandle, out exitCode))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "GetExitCodeProcess failed.");
            return exitCode;
        }
    }

    public void TerminateAndWait(bool injectTerminateFailure, bool injectWaitTimeout)
    {
        if (_processHandle == IntPtr.Zero) return;
        if (!WaitForExit(0))
        {
            bool terminated = TerminateProcess(_processHandle, 1);
            if (injectTerminateFailure)
                throw new Win32Exception(5, "Injected TerminateProcess failure.");
            if (!terminated)
            {
                if (WaitForExit(5000)) return;
                throw new Win32Exception(Marshal.GetLastWin32Error(), "TerminateProcess failed while root remained running.");
            }
        }
        if (injectWaitTimeout || !WaitForExit(5000))
            throw new TimeoutException("Timed out waiting for Unity root process cleanup.");
    }

    public void CloseHandles(bool injectCloseFailure)
    {
        Exception failure = null;
        if (_threadHandle != IntPtr.Zero)
        {
            IntPtr handle = _threadHandle;
            _threadHandle = IntPtr.Zero;
            if (!CloseHandle(handle) || injectCloseFailure)
                failure = new Win32Exception(injectCloseFailure ? 5 : Marshal.GetLastWin32Error(), "CloseHandle thread failed.");
        }
        if (_processHandle != IntPtr.Zero)
        {
            IntPtr handle = _processHandle;
            _processHandle = IntPtr.Zero;
            if (!CloseHandle(handle) || injectCloseFailure)
            {
                Exception current = new Win32Exception(injectCloseFailure ? 5 : Marshal.GetLastWin32Error(), "CloseHandle process failed.");
                failure = failure == null ? current : new AggregateException(failure, current);
            }
        }
        if (failure != null) throw failure;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(IntPtr process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
}
'@
}

function Test-Under([string]$path, [string]$root) {
    $fullPath = [IO.Path]::GetFullPath($path); $fullRoot = [IO.Path]::GetFullPath($root).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
    $fullPath.StartsWith($fullRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)
}
function Get-FreeTcpPort { $l = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0); $l.Start(); try { ([Net.IPEndPoint]$l.LocalEndpoint).Port } finally { $l.Stop() } }
function Get-FreeUdpPort { $s = [Net.Sockets.UdpClient]::new(0); try { ([Net.IPEndPoint]$s.Client.LocalEndPoint).Port } finally { $s.Dispose() } }
function Get-ChildProcessIds([int]$parentProcessId) {
    @(Get-CimInstance -ClassName Win32_Process -Filter "ParentProcessId = $parentProcessId" -ErrorAction SilentlyContinue |
        ForEach-Object { [int]$_.ProcessId })
}
function Stop-OwnedProcessTree([hashtable]$tracked) {
    # Only retained Process objects/PIDs are eligible; never discover by command line.
    foreach ($process in @($tracked.Values)) {
        try { if (-not $process.HasExited) { $process.Kill($true) } } catch { }
    }
    foreach ($process in @($tracked.Values)) {
        try { [void]$process.WaitForExit(5000) } catch { }
    }
}
function Close-OwnedUnityJob([ref]$job, [bool]$injectCloseFailure = $false) {
    $handle = [IntPtr]$job.Value
    if ($handle -eq [IntPtr]::Zero) { return }
    # The handle is never reused after this call, even if CloseHandle reports failure.
    $job.Value = [IntPtr]::Zero
    $closed = [Vs00UnityJob]::CloseHandle($handle)
    if (-not $closed -or $injectCloseFailure) {
        $errorCode = if ($injectCloseFailure) { 5 } else { [Runtime.InteropServices.Marshal]::GetLastWin32Error() }
        throw [ComponentModel.Win32Exception]::new($errorCode, 'CloseHandle job failed.')
    }
}
function Stop-OwnedUnityRoot($rootProcess, [bool]$injectTerminateFailure = $false, [bool]$injectWaitTimeout = $false, [bool]$injectCloseFailure = $false) {
    if ($null -eq $rootProcess) { return }
    $failures = [Collections.Generic.List[Exception]]::new()
    try { $rootProcess.TerminateAndWait($injectTerminateFailure, $injectWaitTimeout) } catch { $failures.Add($_.Exception) }
    try { $rootProcess.CloseHandles($injectCloseFailure) } catch { $failures.Add($_.Exception) }
    if ($failures.Count -eq 1) { throw $failures[0] }
    if ($failures.Count -gt 1) { throw [AggregateException]::new('Unity root cleanup failed.', [Exception[]]$failures.ToArray()) }
}
function Invoke-UnityBuildAndWait([string]$buildRoot, [string]$buildLogPath) {
    $job = [Vs00UnityJob]::CreateKillOnClose()
    $rootProcess = $null
    $primaryFailure = $null
    $cleanupFailures = [Collections.Generic.List[Exception]]::new()
    $completed = $false
    try {
        $arguments = @('-batchmode', '-nographics', '-quit', '-projectPath', $unityProject,
            '-executeMethod', 'BuildCli.BuildVs00Harness', '-vs00OutputRoot', $buildRoot,
            '-logFile', $buildLogPath)
        # CreateProcessW returns suspended. No Unity instruction runs before Job assignment succeeds.
        $rootProcess = [Vs00UnityJob]::CreateSuspended($unityExe, [string[]]$arguments, $projectRoot)
        [Vs00UnityJob]::AssignAndResume($job, $rootProcess, $false, $false)
        $expectedUnityOutputs = @(
            (Join-Path $buildRoot 'Client\MmoClient.exe'),
            (Join-Path $buildRoot 'Server\AdventureTrailVillage\ZoneServer.exe'),
            (Join-Path $buildRoot 'Server\AdventureTrailGrassland\ZoneServer.exe')
        )
        $deadline = [DateTime]::UtcNow.AddMinutes(15)
        $completionObservedAt = $null
        while ($true) {
            $rootExited = $rootProcess.WaitForExit(0)
            $allOutputsPresent = @($expectedUnityOutputs | Where-Object { -not (Test-Path -LiteralPath $_) }).Count -eq 0
            $completionLogged = (Test-Path -LiteralPath $buildLogPath) -and
                [bool](Select-String -LiteralPath $buildLogPath -SimpleMatch 'BuildVs00Harness completed successfully.' -Quiet)
            if ($allOutputsPresent -and $completionLogged) {
                if ($rootExited) {
                    if ($rootProcess.ExitCode -ne 0) { throw "VS-00 manifest Development build failed (Unity exit=$($rootProcess.ExitCode))." }
                    $completed = $true
                    break
                }

                if ($null -eq $completionObservedAt) { $completionObservedAt = [DateTime]::UtcNow }
                # A post-marker stub may be closed only after all required outputs are present.
                if (([DateTime]::UtcNow - $completionObservedAt).TotalSeconds -ge 5) {
                    $rootProcess.TerminateAndWait($false, $false)
                }
            }
            if ([DateTime]::UtcNow -ge $deadline) { throw 'Timed out waiting for the VS-00 Unity Editor process tree and complete outputs.' }
            Start-Sleep -Milliseconds 100
        }
    }
    catch { $primaryFailure = $_.Exception }
    finally {
        # Job close covers descendants. Root handle receives an explicit terminate-and-wait fallback.
        try { Close-OwnedUnityJob ([ref]$job) } catch { $cleanupFailures.Add($_.Exception) }
        try { Stop-OwnedUnityRoot $rootProcess } catch { $cleanupFailures.Add($_.Exception) }
    }
    if ($null -ne $primaryFailure) {
        if ($cleanupFailures.Count -eq 0) { throw $primaryFailure }
        $allFailures = [Collections.Generic.List[Exception]]::new(); $allFailures.Add($primaryFailure); $allFailures.AddRange($cleanupFailures)
        throw [AggregateException]::new('Unity build and cleanup failed.', [Exception[]]$allFailures.ToArray())
    }
    if ($cleanupFailures.Count -eq 1) { throw $cleanupFailures[0] }
    if ($cleanupFailures.Count -gt 1) { throw [AggregateException]::new('Unity cleanup failed.', [Exception[]]$cleanupFailures.ToArray()) }
    if (-not $completed) { throw 'Unity build did not reach a successful completion state.' }
}
function Get-ContentIdentity {
    $head = (& git -C $projectRoot rev-parse HEAD).Trim(); if ($LASTEXITCODE -ne 0) { throw 'Could not resolve HEAD.' }
    # quotePath を無効化して、C 形式で引用された非 ASCII パスを Windows パスとして扱わないようにする。
    $paths = @(& git -C $projectRoot -c core.quotePath=false ls-files; & git -C $projectRoot -c core.quotePath=false ls-files --others --exclude-standard) | Where-Object { $_ -and $_ -notmatch '^(outputs|unity/Library|unity/Temp|unity/Logs)/' } | Sort-Object -Unique
    $sha = [Security.Cryptography.SHA256]::Create(); try {
        foreach ($path in $paths) { $full = Join-Path $projectRoot $path; if (Test-Path -LiteralPath $full -PathType Leaf) { $b = [Text.Encoding]::UTF8.GetBytes("$path|$((Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash)`n"); [void]$sha.TransformBlock($b,0,$b.Length,$b,0) } }
        [void]$sha.TransformFinalBlock([byte[]]::new(0),0,0); [pscustomobject]@{ Head=$head; ContentHash=([BitConverter]::ToString($sha.Hash).Replace('-', '').ToLowerInvariant()) }
    } finally { $sha.Dispose() }
}
function Get-ByteHash {
    param([byte[]]$bytes)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { ([BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '').ToLowerInvariant()) }
    finally { $sha.Dispose() }
}
function Test-ByteArrayEqual {
    param([byte[]]$left, [byte[]]$right)
    if ($left.Length -ne $right.Length) { return $false }
    for ($i = 0; $i -lt $left.Length; $i++) { if ($left[$i] -ne $right[$i]) { return $false } }
    $true
}
function ConvertTo-LfLineEndings {
    param([byte[]]$bytes)
    $normalized = [Collections.Generic.List[byte]]::new()
    for ($index = 0; $index -lt $bytes.Length; $index++) {
        if ($bytes[$index] -eq 13) {
            if ($index + 1 -ge $bytes.Length -or $bytes[$index + 1] -ne 10) { return $null }
            $normalized.Add(10)
            $index++
        } else {
            $normalized.Add($bytes[$index])
        }
    }
    return ,$normalized.ToArray()
}
function Get-NormalizedProjectSettingsBytes {
    param([byte[]]$bytes)
    $normalizedBytes = ConvertTo-LfLineEndings $bytes
    if ($null -eq $normalizedBytes) { return $null }
    try { $text = ([Text.UTF8Encoding]::new($false, $true)).GetString($normalizedBytes) }
    catch [Text.DecoderFallbackException] { return $null }
    $linePattern = "(?m)^$([Regex]::Escape($preloadedAssetLine))\n"
    $matches = [Regex]::Matches($text, $linePattern)
    if ($matches.Count -ne 1) { return $null }
    return ,([Text.Encoding]::UTF8.GetBytes($text.Remove($matches[0].Index, $matches[0].Length)))
}
function Get-StreamBytes {
    param([IO.FileStream]$stream)
    $stream.Position = 0
    $bytes = [byte[]]::new([int]$stream.Length)
    $offset = 0
    while ($offset -lt $bytes.Length) {
        $read = $stream.Read($bytes, $offset, $bytes.Length - $offset)
        if ($read -le 0) { throw 'Unexpected EOF while reading protected ProjectSettings asset.' }
        $offset += $read
    }
    return ,$bytes
}
function New-UnitySettingsSnapshots {
    param([string]$projectPath = $unityProject)
    $definitions = @(
        [pscustomobject]@{ RelativePath = 'ProjectSettings\ProjectSettings.asset'; AllowsPreloadedAssetRemoval = $true },
        [pscustomobject]@{ RelativePath = 'ProjectSettings\GraphicsSettings.asset'; AllowsPreloadedAssetRemoval = $false },
        [pscustomobject]@{ RelativePath = 'Assets\_zProject\Settings\UniversalRenderPipelineGlobalSettings.asset'; AllowsPreloadedAssetRemoval = $false },
        [pscustomobject]@{ RelativePath = 'Assets\_zProject\Settings\PC_RPAsset.asset'; AllowsPreloadedAssetRemoval = $false }
    )
    $snapshots = [Collections.Generic.List[object]]::new()
    foreach ($definition in $definitions) {
        $path = Join-Path $projectPath $definition.RelativePath
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing protected Unity settings asset: $path" }
        # One read supplies every later content/hash/normalization value.
        $bytes = [IO.File]::ReadAllBytes($path)
        $originalNormalizedBytes = ConvertTo-LfLineEndings $bytes
        if ($null -eq $originalNormalizedBytes) { throw "Protected Unity settings asset has a non-line-ending CR byte: $path" }
        $expectedNormalizedBytes = if ($definition.AllowsPreloadedAssetRemoval) {
            Get-NormalizedProjectSettingsBytes $bytes
        } else {
            $originalNormalizedBytes
        }
        if ($null -eq $expectedNormalizedBytes) { throw "Protected ProjectSettings asset did not contain exactly one expected preloaded asset line: $path" }
        $snapshots.Add([pscustomobject]@{
            Path = $path
            Bytes = $bytes
            Hash = Get-ByteHash $bytes
            OriginalNormalizedBytes = $originalNormalizedBytes
            ExpectedNormalizedBytes = $expectedNormalizedBytes
        })
    }
    return ,$snapshots.ToArray()
}
function Test-ExpectedUnitySettingsNormalization {
    param($snapshot, [byte[]]$actualBytes)
    $normalizedBytes = ConvertTo-LfLineEndings $actualBytes
    if ($null -eq $normalizedBytes) { return $false }
    # Unity may leave a file untouched, remove the one known ProjectSettings entry, and/or normalize LF/CRLF.
    return (Test-ByteArrayEqual $normalizedBytes $snapshot.OriginalNormalizedBytes) -or
        (Test-ByteArrayEqual $normalizedBytes $snapshot.ExpectedNormalizedBytes)
}
function Restore-ExpectedUnitySettingsNormalizations {
    param([object[]]$snapshots, [scriptblock]$beforeWrite = $null)
    # Lock every protected file before validation, then restore raw snapshots only when all mutations are allowed.
    $lockedSnapshots = [Collections.Generic.List[object]]::new()
    try {
        foreach ($snapshot in $snapshots | Sort-Object Path) {
            $stream = [IO.File]::Open($snapshot.Path, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
            $lockedSnapshots.Add([pscustomobject]@{ Snapshot = $snapshot; Stream = $stream })
        }
        foreach ($lockedSnapshot in $lockedSnapshots) {
            $actualBytes = Get-StreamBytes $lockedSnapshot.Stream
            if (-not (Test-ExpectedUnitySettingsNormalization $lockedSnapshot.Snapshot $actualBytes)) { return $false }
        }
        if ($null -ne $beforeWrite) { & $beforeWrite $snapshots }
        foreach ($lockedSnapshot in $lockedSnapshots) {
            $stream = $lockedSnapshot.Stream
            $snapshot = $lockedSnapshot.Snapshot
            $stream.Position = 0
            $stream.SetLength(0)
            $stream.Write($snapshot.Bytes, 0, $snapshot.Bytes.Length)
            $stream.Flush($true)
            if (-not (Test-ByteArrayEqual (Get-StreamBytes $stream) $snapshot.Bytes)) { return $false }
        }
        return $true
    }
    catch [IO.IOException] { return $false }
    finally {
        foreach ($lockedSnapshot in $lockedSnapshots) { $lockedSnapshot.Stream.Dispose() }
    }
}
function Invoke-ProjectSettingsRestoreSelfTest {
    $testDirectory = Join-Path ([IO.Path]::GetTempPath()) ("vs00-settings-" + [Guid]::NewGuid().ToString('N'))
    try {
        $original = @{
            'ProjectSettings\ProjectSettings.asset' = [Text.Encoding]::UTF8.GetBytes("before`r`n$preloadedAssetLine`r`nafter`r`n")
            'ProjectSettings\GraphicsSettings.asset' = [Text.Encoding]::UTF8.GetBytes("graphics`r`nsettings`r`n")
            'Assets\_zProject\Settings\UniversalRenderPipelineGlobalSettings.asset' = [Text.Encoding]::UTF8.GetBytes("universal`nsettings`n")
            'Assets\_zProject\Settings\PC_RPAsset.asset' = [Text.Encoding]::UTF8.GetBytes("pipeline`nasset`n")
        }
        foreach ($relativePath in $original.Keys) {
            $path = Join-Path $testDirectory $relativePath
            New-Item -ItemType Directory -Force -Path (Split-Path $path) | Out-Null
            [IO.File]::WriteAllBytes($path, $original[$relativePath])
        }
        $snapshots = New-UnitySettingsSnapshots $testDirectory
        foreach ($snapshot in $snapshots) {
            $mutated = if ($snapshot.Path -like '*ProjectSettings.asset') {
                $snapshot.ExpectedNormalizedBytes
            } elseif ($snapshot.Path -like '*GraphicsSettings.asset') {
                $snapshot.OriginalNormalizedBytes
            } elseif ($snapshot.Path -like '*UniversalRenderPipelineGlobalSettings.asset') {
                [Text.Encoding]::UTF8.GetBytes("universal`r`nsettings`r`n")
            } else {
                $snapshot.OriginalNormalizedBytes
            }
            [IO.File]::WriteAllBytes($snapshot.Path, $mutated)
        }
        $script:vs00ConcurrentWriteRejected = 0
        $restored = Restore-ExpectedUnitySettingsNormalizations $snapshots {
            param($locked)
            foreach ($snapshot in $locked) {
                try { [IO.File]::WriteAllBytes($snapshot.Path, [Text.Encoding]::UTF8.GetBytes('concurrent mutation')) }
                catch [IO.IOException] { $script:vs00ConcurrentWriteRejected++ }
            }
        }
        if (-not $restored -or $script:vs00ConcurrentWriteRejected -ne $snapshots.Count) { throw 'Unity settings restore lock self-test failed.' }
        foreach ($relativePath in $original.Keys) {
            if (-not (Test-ByteArrayEqual ([IO.File]::ReadAllBytes((Join-Path $testDirectory $relativePath))) $original[$relativePath])) {
                throw 'Unity settings restore did not reproduce a raw snapshot.'
            }
        }
        foreach ($snapshot in $snapshots) { [IO.File]::WriteAllBytes($snapshot.Path, $snapshot.ExpectedNormalizedBytes) }
        $unexpected = $snapshots | Where-Object { $_.Path -like '*GraphicsSettings.asset' } | Select-Object -First 1
        [IO.File]::WriteAllBytes($unexpected.Path, [Text.Encoding]::UTF8.GetBytes('unexpected mutation'))
        $beforeRejectedRestore = @{}
        foreach ($snapshot in $snapshots) { $beforeRejectedRestore[$snapshot.Path] = [IO.File]::ReadAllBytes($snapshot.Path) }
        if (Restore-ExpectedUnitySettingsNormalizations $snapshots) { throw 'Unity settings restore accepted an unexpected mutation.' }
        foreach ($snapshot in $snapshots) {
            if (-not (Test-ByteArrayEqual ([IO.File]::ReadAllBytes($snapshot.Path)) $beforeRejectedRestore[$snapshot.Path])) {
                throw 'Unity settings restore wrote a file after rejecting an unexpected mutation.'
            }
        }
        'ProjectSettings restore self-test passed.'
    }
    finally { Remove-Item -LiteralPath $testDirectory -Recurse -Force -ErrorAction SilentlyContinue }
}
function Invoke-UnityJobSelfTest {
    $quotedUnicode = [Vs00UnityJob]::QuoteWindowsArgument('日本 語\"末尾\')
    if ($quotedUnicode -notmatch '日本 語' -or -not $quotedUnicode.StartsWith('"') -or -not $quotedUnicode.EndsWith('"')) {
        throw 'Unicode command-line quoting self-test failed.'
    }

    # (a) A suspended root can spawn a child and exit immediately only after assignment.
    $job = [Vs00UnityJob]::CreateKillOnClose(); $rootProcess = $null
    $rootPid = 0; $childPid = 0
    try {
        $shellExe = (Get-Command pwsh -ErrorAction Stop).Source
        $rootProcess = [Vs00UnityJob]::CreateSuspended($shellExe,
            [string[]]@('-NoProfile', '-NonInteractive', '-Command', "Start-Process -WindowStyle Hidden -FilePath ping.exe -ArgumentList '-n','60','127.0.0.1'; exit"), $projectRoot)
        $rootPid = $rootProcess.ProcessId
        [Vs00UnityJob]::AssignAndResume($job, $rootProcess, $false, $false)
        if (-not $rootProcess.WaitForExit(5000)) { throw 'Immediate-exit root did not exit.' }
        if ([Vs00UnityJob]::GetActiveProcessCount($job) -lt 1) { throw 'Immediate child was not job-owned.' }
        $childPid = @([Vs00UnityJob]::GetProcessIds($job) | Where-Object { $_ -ne $rootPid } | Select-Object -First 1)[0]
        if ($childPid -le 0) { throw 'Immediate child PID was not captured from the Job.' }
    }
    finally {
        Close-OwnedUnityJob ([ref]$job)
        Stop-OwnedUnityRoot $rootProcess
    }
    if ($null -ne (Get-Process -Id $rootPid -ErrorAction SilentlyContinue)) { throw 'Immediate root PID survived cleanup.' }
    if ($null -ne (Get-Process -Id $childPid -ErrorAction SilentlyContinue)) { throw 'Immediate child PID survived cleanup.' }

    # (b) An injected assignment failure must leave the suspended root terminated and waited.
    $job = [Vs00UnityJob]::CreateKillOnClose(); $rootProcess = $null
    $rootPid = 0
    try {
        $rootProcess = [Vs00UnityJob]::CreateSuspended($env:ComSpec, [string[]]@('/d', '/c', 'ping -n 60 127.0.0.1 >nul'), $projectRoot)
        $rootPid = $rootProcess.ProcessId
        $failed = $false
        try { [Vs00UnityJob]::AssignAndResume($job, $rootProcess, $true, $false) } catch { $failed = $true }
        if (-not $failed) { throw 'Assign failure injection did not fail.' }
    }
    finally {
        # The injected assign branch deliberately skipped ownership; attach the exact suspended root only for cleanup.
        try { if ($null -ne $rootProcess) { [Vs00UnityJob]::Assign($job, $rootProcess.ProcessHandle) } } catch { }
        Close-OwnedUnityJob ([ref]$job)
        Stop-OwnedUnityRoot $rootProcess
    }
    if ($null -ne (Get-Process -Id $rootPid -ErrorAction SilentlyContinue)) { throw 'Assign-injected root PID survived cleanup.' }

    # (c) An injected resume failure must kill the already-assigned suspended root.
    $job = [Vs00UnityJob]::CreateKillOnClose(); $rootProcess = $null
    $rootPid = 0
    try {
        $rootProcess = [Vs00UnityJob]::CreateSuspended($env:ComSpec, [string[]]@('/d', '/c', 'ping -n 60 127.0.0.1 >nul'), $projectRoot)
        $rootPid = $rootProcess.ProcessId
        $failed = $false
        try { [Vs00UnityJob]::AssignAndResume($job, $rootProcess, $false, $true) } catch { $failed = $true }
        if (-not $failed) { throw 'Resume failure injection did not fail.' }
    }
    finally {
        Close-OwnedUnityJob ([ref]$job)
        Stop-OwnedUnityRoot $rootProcess
    }
    if ($null -ne (Get-Process -Id $rootPid -ErrorAction SilentlyContinue)) { throw 'Resume-injected root PID survived cleanup.' }

    # Cleanup error injection must be observable while still closing the exact root handles.
    foreach ($case in @(
            @{ Name = 'TerminateProcess'; Terminate = $true; Wait = $false; RootClose = $false; JobClose = $false },
            @{ Name = 'WaitForSingleObject'; Terminate = $false; Wait = $true; RootClose = $false; JobClose = $false },
            @{ Name = 'CloseHandleRoot'; Terminate = $false; Wait = $false; RootClose = $true; JobClose = $false },
            @{ Name = 'CloseHandleJob'; Terminate = $false; Wait = $false; RootClose = $false; JobClose = $true })) {
        $job = [Vs00UnityJob]::CreateKillOnClose(); $rootProcess = $null; $rootPid = 0; $observedFailure = $null
        try {
            $rootProcess = [Vs00UnityJob]::CreateSuspended($env:ComSpec, [string[]]@('/d', '/c', 'ping -n 60 127.0.0.1 >nul'), $projectRoot)
            $rootPid = $rootProcess.ProcessId
            [Vs00UnityJob]::AssignAndResume($job, $rootProcess, $false, $false)
            try {
                if ($case.JobClose) { Close-OwnedUnityJob ([ref]$job) $true }
                Stop-OwnedUnityRoot $rootProcess $case.Terminate $case.Wait $case.RootClose
            }
            catch { $observedFailure = $_.Exception }
            if ($null -eq $observedFailure) { throw "$($case.Name) failure injection did not propagate." }
        }
        finally {
            try { Close-OwnedUnityJob ([ref]$job) } catch { if ($null -eq $observedFailure) { $observedFailure = $_.Exception } }
            try { Stop-OwnedUnityRoot $rootProcess } catch { if ($null -eq $observedFailure) { $observedFailure = $_.Exception } }
        }
        if ($null -ne (Get-Process -Id $rootPid -ErrorAction SilentlyContinue)) { throw "$($case.Name) injected root PID survived cleanup." }
    }
    'Unity CreateProcessW suspended/job self-tests passed.'
}
function Get-MatchingBuildRoot($identity) {
    $builds = Join-Path $outputBase 'builds'; if (-not (Test-Path -LiteralPath $builds)) { return $null }
    foreach ($directory in Get-ChildItem -LiteralPath $builds -Directory) { try {
        $stamp = Get-Content -Raw -LiteralPath (Join-Path $directory.FullName 'vs00-build-stamp.json') | ConvertFrom-Json
        if ($stamp.Head -eq $identity.Head -and $stamp.ContentHash -eq $identity.ContentHash -and (Test-Path -LiteralPath (Join-Path $directory.FullName 'Client\MmoClient.exe')) -and (Test-Path -LiteralPath (Join-Path $directory.FullName 'Server\AdventureTrailVillage\ZoneServer.exe')) -and (Test-Path -LiteralPath (Join-Path $directory.FullName 'Server\AdventureTrailGrassland\ZoneServer.exe'))) { return $directory.FullName }
    } catch {} }; $null
}
function Start-Tracked([string]$name, [string]$fileName, [string[]]$arguments, [hashtable]$environment) {
    $i=[Diagnostics.ProcessStartInfo]::new(); $i.FileName=$fileName; $i.WorkingDirectory=$runRoot; $i.UseShellExecute=$false; $i.CreateNoWindow=$true; $i.RedirectStandardOutput=$true; $i.RedirectStandardError=$true
    foreach($a in $arguments){[void]$i.ArgumentList.Add($a)}; foreach($e in $environment.GetEnumerator()){$i.Environment[$e.Key]=[string]$e.Value}
    $p=[Diagnostics.Process]::new();$p.StartInfo=$i;[Vs00UnityJob]::AttachProcessOutput($p,$name);if(-not $p.Start()){throw "$name could not be started."};[void]$p.BeginOutputReadLine();[void]$p.BeginErrorReadLine();$started.Add($p);$p
}
function Invoke-Vs10Client([string]$label, [string]$username, [string]$password, [string[]]$scenarioArgs, [string]$resultPath, [int]$connectPort = $gatewayPort) {
    $client = Start-Tracked "MmoClient-$label" $clientExe (@('-batchmode','-nographics','-initialZoneName','AdventureTrailVillage') + $scenarioArgs + @('-logFile',(Join-Path $runRoot "$label-client.log"))) @{SEAMLESS_AUTH_SERVER="http://127.0.0.1:$authPort";SEAMLESS_GATEWAY="127.0.0.1:$connectPort";GATEWAY_CONNECTION_KEY=$connectionKey;SEAMLESS_USERNAME=$username;SEAMLESS_PASSWORD=$password;SEAMLESS_AUTOLOGIN='true'}
    return Wait-Vs10Client $label $client $resultPath
}
function Wait-Vs10Client([string]$label, [Diagnostics.Process]$client, [string]$resultPath) {
    $deadline=[DateTime]::UtcNow.AddSeconds(570)
    while(-not(Test-Path -LiteralPath $resultPath)-and [DateTime]::UtcNow -lt $deadline){if($client.HasExited){throw "$label exited before writing its result (exit=$($client.ExitCode))."};Start-Sleep -Milliseconds 250}
    if(-not(Test-Path -LiteralPath $resultPath)){throw "$label timed out waiting for its result JSON."}
    $result=Get-Content -Raw -LiteralPath $resultPath|ConvertFrom-Json
    if(-not $result.Passed){throw "$label failed: $($result.Failure)"}
    if(-not $client.WaitForExit(10000)){throw "$label did not exit after writing its result."}
    return $result
}
function Test-M04SnapshotEqual($seed, $restored) {
    if($seed.M04Mode -ne 'seed' -or $restored.M04Mode -ne 'restore' -or $seed.M04Checkpoint -ne $restored.M04Checkpoint){return $false}
    if($null -eq $seed.M04Snapshot -or $null -eq $restored.M04Snapshot){return $false}
    foreach($property in @('InventorySlots','Quests','BodyEquipment','Experience','Level','TotalQuestExperience')){
        if(($seed.M04Snapshot.$property|ConvertTo-Json -Compress) -ne ($restored.M04Snapshot.$property|ConvertTo-Json -Compress)){return $false}
    }
    return $true
}
function Test-M08SnapshotEqual($seed, $restored) {
    if($null -eq $seed.M08Snapshot -or $null -eq $restored.M08Snapshot){return $false}
    foreach($property in @('InventorySlots','Quests','BodyEquipment','Experience','Level','TotalQuestExperience')){
        if(($seed.M08Snapshot.$property|ConvertTo-Json -Compress) -ne ($restored.M08Snapshot.$property|ConvertTo-Json -Compress)){return $false}
    }
    return $true
}
function Wait-TcpPort([int]$port) { $deadline=[DateTime]::UtcNow.AddSeconds(30);while([DateTime]::UtcNow -lt $deadline){try{$c=[Net.Sockets.TcpClient]::new();$c.Connect([Net.IPAddress]::Loopback,$port);$c.Dispose();return}catch{Start-Sleep -Milliseconds 100}};throw "Timed out waiting for TCP port $port." }

