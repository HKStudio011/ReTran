$ErrorActionPreference = 'Stop'
$evidence = 'C:\Evidence'
$settingsPath = 'C:\Users\WDAGUtilityAccount\AppData\Local\ReTran\settings.json'
if (Test-Path $settingsPath) { Copy-Item $settingsPath (Join-Path $evidence 'settings-current.json') -Force }
$appearanceRoot = 'C:\Users\WDAGUtilityAccount\AppData\Local\ReTran\appearance'
foreach ($kind in @('sources','prepared','sessions')) {
    $path = Join-Path $appearanceRoot $kind
    $files = if (Test-Path $path) { @(Get-ChildItem $path -Filter '*.png' | Select-Object Name,Length,LastWriteTime) } else { @() }
    $files | ConvertTo-Json -Depth 3 | Set-Content (Join-Path $evidence "appearance-$kind-current.json") -Encoding UTF8
}
$appLogs = 'C:\Users\WDAGUtilityAccount\AppData\Local\ReTran\logs'
if (Test-Path $appLogs) {
    New-Item -ItemType Directory -Force (Join-Path $evidence 'logs') | Out-Null
    Copy-Item (Join-Path $appLogs '*') (Join-Path $evidence 'logs') -Recurse -Force -ErrorAction SilentlyContinue
}
$request = Get-Content (Join-Path $evidence 'request.json') -Raw | ConvertFrom-Json
$result = [ordered]@{
    RequestId = $request.id
    StartedUtc = [DateTime]::UtcNow.ToString('o')
}
$core = New-Object System.Diagnostics.Process
try {
    $core.StartInfo.FileName = 'C:\Harness\appearancebench.exe'
    $core.StartInfo.Arguments = '--serve'
    $core.StartInfo.UseShellExecute = $false
    $core.StartInfo.CreateNoWindow = $true
    $core.StartInfo.RedirectStandardInput = $true
    $core.StartInfo.RedirectStandardOutput = $true
    $core.StartInfo.RedirectStandardError = $true
    $core.StartInfo.WorkingDirectory = 'C:\Harness'
    $core.StartInfo.EnvironmentVariables['RETRAN_APPEARANCE_EVIDENCE'] = 'C:\Evidence\core'
    $null = $core.Start()
    $result.Pid = $core.Id
    $core.StandardInput.NewLine = "`n"
    $core.StandardInput.WriteLine('{"jsonrpc":"2.0","id":"1","method":"core.ping","params":{}}')
    $core.StandardInput.Flush()
    $result.RequestWritten = $true
    $read = $core.StandardOutput.ReadLineAsync()
    $completed = $read.Wait(10000)
    $core.Refresh()
    $result.CpuSeconds = $core.TotalProcessorTime.TotalSeconds
    $result.Threads = @($core.Threads | Select-Object Id,ThreadState,WaitReason,TotalProcessorTime)
    $result.Modules = @($core.Modules | Select-Object ModuleName,FileName)
    $result.HarnessHashes = @(Get-FileHash C:\Harness\appearancebench.exe,C:\Harness\appearancebench.dll,C:\Harness\ReTran.Tests.dll |
        Select-Object Path,Hash)
    $result.TraceFiles = @(Get-ChildItem C:\Evidence\core\fixture-stdio-*.log -ErrorAction SilentlyContinue |
        Select-Object FullName,Length)
    $result.Completed = $completed
    if ($completed) {
        $line = $read.Result
        $result.Response = $line
        $result.FirstCodePoint = $(if ($line.Length -gt 0) { [int]$line[0] } else { $null })
    }
} catch {
    $result.Error = $_.Exception.ToString()
} finally {
    $result.Exited = $core.HasExited
    $result.ExitCode = $(if ($core.HasExited) { $core.ExitCode } else { $null })
    if (-not $core.HasExited -and $core.Id -ne 0) {
        $core.Kill()
        $core.WaitForExit()
    }
    if ($core.Id -ne 0) {
        $result.Stderr = $core.StandardError.ReadToEnd()
    }
    $result.EndedUtc = [DateTime]::UtcNow.ToString('o')
    $result | ConvertTo-Json -Depth 6 |
        Set-Content (Join-Path $evidence "stdio-probe-$($request.id).json") -Encoding UTF8
    $core.Dispose()
}
